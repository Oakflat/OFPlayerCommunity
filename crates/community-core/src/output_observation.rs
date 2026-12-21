//! One bounded observation of actual voice frames per local output start.
use serde::Serialize;
use std::{
    sync::{
        atomic::{AtomicBool, AtomicU64, Ordering},
        mpsc::{self, SyncSender},
        Arc, OnceLock,
    },
    time::{Duration, Instant, SystemTime, UNIX_EPOCH},
};
const WINDOW: Duration = Duration::from_millis(500);
const GROWTH_SPAN: Duration = Duration::from_millis(100);
static ATTEMPT: AtomicU64 = AtomicU64::new(1);
#[derive(Clone, Debug, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct Snapshot {
    pub start_attempt: u64,
    pub start_called_unix_ms: u64,
    pub start_ack_delay_ms: Option<u64>,
    pub first_frame_delay_ms: Option<u64>,
    pub observed_frames: u64,
    pub observed_span_ms: u64,
    pub observation_window_ms: u64,
    pub window_state: &'static str,
}
#[derive(Clone)]
pub(crate) struct Tracker {
    pub snapshot: Snapshot,
    origin: Instant,
    baseline: u64,
    first: Option<Duration>,
    last_growth: Option<Duration>,
    valid: Arc<AtomicBool>,
    finalized: bool,
}
impl Tracker {
    pub fn begin(origin: Instant, unix_ms: u64, baseline: u64) -> Self {
        Self {
            snapshot: Snapshot {
                start_attempt: ATTEMPT.fetch_add(1, Ordering::Relaxed),
                start_called_unix_ms: unix_ms,
                start_ack_delay_ms: None,
                first_frame_delay_ms: None,
                observed_frames: 0,
                observed_span_ms: 0,
                observation_window_ms: 500,
                window_state: "pending",
            },
            origin,
            baseline,
            first: None,
            last_growth: None,
            valid: Arc::new(AtomicBool::new(true)),
            finalized: false,
        }
    }
    pub fn ack(&mut self, now: Instant) {
        self.snapshot.start_ack_delay_ms = Some(ms(now.saturating_duration_since(self.origin)));
    }
    pub fn cancel(&mut self) {
        self.valid.store(false, Ordering::Release);
        self.snapshot.window_state = "cancelled";
        self.finalized = true;
    }
    pub fn is_valid(&self) -> bool {
        self.valid.load(Ordering::Acquire)
    }
    pub fn observe(&mut self, now: Instant, samples: u64) -> Option<Event> {
        if self.finalized || !self.is_valid() || self.snapshot.start_ack_delay_ms.is_none() {
            return None;
        }
        let elapsed = now.saturating_duration_since(self.origin);
        // A late tick finalizes the window without counting its late frames.
        if elapsed <= WINDOW {
            let frames = samples.saturating_sub(self.baseline);
            if frames > self.snapshot.observed_frames {
                let first = *self.first.get_or_insert(elapsed);
                self.last_growth = Some(elapsed);
                self.snapshot.first_frame_delay_ms = Some(ms(first));
                self.snapshot.observed_frames = frames;
                self.snapshot.observed_span_ms = ms(elapsed.saturating_sub(first));
            }
        }
        if elapsed < WINDOW {
            return None;
        }
        self.finalized = true;
        self.snapshot.window_state = match self.first.zip(self.last_growth) {
            None => "no-frame-progress",
            Some((first, last)) if last.saturating_sub(first) >= GROWTH_SPAN => {
                "window-frame-growth"
            }
            Some(_) => "first-frame-only",
        };
        Some(Event {
            snapshot: self.snapshot.clone(),
            valid: self.valid.clone(),
        })
    }
}
fn ms(value: Duration) -> u64 {
    value.as_millis().min(u128::from(u64::MAX)) as u64
}
pub(crate) fn unix_ms() -> u64 {
    ms(SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .unwrap_or_default())
}
pub(crate) struct Event {
    snapshot: Snapshot,
    valid: Arc<AtomicBool>,
}
// Initialized during output preparation, never by the real-time voice worker.
static WRITER: OnceLock<Option<SyncSender<Event>>> = OnceLock::new();

pub(crate) fn prepare_writer() {
    WRITER.get_or_init(|| {
        let (sender, receiver) = mpsc::sync_channel::<Event>(8);
        std::thread::Builder::new()
            .name("ofplayer-output-observation-log".into())
            .spawn(move || {
                while let Ok(event) = receiver.recv() {
                    if event.valid.load(Ordering::Acquire) {
                        if let Ok(json) = serde_json::to_string(&event.snapshot) {
                            eprintln!("ofplayer-output-observation {json}");
                        }
                    }
                }
            })
            .ok()
            .map(|_| sender)
    });
}

pub(crate) fn publish(event: Event) {
    if let Some(Some(writer)) = WRITER.get() {
        let _ = writer.try_send(event);
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    fn tracker() -> Tracker {
        let mut tracker = Tracker::begin(Instant::now(), 1000, 100);
        tracker.ack(tracker.origin);
        tracker
    }
    #[test]
    fn no_start_ack_cannot_be_output_success() {
        let mut t = tracker();
        t.snapshot.start_ack_delay_ms = None;
        assert!(t.observe(t.origin + WINDOW, 200).is_none());
        assert_eq!(t.snapshot.first_frame_delay_ms, None);
        t.cancel();
        assert!(!t.is_valid());
    }
    #[test]
    fn static_frames_are_not_output_progress() {
        let mut t = tracker();
        t.ack(t.origin + Duration::from_millis(2));
        assert!(t
            .observe(t.origin + Duration::from_millis(100), 100)
            .is_none());
        let e = t.observe(t.origin + WINDOW, 100).unwrap();
        assert_eq!(e.snapshot.window_state, "no-frame-progress");
        assert_eq!(e.snapshot.first_frame_delay_ms, None);
        assert_eq!(e.snapshot.start_ack_delay_ms, Some(2));
        assert!(t.observe(t.origin + WINDOW, 200).is_none());
    }
    #[test]
    fn first_and_window_growth_are_distinct() {
        let mut t = tracker();
        t.ack(t.origin);
        t.observe(t.origin + Duration::from_millis(10), 110);
        let e = t.observe(t.origin + WINDOW, 110).unwrap();
        assert_eq!(e.snapshot.window_state, "first-frame-only");
        assert_eq!(e.snapshot.observed_frames, 10);
        let mut t = tracker();
        t.observe(t.origin + Duration::from_millis(10), 110);
        t.observe(t.origin + Duration::from_millis(499), 120);
        let e = t.observe(t.origin + WINDOW, 120).unwrap();
        assert_eq!(e.snapshot.window_state, "window-frame-growth");
        assert_eq!(e.snapshot.observed_span_ms, 489);
    }
    #[test]
    fn late_growth_is_not_inside_window() {
        let mut t = tracker();
        t.observe(t.origin + Duration::from_millis(10), 110);
        let e = t
            .observe(t.origin + Duration::from_millis(501), 120)
            .unwrap();
        assert_eq!(e.snapshot.window_state, "first-frame-only");
        assert_eq!(e.snapshot.observed_frames, 10);
    }
    #[test]
    fn pause_or_replacement_cancels_queued_attempt() {
        let mut old = tracker();
        old.observe(old.origin + Duration::from_millis(10), 110);
        let event = old.observe(old.origin + WINDOW, 120).unwrap();
        let next = tracker();
        assert_ne!(old.snapshot.start_attempt, next.snapshot.start_attempt);
        old.cancel();
        assert!(!event.valid.load(Ordering::Acquire));
        assert!(next.is_valid());
        assert!(old.observe(old.origin + WINDOW, 200).is_none());
    }
    #[test]
    fn cancelling_before_first_or_between_growth_suppresses_window() {
        for after_first in [false, true] {
            let mut t = tracker();
            t.ack(t.origin);
            if after_first {
                t.observe(t.origin + Duration::from_millis(10), 110);
            }
            t.cancel();
            assert!(t.observe(t.origin + WINDOW, 120).is_none());
            assert_eq!(t.snapshot.window_state, "cancelled");
        }
    }
}
