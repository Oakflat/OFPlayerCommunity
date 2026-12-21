//! Thread-confined XAudio2 shared-mode output. The session never holds a COM voice.
use rodio::Source;
#[path = "pcm_refill_policy.rs"]
mod pcm_refill_policy;
use pcm_refill_policy::RefillPolicy;
#[path = "output_observation.rs"]
mod output_observation;
use output_observation::Tracker as OutputProgressTracker;
use std::{
    collections::VecDeque,
    sync::{
        atomic::{AtomicBool, AtomicU64, Ordering},
        mpsc::{self, Receiver, Sender},
        Arc, Condvar, Mutex,
    },
    thread::{self, JoinHandle},
    time::{Duration, Instant},
};
use windows::Win32::Media::Audio::XAudio2::{
    IXAudio2, IXAudio2MasteringVoice, IXAudio2SourceVoice, XAudio2CreateWithVersionInfo,
    XAUDIO2_BUFFER, XAUDIO2_DEFAULT_PROCESSOR, XAUDIO2_MAX_SAMPLE_RATE, XAUDIO2_VOICE_NOPITCH,
    XAUDIO2_VOICE_STATE,
};
use windows::Win32::Media::Audio::{AudioCategory_Media, WAVEFORMATEX};
use windows::Win32::System::Com::{CoInitializeEx, CoUninitialize, COINIT_MULTITHREADED};

const CHUNK_FRAMES: usize = 4096;
const MAX_QUEUED: usize = 3;

struct PcmChunk {
    bytes: Vec<u8>,
    frames: u64,
}

#[derive(Default)]
struct SupplyState {
    chunks: VecDeque<PcmChunk>,
    decoded_frames: u64,
    played_frames: u64,
    playing: bool,
    preparing: bool,
    initial: bool,
    refill_policy: RefillPolicy,
    logged_running_ms: u64,
    eof: bool,
    finished: bool,
}

impl SupplyState {
    fn ahead_frames(&self) -> u64 {
        self.decoded_frames.saturating_sub(self.played_frames)
    }
}

/// One output owns one bounded decoded queue. The producer never owns a voice,
/// and the voice thread never calls a decoder or waits for a range response.
struct PcmSupply {
    state: Mutex<SupplyState>,
    changed: Condvar,
    cancelled: AtomicBool,
    maximum_frames: AtomicU64,
    prepared_frames: AtomicU64,
    active_prepared_frames: AtomicU64,
    sample_rate: u32,
    chunk_frames: usize,
}

impl PcmSupply {
    fn new(sample_rate: u32) -> Arc<Self> {
        Arc::new(Self {
            state: Mutex::new(SupplyState {
                initial: true,
                ..Default::default()
            }),
            changed: Condvar::new(),
            cancelled: AtomicBool::new(false),
            maximum_frames: AtomicU64::new((u64::from(sample_rate) * 1200).div_ceil(1000)),
            prepared_frames: AtomicU64::new((u64::from(sample_rate) * 500).div_ceil(1000)),
            active_prepared_frames: AtomicU64::new((u64::from(sample_rate) * 500).div_ceil(1000)),
            sample_rate,
            chunk_frames: (sample_rate as usize / 5).clamp(1, CHUNK_FRAMES),
        })
    }

    fn cancel(&self) {
        self.cancelled.store(true, Ordering::Release);
        if let Ok(mut state) = self.state.lock() {
            state.chunks.clear();
        }
        self.changed.notify_all();
    }

    fn observe_refill(&self, sample: Option<(u64, u64)>) {
        if self.cancelled.load(Ordering::Acquire) {
            return;
        }
        if let Ok(mut state) = self.state.lock() {
            if state.refill_policy.observe(sample) {
                self.maximum_frames.store(
                    (u64::from(self.sample_rate) * state.refill_policy.running_ms()).div_ceil(1000),
                    Ordering::Release,
                );
                self.prepared_frames.store(
                    (u64::from(self.sample_rate) * state.refill_policy.prepared_ms())
                        .div_ceil(1000),
                    Ordering::Release,
                );
                let running = state.refill_policy.running_ms();
                if running.abs_diff(state.logged_running_ms) >= 250 || running == 1200 {
                    state.logged_running_ms = running;
                    eprintln!(
                        "ofplayer-pcm-target {}",
                        serde_json::json!({"stage":"refill-target","preparedMs":state.refill_policy.prepared_ms(),"runningMs":running})
                    );
                }
                self.changed.notify_all();
            }
        }
    }

    fn mode(&self, playing: bool, preparing: bool) -> Result<(), String> {
        let mut state = self
            .state
            .lock()
            .map_err(|_| "XAudio2 PCM supply is unavailable.")?;
        if preparing && !state.preparing {
            self.active_prepared_frames.store(
                self.prepared_frames.load(Ordering::Acquire),
                Ordering::Release,
            );
        }
        state.playing = playing;
        state.preparing = preparing;
        self.changed.notify_one();
        Ok(())
    }
}

struct PcmProducer {
    supply: Arc<PcmSupply>,
    worker: Option<JoinHandle<()>>,
}

impl PcmProducer {
    fn start(
        mut pcm: Box<dyn Source + Send>,
        channels: u16,
        supply: Arc<PcmSupply>,
    ) -> Result<Self, String> {
        let owned = supply.clone();
        let worker = thread::Builder::new().name("ofplayer-pcm-supply".into()).spawn(move || {
            let _scheduling = crate::audio_realtime::AudioDecodeThreadGuard::enter();
            // EOF and an unexpected producer exit are distinct. This guard also
            // wakes the consumer if a Source panics outside the supply mutex.
            struct Finished(Arc<PcmSupply>);
            impl Drop for Finished {
                fn drop(&mut self) {
                    if let Ok(mut state) = self.0.state.lock() { state.finished = true; }
                    self.0.changed.notify_all();
                }
            }
            let _finished = Finished(owned.clone());
            let mut diagnostic_count = 0;
            let mut refill_sequence = 0;
            loop {
                let frames = {
                    let Ok(mut state) = owned.state.lock() else { return; };
                    loop {
                        if owned.cancelled.load(Ordering::Acquire) || state.eof { return; }
                        let limit = if state.initial { owned.chunk_frames as u64 }
                            else if state.playing { owned.maximum_frames.load(Ordering::Acquire) }
                            else if state.preparing { owned.active_prepared_frames.load(Ordering::Acquire) }
                            else { 0 };
                        let available = limit.saturating_sub(state.ahead_frames());
                        // Keep normal playback chunks stable. Small credits
                        // from each voice poll must not create thousands of
                        // tiny buffers; only the explicit paused fill needs a
                        // final partial chunk to reach its exact boundary.
                        if available >= owned.chunk_frames as u64
                            || (state.preparing && !state.playing && available > 0) {
                            break available.min(owned.chunk_frames as u64) as usize;
                        }
                        let Ok(next) = owned.changed.wait(state) else { return; };
                        state = next;
                    }
                };
                let started = Instant::now();
                let mut bytes = Vec::with_capacity(frames * channels as usize * 4);
                let mut eof = false;
                for _ in 0..frames * channels as usize {
                    if owned.cancelled.load(Ordering::Acquire) { return; }
                    match pcm.next() {
                        Some(sample) => bytes.extend_from_slice(&sample.to_le_bytes()),
                        None => { eof = true; break; }
                    }
                }
                // A cancelled generation cannot publish PCM after a blocked
                // Source::next returns, even when the source itself is local.
                if owned.cancelled.load(Ordering::Acquire) { return; }
                refill_sequence += 1;
                owned.observe_refill(Some((refill_sequence, started.elapsed().as_millis().min(u128::from(u64::MAX)) as u64)));
                let decoded = bytes.len() as u64 / (u64::from(channels) * 4);
                if diagnostic_count < 8 && started.elapsed() >= Duration::from_millis(250) {
                    diagnostic_count += 1;
                    eprintln!("ofplayer-pcm-supply {}", serde_json::json!({"stage":"decode-wait","elapsedMs":started.elapsed().as_millis().min(u64::MAX as u128) as u64,"frames":decoded}));
                }
                let Ok(mut state) = owned.state.lock() else { return; };
                if owned.cancelled.load(Ordering::Acquire) { return; }
                state.initial = false;
                state.eof = eof;
                if decoded > 0 {
                    state.decoded_frames = state.decoded_frames.saturating_add(decoded);
                    state.chunks.push_back(PcmChunk { bytes, frames: decoded });
                }
                owned.changed.notify_all();
                if eof { return; }
            }
        }).map_err(|error| format!("Failed to start PCM supply: {error}"))?;
        Ok(Self {
            supply,
            worker: Some(worker),
        })
    }
}

impl Drop for PcmProducer {
    fn drop(&mut self) {
        self.supply.cancel();
        if let Some(worker) = self.worker.take() {
            if worker.is_finished() {
                let _ = worker.join();
            }
            // A bounded blocking reader may still own its decoder, but never
            // the voice or its submitted PCM. Cancellation fences its result.
        }
    }
}

pub(crate) fn validate_source_format(sample_rate: u32, channels: u16) -> Result<(), String> {
    if sample_rate == 0 || channels == 0 || channels > 8 {
        return Err("XAudio2 source format is unsupported.".into());
    }
    if sample_rate > XAUDIO2_MAX_SAMPLE_RATE {
        return Err(format!(
            "XAudio2 cannot play {sample_rate} Hz PCM (maximum {XAUDIO2_MAX_SAMPLE_RATE} Hz). Select the system audio engine for this track."
        ));
    }
    Ok(())
}

enum Command {
    Start(Sender<Result<(), String>>),
    Pause(Sender<Result<(), String>>),
    Cursor(Sender<Result<u64, String>>),
    Volume(f32, Sender<Result<(), String>>),
    Stop,
}

struct ObservationLifetime(Arc<Mutex<Option<OutputProgressTracker>>>);
impl Drop for ObservationLifetime {
    fn drop(&mut self) {
        if let Ok(mut tracker) = self.0.lock() {
            if let Some(tracker) = tracker.as_mut() {
                tracker.cancel();
            }
        }
    }
}

#[derive(Default)]
struct VoiceCompletion {
    done: Mutex<bool>,
    changed: Condvar,
    #[cfg(test)]
    wait_started: Mutex<Option<Sender<()>>>,
}
impl VoiceCompletion {
    fn complete(&self) {
        if let Ok(mut done) = self.done.lock() {
            *done = true;
            self.changed.notify_all();
        }
    }
    fn wait_until(&self, deadline: Instant) -> bool {
        let Ok(done) = self.done.lock() else {
            return false;
        };
        if *done {
            return true;
        }
        #[cfg(test)]
        if let Some(observer) = self.wait_started.lock().unwrap().take() {
            let _ = observer.send(());
        }
        self.changed
            .wait_timeout_while(
                done,
                deadline.saturating_duration_since(Instant::now()),
                |done| !*done,
            )
            .map(|(done, _)| *done)
            .unwrap_or(false)
    }
}

pub struct XAudioOutput {
    progress_tracker: Arc<Mutex<Option<OutputProgressTracker>>>,

    commands: Sender<Command>,
    worker: Option<JoinHandle<()>>,
    voice_completion: Arc<VoiceCompletion>,
    pub completed: Arc<AtomicBool>,
    pub failure: Arc<Mutex<Option<String>>>,
    pub output_sample_rate: u32,
    pub output_channels: u16,
    source_sample_rate: u32,
    played_frames: Arc<AtomicU64>,
    supply: Arc<PcmSupply>,
}

impl XAudioOutput {
    pub(crate) fn prepare(
        source: Box<dyn Source + Send>,
        sample_rate: u32,
        channels: u16,
        volume: f32,
    ) -> Result<Self, String> {
        validate_source_format(sample_rate, channels)?;
        output_observation::prepare_writer();
        let (commands, receiver) = mpsc::channel();
        let (ready_tx, ready_rx) = mpsc::channel();
        let early_error_tx = ready_tx.clone();
        let completed = Arc::new(AtomicBool::new(false));
        let failure = Arc::new(Mutex::new(None));
        let played_frames = Arc::new(AtomicU64::new(0));
        let played_frames_worker = played_frames.clone();
        let progress_tracker = Arc::new(Mutex::new(None));
        let progress_tracker_worker = progress_tracker.clone();
        let supply = PcmSupply::new(sample_rate);
        let supply_worker = supply.clone();
        let completed_worker = Arc::clone(&completed);
        let failure_worker = Arc::clone(&failure);
        let voice_completion = Arc::new(VoiceCompletion::default());
        let worker_completion = voice_completion.clone();
        let worker = thread::Builder::new()
            .name("ofplayer-xaudio2".into())
            .spawn(move || {
                let result = run(
                    source,
                    OutputWorker {
                        sample_rate,
                        channels,
                        volume,
                        commands: receiver,
                        ready: ready_tx,
                        completed: completed_worker,
                        supply: supply_worker,
                        progress_tracker: progress_tracker_worker,
                        played_frames: played_frames_worker,
                    },
                );
                // `run` owns OutputState and COM voices. Returning proves all
                // voices were destroyed; publish before competing error locks.
                // A panic cannot publish this signal. The finished JoinHandle
                // remains the alternative proof after unwind has completed.
                worker_completion.complete();
                if let Err(error) = result {
                    let _ = early_error_tx.send(Err(error.clone()));
                    *failure_worker.lock().unwrap() = Some(error);
                }
            })
            .map_err(|e| format!("Failed to start XAudio2 worker: {e}"))?;
        match ready_rx.recv_timeout(Duration::from_secs(5)) {
            Ok(Ok((output_sample_rate, output_channels))) => Ok(Self {
                commands,
                worker: Some(worker),
                voice_completion,
                completed,
                failure,
                output_sample_rate,
                output_channels,
                source_sample_rate: sample_rate,
                played_frames,
                supply,
                progress_tracker,
            }),
            Ok(Err(error)) => {
                let _ = worker.join();
                Err(error)
            }
            Err(mpsc::RecvTimeoutError::Timeout) => {
                supply.cancel();
                let _ = commands.send(Command::Stop);
                // The voice worker remains responsive while a separate supply
                // worker finishes its bounded read and discards cancelled PCM.
                drop(worker);
                Err("XAudio2 output preparation timed out.".into())
            }
            Err(mpsc::RecvTimeoutError::Disconnected) => {
                let _ = worker.join();
                Err("XAudio2 output worker exited during preparation.".into())
            }
        }
    }

    fn cancel_observation(&self) {
        if let Ok(mut tracker) = self.progress_tracker.lock() {
            if let Some(tracker) = tracker.as_mut() {
                tracker.cancel();
            }
        }
    }

    pub fn start(&self) -> Result<(), String> {
        self.cancel_observation();
        self.control(Command::Start)
    }
    /// Actual submitted PCM consumed by the voice, published by its worker.
    /// Polling playback must never wait for a command or advance through underrun.
    pub(crate) fn cursor_seconds(&self) -> f64 {
        self.played_frames.load(Ordering::Acquire) as f64 / self.source_sample_rate as f64
    }
    pub(crate) fn voice_thread_finished(&self) -> bool {
        // This handle runs `run`, whose OutputState/Voices RAII owns every COM
        // voice. Finished therefore proves destruction, not merely EOF/errors.
        self.worker.as_ref().is_none_or(JoinHandle::is_finished)
    }
    pub(crate) fn wait_voice_silence_until(&self, deadline: Instant) -> bool {
        self.voice_thread_finished()
            || self.voice_completion.wait_until(deadline)
            || self.voice_thread_finished()
    }
    pub fn pause(&self) -> Result<(), String> {
        self.cancel_observation();
        self.control(Command::Pause)
    }
    pub(crate) fn paused_cursor_seconds(&self) -> Result<f64, String> {
        let (tx, rx) = mpsc::channel();
        self.commands
            .send(Command::Cursor(tx))
            .map_err(|_| self.error())?;
        let frames = rx
            .recv_timeout(Duration::from_secs(2))
            .map_err(|_| self.error())??;
        Ok(frames as f64 / self.source_sample_rate as f64)
    }
    pub fn set_volume(&self, volume: f32) -> Result<(), String> {
        self.control(|reply| Command::Volume(volume, reply))
    }
    fn control(
        &self,
        command: impl FnOnce(Sender<Result<(), String>>) -> Command,
    ) -> Result<(), String> {
        let (tx, rx) = mpsc::channel();
        self.commands.send(command(tx)).map_err(|_| self.error())?;
        rx.recv_timeout(Duration::from_secs(2))
            .map_err(|_| self.error())?
    }
    pub fn error(&self) -> String {
        self.failure
            .lock()
            .unwrap()
            .clone()
            .unwrap_or_else(|| "XAudio2 output worker stopped.".into())
    }
}

impl Drop for XAudioOutput {
    fn drop(&mut self) {
        self.cancel_observation();
        self.supply.cancel();
        let _ = self.commands.send(Command::Stop);
        drop(self.worker.take());
    }
}

struct Voices {
    _engine: IXAudio2,
    mastering: IXAudio2MasteringVoice,
    source: IXAudio2SourceVoice,
}
impl Drop for Voices {
    fn drop(&mut self) {
        unsafe {
            self.source.DestroyVoice();
            self.mastering.DestroyVoice();
        }
    }
}

struct OutputState {
    voices: Option<Voices>,
    queued: VecDeque<Vec<u8>>,
}
impl Drop for OutputState {
    fn drop(&mut self) {
        drop(self.voices.take());
    }
}

fn execute(
    command: Command,
    voice: &IXAudio2SourceVoice,
    playing: &mut bool,
    supply: &PcmSupply,
    progress_tracker: &Arc<Mutex<Option<OutputProgressTracker>>>,
) -> Result<bool, String> {
    if matches!(command, Command::Stop) {
        return Ok(false);
    }
    let result = match command {
        Command::Start(reply) => {
            let mut baseline = XAUDIO2_VOICE_STATE::default();
            unsafe {
                voice.GetState(&mut baseline, 0);
            }
            let origin = Instant::now();
            let unix_ms = output_observation::unix_ms();
            if let Ok(mut tracker) = progress_tracker.lock() {
                if let Some(old) = tracker.as_mut() {
                    old.cancel();
                }
                *tracker = Some(OutputProgressTracker::begin(
                    origin,
                    unix_ms,
                    baseline.SamplesPlayed,
                ));
            }
            let result =
                unsafe { voice.Start(0, 0) }.map_err(|e| format!("XAudio2 start failed: {e}"));
            if result.is_ok() {
                *playing = true;
                supply.mode(true, false)?;
                if let Ok(mut tracker) = progress_tracker.lock() {
                    if let Some(tracker) = tracker.as_mut() {
                        tracker.ack(Instant::now());
                    }
                }
            } else if let Ok(mut tracker) = progress_tracker.lock() {
                if let Some(tracker) = tracker.as_mut() {
                    tracker.cancel();
                }
            }
            let _ = reply.send(result.clone());
            result
        }
        Command::Pause(reply) => {
            if let Ok(mut tracker) = progress_tracker.lock() {
                if let Some(tracker) = tracker.as_mut() {
                    tracker.cancel();
                }
            }
            let result =
                unsafe { voice.Stop(0, 0) }.map_err(|e| format!("XAudio2 pause failed: {e}"));
            if result.is_ok() {
                *playing = false;
                // Refill at the stopped cursor without delaying Pause. The
                // producer parks at 500 ms; only Start grants voice playback.
                supply.mode(false, true)?;
            }
            let _ = reply.send(result.clone());
            result
        }
        Command::Cursor(reply) => {
            let result = if *playing {
                Err("XAudio2 output is not paused.".into())
            } else {
                let mut state = XAUDIO2_VOICE_STATE::default();
                unsafe {
                    voice.GetState(&mut state, 0);
                }
                Ok(state.SamplesPlayed)
            };
            let _ = reply.send(result);
            Ok(())
        }
        Command::Volume(value, reply) => {
            let result = unsafe { voice.SetVolume(value, 0) }
                .map_err(|e| format!("XAudio2 volume failed: {e}"));
            let _ = reply.send(result.clone());
            result
        }
        Command::Stop => return Ok(false),
    };
    result.map(|_| true)
}

struct OutputWorker {
    sample_rate: u32,
    channels: u16,
    volume: f32,
    commands: Receiver<Command>,
    ready: Sender<Result<(u32, u16), String>>,
    completed: Arc<AtomicBool>,
    supply: Arc<PcmSupply>,
    progress_tracker: Arc<Mutex<Option<OutputProgressTracker>>>,
    played_frames: Arc<AtomicU64>,
}

fn run(pcm: Box<dyn Source + Send>, worker: OutputWorker) -> Result<(), String> {
    let OutputWorker {
        sample_rate,
        channels,
        volume,
        commands,
        ready,
        completed,
        supply,
        progress_tracker,
        played_frames,
    } = worker;
    let _observation_lifetime = ObservationLifetime(progress_tracker.clone());
    struct ComGuard;
    impl Drop for ComGuard {
        fn drop(&mut self) {
            unsafe {
                CoUninitialize();
            }
        }
    }
    unsafe {
        CoInitializeEx(None, COINIT_MULTITHREADED)
            .ok()
            .map_err(|e| format!("XAudio2 COM initialization failed: {e}"))?;
    }
    let _com = ComGuard;
    let voices = match create_voices(sample_rate, channels, volume) {
        Ok(voices) => voices,
        Err(error) => {
            let _ = ready.send(Err(error.clone()));
            return Err(error);
        }
    };
    let details = unsafe { voices.mastering.GetVoiceDetails() };
    let output_format = (details.InputSampleRate, details.InputChannels as u16);
    let mut state = OutputState {
        voices: Some(voices),
        queued: VecDeque::new(),
    };
    let _producer = PcmProducer::start(pcm, channels, supply.clone())?;
    let _scheduling = crate::audio_realtime::AudioRealtimeThreadGuard::enter();
    let mut playing = false;
    let mut last_samples = 0;
    let mut last_progress = Instant::now();
    let mut submitted_frames = 0u64;
    let mut announced = false;
    let mut underflow = None;
    let mut diagnostic_count = 0;
    loop {
        if supply.cancelled.load(Ordering::Acquire) {
            return Ok(());
        }
        while let Ok(command) = commands.try_recv() {
            if !execute(
                command,
                &state.voices.as_ref().unwrap().source,
                &mut playing,
                &supply,
                &progress_tracker,
            )? {
                return Ok(());
            }
        }
        let mut voice_state = XAUDIO2_VOICE_STATE::default();
        unsafe {
            state
                .voices
                .as_ref()
                .unwrap()
                .source
                .GetState(&mut voice_state, 0);
        }
        let mut count = voice_state.BuffersQueued as usize;
        played_frames.store(voice_state.SamplesPlayed, Ordering::Release);
        let (eof, empty, finished) = {
            let mut pending = supply
                .state
                .lock()
                .map_err(|_| "XAudio2 PCM supply is unavailable.")?;
            pending.played_frames = voice_state.SamplesPlayed.min(submitted_frames);
            supply.changed.notify_one();
            (pending.eof, pending.chunks.is_empty(), pending.finished)
        };
        if finished && !eof {
            if supply.cancelled.load(Ordering::Acquire) {
                return Ok(());
            }
            return Err("XAudio2 PCM producer exited before end of stream.".into());
        }
        if playing {
            let event = progress_tracker.lock().ok().and_then(|mut tracker| {
                tracker
                    .as_mut()
                    .and_then(|tracker| tracker.observe(Instant::now(), voice_state.SamplesPlayed))
            });
            if let Some(event) = event {
                output_observation::publish(event);
            }
            if voice_state.SamplesPlayed != last_samples {
                last_samples = voice_state.SamplesPlayed;
                last_progress = Instant::now();
            } else if last_progress.elapsed() > Duration::from_secs(5) {
                return Err(if count == 0 {
                    "XAudio2 PCM supply stopped progressing.".into()
                } else {
                    "XAudio2 voice stopped progressing; output device may be unavailable.".into()
                });
            }
            if count == 0 && !eof {
                underflow.get_or_insert_with(Instant::now);
            } else if let Some(started) = underflow.take() {
                if diagnostic_count < 8 {
                    diagnostic_count += 1;
                    let voice_samples = voice_state.SamplesPlayed;
                    eprintln!(
                        "ofplayer-pcm-supply {}",
                        serde_json::json!({"stage":"underrun","elapsedMs":started.elapsed().as_millis().min(u64::MAX as u128) as u64,"voiceSamples":voice_samples})
                    );
                }
            }
        } else {
            last_progress = Instant::now();
            if let Some(started) = underflow.take() {
                if diagnostic_count < 8 {
                    diagnostic_count += 1;
                    let voice_samples = voice_state.SamplesPlayed;
                    eprintln!(
                        "ofplayer-pcm-supply {}",
                        serde_json::json!({"stage":"underrun","elapsedMs":started.elapsed().as_millis().min(u64::MAX as u128) as u64,"voiceSamples":voice_samples})
                    );
                }
            }
        }
        while state.queued.len() > count {
            state.queued.pop_front();
        }
        if eof && empty && count == 0 {
            if !announced {
                return Err("XAudio2 decoded source contains no PCM samples.".into());
            }
            completed.store(true, Ordering::Release);
            return Ok(());
        }
        // Move only ready PCM. Neither command handling nor voice progress can
        // be blocked by disk I/O or decoding.
        while count < MAX_QUEUED && (!announced || playing) {
            let chunk = supply
                .state
                .lock()
                .map_err(|_| "XAudio2 PCM supply is unavailable.")?
                .chunks
                .pop_front();
            if let Some(chunk) = chunk {
                if supply.cancelled.load(Ordering::Acquire) {
                    return Ok(());
                }
                let buffer = XAUDIO2_BUFFER {
                    AudioBytes: chunk.bytes.len() as u32,
                    pAudioData: chunk.bytes.as_ptr(),
                    ..Default::default()
                };
                unsafe {
                    state
                        .voices
                        .as_ref()
                        .unwrap()
                        .source
                        .SubmitSourceBuffer(&buffer, None)
                        .map_err(|e| format!("XAudio2 submit failed: {e}"))?;
                }
                submitted_frames = submitted_frames.saturating_add(chunk.frames);
                state.queued.push_back(chunk.bytes);
                count += 1;
                if !announced {
                    // Ready still requires real decoded/submitted PCM, with
                    // the caller's existing five-second preparation boundary.
                    announced = true;
                    let _ = ready.send(Ok(output_format));
                }
            } else {
                break;
            }
        }
        match commands.recv_timeout(Duration::from_millis(4)) {
            Ok(command) => {
                if !execute(
                    command,
                    &state.voices.as_ref().unwrap().source,
                    &mut playing,
                    &supply,
                    &progress_tracker,
                )? {
                    return Ok(());
                }
            }
            Err(mpsc::RecvTimeoutError::Disconnected) => return Ok(()),
            Err(mpsc::RecvTimeoutError::Timeout) => (),
        }
    }
}

fn create_voices(sample_rate: u32, channels: u16, volume: f32) -> Result<Voices, String> {
    unsafe {
        let mut engine = None;
        XAudio2CreateWithVersionInfo(&mut engine, 0, XAUDIO2_DEFAULT_PROCESSOR, 0)
            .map_err(|e| format!("XAudio2 initialization failed: {e}"))?;
        let engine = engine.ok_or("XAudio2 engine was not created.")?;
        let mut mastering = None;
        engine
            .CreateMasteringVoice(&mut mastering, 0, 0, 0, None, None, AudioCategory_Media)
            .map_err(|e| format!("XAudio2 default device failed: {e}"))?;
        let mastering = mastering.ok_or("XAudio2 mastering voice was not created.")?;
        let format = WAVEFORMATEX {
            wFormatTag: 3,
            nChannels: channels,
            nSamplesPerSec: sample_rate,
            nAvgBytesPerSec: sample_rate * u32::from(channels) * 4,
            nBlockAlign: channels * 4,
            wBitsPerSample: 32,
            cbSize: 0,
        };
        let mut source = None;
        if let Err(error) = engine.CreateSourceVoice(
            &mut source,
            &format,
            XAUDIO2_VOICE_NOPITCH,
            1.0,
            None,
            None,
            None,
        ) {
            mastering.DestroyVoice();
            return Err(format!("XAudio2 source voice failed: {error}"));
        }
        let source = source.ok_or("XAudio2 source voice was not created.")?;
        if let Err(error) = source.SetVolume(volume, 0) {
            source.DestroyVoice();
            mastering.DestroyVoice();
            return Err(format!("XAudio2 volume failed: {error}"));
        }
        Ok(Voices {
            _engine: engine,
            mastering,
            source,
        })
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn decoded_pcm_reaches_the_voice_queue_before_start() {
        let supply = PcmSupply::new(24_000);
        let source = rodio::buffer::SamplesBuffer::new(2, 24_000, vec![0.5; 96]);
        let _producer = PcmProducer::start(Box::new(source), 2, supply.clone()).unwrap();
        let (state, _) = supply
            .changed
            .wait_timeout_while(
                supply.state.lock().unwrap(),
                Duration::from_secs(2),
                |state| !state.finished,
            )
            .unwrap();
        let chunk = state
            .chunks
            .front()
            .expect("the voice needs initial PCM to announce readiness");
        assert_eq!(chunk.frames, 48);
        assert_eq!(chunk.bytes.len(), 96 * size_of::<f32>());
        assert_eq!(chunk.bytes[..4], 0.5_f32.to_le_bytes());
        assert!(state.eof);
    }
}
