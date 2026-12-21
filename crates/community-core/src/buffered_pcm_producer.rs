use super::{Chunk, Format, ProducerQueue, Ready, Seek, BLOCK_FRAMES, MAX_BUFFER_RATE, PRIME_MS};
use crate::audio_realtime::AudioDecodeThreadGuard;
use rodio::Source;
use std::{
    sync::{
        atomic::{AtomicBool, Ordering},
        mpsc::{Receiver, TryRecvError, TrySendError},
        Arc,
    },
    thread,
    time::Duration,
};

pub(super) struct Producer {
    pub(super) pcm: ProducerQueue,
    pub(super) requests: Receiver<Seek>,
    pub(super) cancelled: Arc<AtomicBool>,
}

impl Producer {
    pub(super) fn run(mut self, mut source: impl Source, start: Option<Duration>, ready: Ready) {
        let _scheduling = AudioDecodeThreadGuard::enter();
        if let Some(position) = start {
            if let Err(error) = source.try_seek(position) {
                let _ = ready.send(Err(error));
                return;
            }
        }
        let mut priming = Prime::new(ready, Format::of(&source));
        let mut decoder = Decoder::new(source);
        let mut pending = None;
        let mut finished = false;

        while !self.cancelled.load(Ordering::Acquire) {
            match self.requests.try_recv() {
                Ok(seek) => {
                    if let Err(error) = decoder.source.try_seek(seek.position) {
                        let _ = seek.ready.send(Err(error));
                        continue;
                    }
                    self.pcm = seek.queue;
                    priming = Prime::new(seek.ready, Format::of(&decoder.source));
                    decoder.reset();
                    pending = None;
                    finished = false;
                }
                Err(TryRecvError::Empty) => {}
                Err(TryRecvError::Disconnected) => return,
            }
            if finished {
                self.wait();
                continue;
            }

            let chunk = pending.take().unwrap_or_else(|| {
                let recycled = self.pcm.recycled.try_recv().unwrap_or_default();
                decoder.read(
                    recycled,
                    self.pcm.generation,
                    priming.block_frames(),
                    &self.cancelled,
                )
            });
            if self.cancelled.load(Ordering::Acquire) {
                return;
            }
            let samples = chunk.samples.len();
            let frames = samples / usize::from(chunk.format.channels);
            self.pcm.samples.fetch_add(samples, Ordering::Relaxed);
            match self.pcm.sender.try_send(chunk) {
                Ok(()) => {
                    finished = samples == 0;
                    priming.remaining = priming.remaining.saturating_sub(frames);
                    if finished || priming.remaining == 0 {
                        priming.complete();
                    }
                }
                Err(TrySendError::Full(chunk)) => {
                    self.pcm.samples.fetch_sub(samples, Ordering::Relaxed);
                    pending = Some(chunk);
                    priming.complete();
                    self.wait();
                }
                Err(TrySendError::Disconnected(_)) => return,
            }
        }
    }

    fn wait(&self) {
        thread::park();
    }
}

struct Prime {
    ready: Option<Ready>,
    remaining: usize,
    block: usize,
}

impl Prime {
    fn new(ready: Ready, format: Format) -> Self {
        let remaining = ((format.rate as usize).min(MAX_BUFFER_RATE) * PRIME_MS)
            .div_ceil(1000)
            .max(1);
        Self {
            ready: Some(ready),
            remaining,
            block: BLOCK_FRAMES.min(remaining),
        }
    }

    fn block_frames(&self) -> usize {
        if self.remaining > 0 {
            self.remaining.min(self.block)
        } else {
            self.block
        }
    }

    fn complete(&mut self) {
        if let Some(ready) = self.ready.take() {
            let _ = ready.send(Ok(()));
        }
    }
}

struct Decoder<S> {
    source: S,
    next_sample: Option<(f32, Format)>,
    ended: bool,
}

impl<S: Source> Decoder<S> {
    fn new(source: S) -> Self {
        Self {
            source,
            next_sample: None,
            ended: false,
        }
    }

    fn reset(&mut self) {
        self.next_sample = None;
        self.ended = false;
    }

    fn take_sample(&mut self) -> Option<(f32, Format)> {
        if self.ended {
            return None;
        }
        let sample = self.next_sample.take().or_else(|| {
            self.source
                .next()
                .map(|sample| (sample, Format::of(&self.source)))
        });
        self.ended = sample.is_none();
        sample
    }

    fn read(
        &mut self,
        mut samples: Vec<f32>,
        generation: u64,
        frames: usize,
        cancelled: &AtomicBool,
    ) -> Chunk {
        samples.clear();
        let mut format = Format::of(&self.source);
        if let Some((sample, first_format)) = self.take_sample() {
            format = first_format;
            let length = frames * usize::from(format.channels);
            samples.reserve(length);
            samples.push(sample);
            while samples.len() < length && !cancelled.load(Ordering::Acquire) {
                let Some((sample, sample_format)) = self.take_sample() else {
                    break;
                };
                if sample_format != format {
                    self.next_sample = Some((sample, sample_format));
                    break;
                }
                samples.push(sample);
            }
        }
        Chunk {
            generation,
            format,
            samples,
        }
    }
}
