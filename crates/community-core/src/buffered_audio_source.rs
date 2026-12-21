//! Rodio pulls PCM from a bounded queue. The producer owns the decoder and all I/O.
use crate::audio_realtime;
use rodio::{source::SeekError, Source};
use std::{
    cell::RefCell,
    io,
    sync::{
        atomic::{AtomicBool, AtomicU64, AtomicUsize, Ordering},
        mpsc::{self, Receiver, Sender, SyncSender, TryRecvError},
        Arc,
    },
    thread::{self, Thread},
    time::Duration,
};

#[path = "buffered_pcm_producer.rs"]
mod producer;

const BLOCK_FRAMES: usize = 2048;
const RESERVE_MS: usize = 600;
const PRIME_MS: usize = 100;
const MAX_BUFFER_RATE: usize = 384_000;

#[derive(Clone, Copy, PartialEq, Eq)]
struct Format {
    channels: u16,
    rate: u32,
}

impl Format {
    fn of(source: &impl Source) -> Self {
        Self {
            channels: source.channels(),
            rate: source.sample_rate(),
        }
    }
}

struct Chunk {
    generation: u64,
    format: Format,
    samples: Vec<f32>,
}

type Ready = Sender<Result<(), SeekError>>;

struct Seek {
    position: Duration,
    queue: ProducerQueue,
    ready: Ready,
}

struct ProducerQueue {
    generation: u64,
    sender: SyncSender<Chunk>,
    samples: Arc<AtomicUsize>,
    recycled: Receiver<Vec<f32>>,
}

struct RenderQueue {
    generation: u64,
    receiver: Receiver<Chunk>,
    samples: Arc<AtomicUsize>,
    recycle: SyncSender<Vec<f32>>,
    format: Format,
    current: Option<Chunk>,
    offset: usize,
    silence_remaining: usize,
    ended: bool,
}

impl RenderQueue {
    fn pair(generation: u64, format: Format) -> (Self, ProducerQueue) {
        let rate = (format.rate as usize).clamp(1, MAX_BUFFER_RATE);
        let block = BLOCK_FRAMES.min((rate * PRIME_MS).div_ceil(1000));
        // One extra slot accommodates a short final priming block.
        let slots = (rate * RESERVE_MS).div_ceil(1000 * block) + 1;
        let (sender, receiver) = mpsc::sync_channel(slots);
        let (recycle, recycled) = mpsc::sync_channel(slots + 2);
        let samples = Arc::new(AtomicUsize::new(0));
        (
            Self {
                generation,
                receiver,
                samples: samples.clone(),
                recycle,
                format,
                current: None,
                offset: 0,
                silence_remaining: 0,
                ended: false,
            },
            ProducerQueue {
                generation,
                sender,
                samples,
                recycled,
            },
        )
    }

    fn refill(&mut self, worker: &Thread) {
        if self.current.is_some() || self.silence_remaining > 0 || self.ended {
            return;
        }
        loop {
            match self.receiver.try_recv() {
                Ok(chunk) => {
                    worker.unpark();
                    if chunk.generation != self.generation {
                        continue;
                    }
                    self.format = chunk.format;
                    self.ended = chunk.samples.is_empty();
                    if !self.ended {
                        self.current = Some(chunk);
                    }
                    return;
                }
                Err(TryRecvError::Empty) => return,
                Err(TryRecvError::Disconnected) => {
                    self.ended = true;
                    return;
                }
            }
        }
    }

    fn next(&mut self, worker: &Thread, underruns: &AtomicU64) -> Option<f32> {
        self.refill(worker);
        if let Some(chunk) = &self.current {
            let sample = chunk.samples[self.offset];
            self.offset += 1;
            if self.offset == chunk.samples.len() {
                let chunk = self.current.take().unwrap();
                self.samples.fetch_sub(self.offset, Ordering::Relaxed);
                let _ = self.recycle.try_send(chunk.samples);
                self.offset = 0;
            }
            return Some(sample);
        }
        if self.ended {
            return None;
        }
        if self.silence_remaining == 0 {
            // Resume only at a frame boundary, so a stereo underrun cannot
            // swap the channel order of the next block.
            underruns.fetch_add(1, Ordering::Relaxed);
            self.silence_remaining = usize::from(self.format.channels);
        }
        self.silence_remaining -= 1;
        Some(0.0)
    }
}

#[cfg(test)]
struct BufferedPcmLevel {
    samples: Arc<AtomicUsize>,
    samples_per_second: u64,
}

#[cfg(test)]
impl BufferedPcmLevel {
    fn buffered_ms(&self) -> u64 {
        self.samples.load(Ordering::Relaxed) as u64 * 1000 / self.samples_per_second
    }
}

pub struct BufferedAudioSource {
    queue: RefCell<RenderQueue>,
    commands: Sender<Seek>,
    worker: Thread,
    cancelled: Arc<AtomicBool>,
    duration: Option<Duration>,
    underruns: AtomicU64,
    render_started: bool,
}

impl BufferedAudioSource {
    #[cfg(test)]
    fn level(&self) -> BufferedPcmLevel {
        let queue = self.queue.borrow();
        BufferedPcmLevel {
            samples: queue.samples.clone(),
            samples_per_second: u64::from(queue.format.channels) * u64::from(queue.format.rate),
        }
    }

    pub fn new(
        source: impl Source + Send + 'static,
        start: Option<Duration>,
    ) -> Result<Self, String> {
        let format = Format::of(&source);
        if format.channels == 0 || format.rate == 0 {
            return Err("Invalid PCM format.".into());
        }
        let duration = source.total_duration();
        let (queue, pcm) = RenderQueue::pair(0, format);
        let (commands, requests) = mpsc::channel();
        let (ready, primed) = mpsc::channel();
        let cancelled = Arc::new(AtomicBool::new(false));
        let producer = producer::Producer {
            pcm,
            requests,
            cancelled: cancelled.clone(),
        };
        let worker = thread::Builder::new()
            .name("ofplayer-pcm-decode".into())
            .spawn(move || producer.run(source, start, ready))
            .map_err(|error| format!("Failed to start PCM decoder: {error}"))?;
        let buffered = Self {
            queue: RefCell::new(queue),
            commands,
            worker: worker.thread().clone(),
            cancelled,
            duration,
            underruns: AtomicU64::new(0),
            render_started: false,
        };
        primed
            .recv()
            .map_err(|_| "PCM decoder exited during startup.")?
            .map_err(|error| format!("Failed to seek PCM decoder: {error}"))?;
        Ok(buffered)
    }
}

impl Iterator for BufferedAudioSource {
    type Item = f32;

    fn next(&mut self) -> Option<f32> {
        if !self.render_started {
            audio_realtime::ensure_current_thread_realtime();
            self.render_started = true;
        }
        let queue = self.queue.get_mut();
        queue.next(&self.worker, &self.underruns)
    }
}

impl Source for BufferedAudioSource {
    fn current_span_len(&self) -> Option<usize> {
        let mut queue = self.queue.borrow_mut();
        queue.refill(&self.worker);
        Some(match &queue.current {
            Some(chunk) => chunk.samples.len() - queue.offset,
            None if queue.ended => 0,
            None => queue
                .silence_remaining
                .max(usize::from(queue.format.channels)),
        })
    }

    fn channels(&self) -> u16 {
        self.queue.borrow().format.channels
    }

    fn sample_rate(&self) -> u32 {
        self.queue.borrow().format.rate
    }

    fn total_duration(&self) -> Option<Duration> {
        self.duration
    }

    // Rodio calls Sink::try_seek from its mixer. PlaybackManager instead
    // primes a replacement source on the control side before attaching it.
    fn try_seek(&mut self, position: Duration) -> Result<(), SeekError> {
        let queue = self.queue.get_mut();
        let (fresh, pcm) = RenderQueue::pair(queue.generation.wrapping_add(1), queue.format);
        let (ready, primed) = mpsc::channel();
        let exited = |_| SeekError::Other(Box::new(io::Error::other("PCM decoder exited")));
        self.commands
            .send(Seek {
                position,
                queue: pcm,
                ready,
            })
            .map_err(|_| exited(()))?;
        self.worker.unpark();
        primed.recv().map_err(|_| exited(()))??;
        *queue = fresh;
        Ok(())
    }
}

impl Drop for BufferedAudioSource {
    fn drop(&mut self) {
        self.cancelled.store(true, Ordering::Release);
        self.worker.unpark();
        // This can run in the mixer. A decoder already in an OS read exits
        // on return from that read and must never be joined from here.
    }
}

#[cfg(test)]
#[path = "buffered_audio_source_tests.rs"]
mod tests;
