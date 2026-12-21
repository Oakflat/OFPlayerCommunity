use super::*;
use rodio::buffer::SamplesBuffer;
use std::time::Instant;

const WAIT: Duration = Duration::from_secs(3);

fn wait_until(mut predicate: impl FnMut() -> bool) {
    let deadline = Instant::now() + WAIT;
    while !predicate() {
        assert!(
            Instant::now() < deadline,
            "producer did not reach checkpoint"
        );
        thread::sleep(Duration::from_millis(1));
    }
}

#[test]
fn passes_every_stereo_sample_through_prime_and_eof() {
    let expected: Vec<_> = (0..9054).map(|index| index as f32 + 0.25).collect();
    let source = SamplesBuffer::new(2, 48_000, expected.clone());
    let duration = source.total_duration();
    let mut buffered = BufferedAudioSource::new(source, None).unwrap();
    assert_eq!(buffered.channels(), 2);
    assert_eq!(buffered.sample_rate(), 48_000);
    assert_eq!(buffered.total_duration(), duration);
    assert_eq!(buffered.current_span_len(), Some(BLOCK_FRAMES * 2));
    assert_eq!(buffered.next(), Some(expected[0]));
    assert_eq!(buffered.current_span_len(), Some(BLOCK_FRAMES * 2 - 1));
    assert_eq!(buffered.by_ref().collect::<Vec<_>>(), expected[1..]);
    assert_eq!(buffered.underruns.load(Ordering::Relaxed), 0);
    assert_eq!(buffered.next(), None);
}

struct StalledSource {
    index: usize,
    entered: Sender<()>,
    release: Receiver<()>,
    dropped: Sender<()>,
}

impl Iterator for StalledSource {
    type Item = f32;

    fn next(&mut self) -> Option<f32> {
        if self.index == 200 {
            assert_eq!(thread::current().name(), Some("ofplayer-pcm-decode"));
            self.entered.send(()).unwrap();
            self.release.recv_timeout(WAIT).unwrap();
        }
        self.index += 1;
        Some(self.index as f32)
    }
}

impl Source for StalledSource {
    fn current_span_len(&self) -> Option<usize> {
        None
    }

    fn channels(&self) -> u16 {
        2
    }

    fn sample_rate(&self) -> u32 {
        1000
    }

    fn total_duration(&self) -> Option<Duration> {
        None
    }
}

impl Drop for StalledSource {
    fn drop(&mut self) {
        let _ = self.dropped.send(());
    }
}

fn stalled_source() -> (BufferedAudioSource, Sender<()>, Receiver<()>) {
    let (entered, waiting) = mpsc::channel();
    let (resume, release) = mpsc::channel();
    let (dropped, done) = mpsc::channel();
    let buffered = BufferedAudioSource::new(
        StalledSource {
            index: 0,
            entered,
            release,
            dropped,
        },
        None,
    )
    .unwrap();
    waiting.recv_timeout(WAIT).unwrap();
    (buffered, resume, done)
}

#[test]
fn stalls_insert_silence_and_resume_without_swapping_stereo_channels() {
    let (mut buffered, resume, done) = stalled_source();
    assert_eq!(buffered.level().buffered_ms(), 100);
    for index in 1..=200 {
        assert_eq!(buffered.next(), Some(index as f32));
    }
    for _ in 0..9 {
        assert_eq!(buffered.next(), Some(0.0));
    }
    resume.send(()).unwrap();
    wait_until(|| buffered.level().buffered_ms() >= 200);
    assert_eq!(buffered.next(), Some(0.0));
    assert_eq!(buffered.next(), Some(201.0));
    assert_eq!(buffered.next(), Some(202.0));
    assert_eq!(buffered.underruns.load(Ordering::Relaxed), 5);
    drop(buffered);
    done.recv_timeout(WAIT).unwrap();
}

#[test]
fn dropping_during_inflight_decode_does_not_wait_for_the_decoder() {
    let (buffered, resume, done) = stalled_source();
    drop(buffered);
    resume
        .send(())
        .expect("Drop returned while the decoder was still blocked");
    done.recv_timeout(WAIT).unwrap();
}

#[test]
fn dropping_a_full_queue_wakes_and_releases_its_source() {
    let (buffered, resume, done) = stalled_source();
    resume.send(()).unwrap();
    wait_until(|| buffered.level().buffered_ms() >= 700);
    drop(buffered);
    done.recv_timeout(WAIT).unwrap();
}

#[test]
fn seek_replaces_a_full_generation_and_primes_at_the_exact_target() {
    let samples = (0..4000).map(|index| index as f32).collect::<Vec<_>>();
    let source = SamplesBuffer::new(2, 1000, samples);
    let mut buffered = BufferedAudioSource::new(source, None).unwrap();
    assert_eq!(buffered.next(), Some(0.0));
    assert_eq!(buffered.next(), Some(1.0));
    wait_until(|| buffered.level().buffered_ms() >= 700);
    buffered.try_seek(Duration::from_secs(1)).unwrap();
    assert_eq!(buffered.queue.borrow().generation, 1);
    assert!(buffered.level().buffered_ms() >= 100);
    for expected in 2000..2200 {
        assert_eq!(buffered.next(), Some(expected as f32));
    }
    buffered.try_seek(Duration::ZERO).unwrap();
    assert_eq!(buffered.queue.borrow().generation, 2);
    assert_eq!(buffered.next(), Some(0.0));
    assert_eq!(buffered.next(), Some(1.0));
}

#[test]
fn failed_seek_returns_inner_error_and_keeps_queued_samples() {
    let (mut buffered, resume, done) = stalled_source();
    resume.send(()).unwrap();
    wait_until(|| buffered.level().buffered_ms() >= 700);
    assert_eq!(buffered.next(), Some(1.0));
    assert!(matches!(
        buffered.try_seek(Duration::from_secs(1)),
        Err(SeekError::NotSupported { .. })
    ));
    assert_eq!(buffered.queue.borrow().generation, 0);
    assert_eq!(buffered.next(), Some(2.0));
    drop(buffered);
    done.recv_timeout(WAIT).unwrap();
}

#[test]
fn high_rate_reserve_is_time_based_and_bounded() {
    let source = SamplesBuffer::new(2, 384_000, vec![0.5; 384_000 * 2]);
    let buffered = BufferedAudioSource::new(source, None).unwrap();
    wait_until(|| buffered.level().buffered_ms() >= 600);
    assert!(buffered.level().buffered_ms() <= 620);
}
