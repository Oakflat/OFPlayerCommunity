//! Opt-in, local-file-only WASAPI exclusive renderer. COM stays on one thread;
//! bounded PCM production keeps disk/decoder latency out of output controls.
//! This is not an integer-preserving (bit-perfect) decoder path.
use rodio::Source;
use serde::Serialize;
use std::{
    collections::VecDeque,
    sync::{
        atomic::{AtomicBool, AtomicU32, AtomicU64, Ordering},
        mpsc, Arc, Mutex,
    },
    thread::{self, JoinHandle},
    time::Duration,
};
use windows::{
    core::GUID,
    Win32::{
        Foundation::{CloseHandle, HANDLE, WAIT_OBJECT_0, WAIT_TIMEOUT},
        Media::Audio::{
            eConsole, eRender, IAudioClient, IAudioClock, IAudioRenderClient, IMMDeviceEnumerator,
            MMDeviceEnumerator, AUDCLNT_E_BUFFER_SIZE_NOT_ALIGNED, AUDCLNT_SHAREMODE_EXCLUSIVE,
            AUDCLNT_STREAMFLAGS_EVENTCALLBACK, WAVEFORMATEX, WAVEFORMATEXTENSIBLE,
            WAVEFORMATEXTENSIBLE_0,
        },
        System::Com::{
            CoCreateInstance, CoInitializeEx, CoUninitialize, CLSCTX_ALL, COINIT_MULTITHREADED,
        },
        System::Threading::{CreateEventW, ResetEvent, SetEvent, WaitForMultipleObjects},
    },
};

const PCM_BLOCK_FRAMES: usize = 1024;
const PCM_RESERVE_MS: usize = 600;
// Two device-driven packets, 20 ms each (or the driver's larger default).
// Decoded PCM reserve is independent of the hardware scheduling period.
const ENDPOINT_PERIOD_100NS: i64 = 200_000;

#[derive(Clone, Debug, PartialEq, Eq, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct OutputDiagnostics {
    pub scheduling: &'static str,
    pub sample_rate: u32,
    pub buffer_frames: u32,
    pub empty_buffer_events: u64,
    pub decoder_starvations: u64,
    pub max_service_gap_us: u64,
    pub packets_written: u64,
}

#[derive(Default)]
struct RenderHealth {
    empty_buffer_events: AtomicU64,
    decoder_starvations: AtomicU64,
    max_service_gap_us: AtomicU64,
    packets_written: AtomicU64,
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
enum Encoding {
    Float32,
    Pcm24In32,
    Pcm32,
    Pcm24,
    Pcm16,
}
impl Encoding {
    fn bits(self) -> u16 {
        match self {
            Self::Pcm16 => 16,
            Self::Pcm24 => 24,
            _ => 32,
        }
    }
    fn valid_bits(self) -> u16 {
        if self == Self::Pcm24In32 {
            24
        } else {
            self.bits()
        }
    }
    fn name(self) -> &'static str {
        match self {
            Self::Float32 => "f32",
            Self::Pcm16 => "i16",
            Self::Pcm24 | Self::Pcm24In32 => "i24",
            Self::Pcm32 => "i32",
        }
    }
}

fn validate_format(rate: u32, channels: u16) -> Result<(), String> {
    if !(8_000..=384_000).contains(&rate) || !(1..=2).contains(&channels) {
        return Err("wasapi-exclusive-format-unsupported".into());
    }
    Ok(())
}

fn wave_format(rate: u32, channels: u16, encoding: Encoding, legacy: bool) -> WAVEFORMATEXTENSIBLE {
    let align = channels * (encoding.bits() / 8);
    WAVEFORMATEXTENSIBLE {
        Format: WAVEFORMATEX {
            wFormatTag: if legacy {
                if encoding == Encoding::Float32 {
                    3
                } else {
                    1
                }
            } else {
                0xfffe
            },
            nChannels: channels,
            nSamplesPerSec: rate,
            nAvgBytesPerSec: rate * u32::from(align),
            nBlockAlign: align,
            wBitsPerSample: encoding.bits(),
            cbSize: if legacy { 0 } else { 22 },
        },
        Samples: WAVEFORMATEXTENSIBLE_0 {
            wValidBitsPerSample: encoding.valid_bits(),
        },
        dwChannelMask: if channels == 1 { 4 } else { 3 },
        SubFormat: GUID::from_u128(if encoding == Encoding::Float32 {
            0x00000003_0000_0010_8000_00aa00389b71
        } else {
            0x00000001_0000_0010_8000_00aa00389b71
        }),
    }
}

fn choose_format(mut supported: impl FnMut(Encoding, bool) -> bool) -> Option<(Encoding, bool)> {
    // No alternate rates or channel layouts: unsupported source rate falls
    // back to the separately labelled shared renderer, never hidden SRC.
    for encoding in [
        Encoding::Float32,
        Encoding::Pcm24In32,
        Encoding::Pcm32,
        Encoding::Pcm24,
        Encoding::Pcm16,
    ] {
        if supported(encoding, false) {
            return Some((encoding, false));
        }
        if encoding != Encoding::Pcm24In32 && supported(encoding, true) {
            return Some((encoding, true));
        }
    }
    None
}

fn pack_sample(sample: f32, volume: f32, encoding: Encoding, target: &mut [u8]) {
    let scaled = sample * volume;
    let sample = if scaled.is_finite() {
        scaled.clamp(-1.0, 1.0)
    } else {
        0.0
    };
    if encoding == Encoding::Float32 {
        target.copy_from_slice(&sample.to_le_bytes());
        return;
    }
    let bits = encoding.valid_bits();
    let scale = (1u64 << (bits - 1)) as f64;
    let value = (f64::from(sample) * scale)
        .round()
        .clamp(-scale, scale - 1.0) as i32;
    let bytes = if encoding == Encoding::Pcm24In32 {
        (value << 8).to_le_bytes()
    } else {
        value.to_le_bytes()
    };
    target.copy_from_slice(&bytes[..target.len()]);
}

fn clock_frames(position: u64, frequency: u64, rate: u32) -> u64 {
    ((u128::from(position) * u128::from(rate)) / u128::from(frequency)).min(u128::from(u64::MAX))
        as u64
}

// Device time includes zero-fill on a decoder stall and the last packet's
// unused tail. Only actual source frames advance the media cursor.
struct PacketSpan {
    device_start: u64,
    device_end: u64,
    media_start: u64,
    media_frames: u64,
}
struct RenderTimeline {
    packets: VecDeque<PacketSpan>,
    submitted: u64,
    media_submitted: u64,
    consumed: u64,
    last_media_end: u64,
}
impl RenderTimeline {
    fn new() -> Self {
        Self {
            packets: VecDeque::with_capacity(128),
            submitted: 0,
            media_submitted: 0,
            consumed: 0,
            last_media_end: 0,
        }
    }
    fn submit(
        &mut self,
        device_position: u64,
        frames: u32,
        media_frames: u32,
    ) -> Result<(), String> {
        if self.packets.len() == 128 {
            return Err("wasapi-exclusive-clock-stalled".into());
        }
        let start = self.submitted.max(device_position);
        self.packets.push_back(PacketSpan {
            device_start: start,
            device_end: start + u64::from(frames),
            media_start: self.media_submitted,
            media_frames: u64::from(media_frames),
        });
        self.submitted = start + u64::from(frames);
        self.media_submitted += u64::from(media_frames);
        if media_frames > 0 {
            self.last_media_end = start + u64::from(media_frames);
        }
        Ok(())
    }
    fn observe(&mut self, device_position: u64) -> u64 {
        while self
            .packets
            .front()
            .is_some_and(|p| device_position >= p.device_end)
        {
            let p = self.packets.pop_front().unwrap();
            self.consumed = self.consumed.max(p.media_start + p.media_frames);
        }
        if let Some(p) = self.packets.front() {
            self.consumed = self.consumed.max(
                p.media_start
                    + device_position
                        .saturating_sub(p.device_start)
                        .min(p.media_frames),
            );
        }
        self.consumed.min(self.media_submitted)
    }
    fn restart_from_consumed(&mut self) {
        self.packets.clear();
        self.submitted = 0;
        self.media_submitted = self.consumed;
        self.last_media_end = 0;
    }
}

fn observe_output(
    timeline: &mut RenderTimeline,
    inflight: &mut VecDeque<f32>,
    channels: u16,
    position: u64,
    cursor: &AtomicU64,
) {
    let previous = timeline.consumed;
    let consumed = timeline.observe(position);
    let samples = (consumed - previous) as usize * usize::from(channels);
    inflight.drain(..samples);
    cursor.store(consumed, Ordering::Release);
}

fn restore_unplayed(inflight: &mut VecDeque<f32>, pending: &mut VecDeque<f32>) {
    while let Some(sample) = inflight.pop_back() {
        pending.push_front(sample);
    }
}

fn fill_packet(
    pending: &mut VecDeque<f32>,
    bytes: &mut [u8],
    channels: u16,
    encoding: Encoding,
    gain: f32,
) -> u32 {
    let width = usize::from(encoding.bits() / 8);
    let sample_count =
        (pending.len() / usize::from(channels) * usize::from(channels)).min(bytes.len() / width);
    for target in bytes[..sample_count * width].chunks_exact_mut(width) {
        pack_sample(pending.pop_front().unwrap(), gain, encoding, target);
    }
    // Exclusive event mode requires whole packets, including the final one.
    bytes[sample_count * width..].fill(0);
    (sample_count / usize::from(channels)) as u32
}

fn read_pcm_block(source: &mut dyn Source, rate: u32, channels: u16) -> Result<Vec<f32>, String> {
    let mut samples = Vec::with_capacity(PCM_BLOCK_FRAMES * usize::from(channels));
    for _ in 0..PCM_BLOCK_FRAMES {
        if source.sample_rate() != rate || source.channels() != channels {
            return Err("wasapi-exclusive-source-format-changed".into());
        }
        for channel in 0..channels {
            match source.next() {
                Some(sample) => samples.push(sample),
                None if channel == 0 => return Ok(samples),
                None => return Err("wasapi-exclusive-incomplete-frame".into()),
            }
        }
    }
    Ok(samples)
}

struct WakeEvent(HANDLE);
// Windows kernel events support simultaneous SetEvent and waits. Arc keeps
// this handle alive until both its caller and worker have released it.
unsafe impl Send for WakeEvent {}
unsafe impl Sync for WakeEvent {}
impl WakeEvent {
    fn new() -> Result<Self, String> {
        unsafe { CreateEventW(None, false, false, None) }
            .map(Self)
            .map_err(|e| e.to_string())
    }
    fn signal(&self) -> Result<(), String> {
        unsafe { SetEvent(self.0) }.map_err(|e| e.to_string())
    }
}
impl Drop for WakeEvent {
    fn drop(&mut self) {
        let _ = unsafe { CloseHandle(self.0) };
    }
}

struct ComScope;
impl ComScope {
    fn enter() -> Result<Self, String> {
        unsafe { CoInitializeEx(None, COINIT_MULTITHREADED).ok() }.map_err(|e| e.to_string())?;
        Ok(Self)
    }
}
impl Drop for ComScope {
    fn drop(&mut self) {
        unsafe { CoUninitialize() };
    }
}

struct Device {
    client: IAudioClient,
    render: IAudioRenderClient,
    clock: IAudioClock,
    clock_frequency: u64,
    // Kept alive until all COM services have been released.
    event: WakeEvent,
    frames: u32,
    encoding: Encoding,
}

impl Device {
    fn open(rate: u32, channels: u16) -> Result<Self, String> {
        unsafe {
            let devices: IMMDeviceEnumerator =
                CoCreateInstance(&MMDeviceEnumerator, None, CLSCTX_ALL)
                    .map_err(|e| e.to_string())?;
            // Match CPAL's WASAPI default role, so falling back to shared
            // output does not select a different role-specific endpoint.
            let device = devices
                .GetDefaultAudioEndpoint(eRender, eConsole)
                .map_err(|e| e.to_string())?;
            let mut client: IAudioClient = device
                .Activate(CLSCTX_ALL, None)
                .map_err(|e| e.to_string())?;
            let (encoding, legacy) = choose_format(|encoding, legacy| {
                let format = wave_format(rate, channels, encoding, legacy);
                client
                    .IsFormatSupported(AUDCLNT_SHAREMODE_EXCLUSIVE, &format.Format, None)
                    .0
                    == 0
            })
            .ok_or("wasapi-exclusive-format-unsupported")?;
            let format = wave_format(rate, channels, encoding, legacy);
            let mut default_period = 0;
            client
                .GetDevicePeriod(Some(&mut default_period), None)
                .map_err(|e| e.to_string())?;
            let mut period = ENDPOINT_PERIOD_100NS.max(default_period);
            let initialize = client.Initialize(
                AUDCLNT_SHAREMODE_EXCLUSIVE,
                AUDCLNT_STREAMFLAGS_EVENTCALLBACK,
                period,
                period,
                &format.Format,
                None,
            );
            if let Err(error) = initialize {
                if error.code() != AUDCLNT_E_BUFFER_SIZE_NOT_ALIGNED {
                    return Err(format!("wasapi-exclusive-unavailable: {error}"));
                }
                let aligned_frames = client.GetBufferSize().map_err(|e| e.to_string())?;
                period = ((10_000_000u64 * u64::from(aligned_frames) + u64::from(rate) / 2)
                    / u64::from(rate)) as i64;
                // Initialize cannot be retried on the same COM client.
                drop(client);
                client = device
                    .Activate(CLSCTX_ALL, None)
                    .map_err(|e| e.to_string())?;
                client
                    .Initialize(
                        AUDCLNT_SHAREMODE_EXCLUSIVE,
                        AUDCLNT_STREAMFLAGS_EVENTCALLBACK,
                        period,
                        period,
                        &format.Format,
                        None,
                    )
                    .map_err(|e| format!("wasapi-exclusive-unavailable: {e}"))?;
            }
            let event = WakeEvent::new()?;
            client.SetEventHandle(event.0).map_err(|e| e.to_string())?;
            let frames = client.GetBufferSize().map_err(|e| e.to_string())?;
            if frames == 0 {
                return Err("wasapi-exclusive-empty-buffer".into());
            }
            let render = client.GetService().map_err(|e| e.to_string())?;
            let clock: IAudioClock = client.GetService().map_err(|e| e.to_string())?;
            let clock_frequency = clock.GetFrequency().map_err(|e| e.to_string())?;
            if clock_frequency == 0 {
                return Err("wasapi-exclusive-invalid-clock-frequency".into());
            }
            Ok(Self {
                client,
                render,
                clock,
                clock_frequency,
                event,
                frames,
                encoding,
            })
        }
    }
    fn position(&self, rate: u32) -> Result<u64, String> {
        let mut position = 0;
        unsafe { self.clock.GetPosition(&mut position, None) }.map_err(|e| e.to_string())?;
        Ok(clock_frames(position, self.clock_frequency, rate))
    }
    fn write_packet(
        &self,
        pending: &mut VecDeque<f32>,
        inflight: &mut VecDeque<f32>,
        channels: u16,
        gain: f32,
    ) -> Result<u32, String> {
        let width = usize::from(self.encoding.bits() / 8);
        let samples = pending
            .len()
            .min(self.frames as usize * usize::from(channels));
        if inflight.len() + samples > inflight.capacity() {
            return Err("wasapi-exclusive-clock-stalled".into());
        }
        let buffer = unsafe { self.render.GetBuffer(self.frames) }.map_err(|e| e.to_string())?;
        let bytes = unsafe {
            std::slice::from_raw_parts_mut(
                buffer,
                self.frames as usize * usize::from(channels) * width,
            )
        };
        // Retain only not-yet-played PCM so Stop/Reset can re-prime a USB
        // driver's event stream without losing the remainder of either packet.
        inflight.extend(pending.iter().take(samples).copied());
        let media_frames = fill_packet(pending, bytes, channels, self.encoding, gain);
        unsafe { self.render.ReleaseBuffer(self.frames, 0) }.map_err(|e| e.to_string())?;
        Ok(media_frames)
    }
}
impl Drop for Device {
    fn drop(&mut self) {
        let _ = unsafe { self.client.Stop() };
    }
}

enum Command {
    Start,
    Pause,
}
type Request = (Command, mpsc::SyncSender<Result<(), String>>);

pub(crate) struct ExclusiveOutput {
    commands: mpsc::Sender<Request>,
    wake: Arc<WakeEvent>,
    cancel: Arc<AtomicBool>,
    volume: Arc<AtomicU32>,
    cursor: Arc<AtomicU64>,
    pub completed: Arc<AtomicBool>,
    pub failure: Arc<Mutex<Option<String>>>,
    worker: Option<JoinHandle<()>>,
    pub sample_rate: u32,
    pub channels: u16,
    pub bit_depth: u32,
    pub sample_format: &'static str,
    buffer_frames: u32,
    health: Arc<RenderHealth>,
}

impl ExclusiveOutput {
    pub fn prepare(
        mut source: Box<dyn Source + Send>,
        rate: u32,
        channels: u16,
        volume: f32,
    ) -> Result<Self, String> {
        validate_format(rate, channels)?;
        let wake = Arc::new(WakeEvent::new()?);
        let worker_wake = wake.clone();
        let cancel = Arc::new(AtomicBool::new(false));
        let volume = Arc::new(AtomicU32::new(volume.to_bits()));
        let cursor = Arc::new(AtomicU64::new(0));
        let completed = Arc::new(AtomicBool::new(false));
        let failure = Arc::new(Mutex::new(None));
        // Time-based reserve: a fixed eight 512-frame blocks provided only
        // 85 ms at 48 kHz, and 11 ms at 384 kHz. Decode/file scheduling stalls
        // must not immediately starve the time-critical endpoint writer.
        let reserve_frames = rate as usize * PCM_RESERVE_MS / 1000;
        let block_count = reserve_frames.div_ceil(PCM_BLOCK_FRAMES).max(2);
        let (pcm_tx, pcm_rx) = mpsc::sync_channel::<Result<Vec<f32>, String>>(block_count);
        let health = Arc::new(RenderHealth::default());
        let worker_health = health.clone();
        let producer_cancel = cancel.clone();
        // This producer never accesses COM or account/network state. The caller
        // must supply only local decoders. Dropping the receiver unblocks send.
        thread::Builder::new()
            .name("ofp-exclusive-decode".into())
            .spawn(move || {
                let _scheduling = crate::audio_realtime::AudioDecodeThreadGuard::enter();
                while !producer_cancel.load(Ordering::Acquire) {
                    let samples = match read_pcm_block(source.as_mut(), rate, channels) {
                        Ok(samples) => samples,
                        Err(error) => {
                            let _ = pcm_tx.send(Err(error));
                            break;
                        }
                    };
                    let eof = samples.is_empty();
                    if pcm_tx.send(Ok(samples)).is_err() || eof {
                        break;
                    }
                }
            })
            .map_err(|e| e.to_string())?;
        let (commands, requests) = mpsc::channel::<Request>();
        let (ready_tx, ready_rx) = mpsc::sync_channel(1);
        let (worker_cancel, worker_volume, worker_cursor, worker_completed, worker_failure) = (
            cancel.clone(),
            volume.clone(),
            cursor.clone(),
            completed.clone(),
            failure.clone(),
        );
        let worker = thread::Builder::new()
            .name("ofp-wasapi-exclusive".into())
            .spawn(move || {
                let result = (|| -> Result<(), String> {
                    let mut pending = VecDeque::with_capacity(
                        (reserve_frames + PCM_BLOCK_FRAMES) * usize::from(channels),
                    );
                    let mut eof = false;
                    let deadline = std::time::Instant::now() + Duration::from_secs(3);
                    while pending.len() < reserve_frames * usize::from(channels) && !eof {
                        let samples = pcm_rx
                            .recv_timeout(
                                deadline.saturating_duration_since(std::time::Instant::now()),
                            )
                            .map_err(|_| "wasapi-exclusive-decode-timeout")??;
                        eof = samples.is_empty();
                        pending.extend(samples);
                    }
                    if pending.is_empty() {
                        return Err("wasapi-exclusive-empty-source".into());
                    }
                    let _com = ComScope::enter()?;
                    let device = Device::open(rate, channels)?;
                    // Account for drivers that round up the requested size;
                    // no VecDeque growth is needed in the rendering loop.
                    pending.reserve(
                        (device.frames as usize * 128 + PCM_BLOCK_FRAMES) * usize::from(channels),
                    );
                    let mut inflight = VecDeque::with_capacity(
                        device.frames as usize * 128 * usize::from(channels),
                    );
                    let _scheduling = crate::audio_realtime::AudioRealtimeThreadGuard::enter();
                    let encoding = device.encoding;
                    let mut timeline = RenderTimeline::new();
                    let mut started = false;
                    let mut last_service = std::time::Instant::now();
                    let mut last_event = last_service;
                    // Prime exactly one complete packet before allowing Start.
                    let media_frames = device.write_packet(
                        &mut pending,
                        &mut inflight,
                        channels,
                        f32::from_bits(worker_volume.load(Ordering::Acquire)),
                    )?;
                    timeline.submit(0, device.frames, media_frames)?;
                    worker_health
                        .packets_written
                        .fetch_add(1, Ordering::Relaxed);
                    ready_tx
                        .send(Ok((encoding, device.frames)))
                        .map_err(|_| "wasapi-exclusive-cancelled")?;
                    loop {
                        if worker_cancel.load(Ordering::Acquire) {
                            break;
                        }
                        // A separate event wakes controls, even when the device
                        // is stopped or its driver stops sending audio events.
                        while let Ok((command, ack)) = requests.try_recv() {
                            let was_started = started;
                            let result = match command {
                                Command::Start if started => Ok(()),
                                Command::Pause if !started => Ok(()),
                                Command::Start => unsafe {
                                    // SetEventHandle's contract requires a
                                    // nonsignaled event for every Start.
                                    ResetEvent(device.event.0).and_then(|_| device.client.Start())
                                },
                                Command::Pause => unsafe { device.client.Stop() },
                            }
                            .map_err(|e| e.to_string());
                            if result.is_ok() {
                                started = matches!(command, Command::Start);
                                if started && !was_started {
                                    last_service = std::time::Instant::now();
                                    last_event = last_service;
                                }
                                observe_output(
                                    &mut timeline,
                                    &mut inflight,
                                    channels,
                                    device.position(rate)?,
                                    &worker_cursor,
                                );
                                if was_started && !started {
                                    // Some USB event drivers stop notifying after
                                    // Stop/Start alone. Reset and re-prime from
                                    // the frozen device cursor, not decode head.
                                    restore_unplayed(&mut inflight, &mut pending);
                                    unsafe { device.client.Reset() }.map_err(|e| e.to_string())?;
                                    unsafe { ResetEvent(device.event.0) }
                                        .map_err(|e| e.to_string())?;
                                    timeline.restart_from_consumed();
                                    let media_frames = device.write_packet(
                                        &mut pending,
                                        &mut inflight,
                                        channels,
                                        f32::from_bits(worker_volume.load(Ordering::Acquire)),
                                    )?;
                                    timeline.submit(0, device.frames, media_frames)?;
                                    worker_health
                                        .packets_written
                                        .fetch_add(1, Ordering::Relaxed);
                                }
                            }
                            let failed = result.as_ref().err().cloned();
                            let _ = ack.send(result);
                            if let Some(error) = failed {
                                return Err(error);
                            }
                        }
                        let position = device.position(rate)?;
                        observe_output(
                            &mut timeline,
                            &mut inflight,
                            channels,
                            position,
                            &worker_cursor,
                        );
                        while !eof
                            && pending.len()
                                < reserve_frames.max(device.frames as usize) * usize::from(channels)
                        {
                            match pcm_rx.try_recv() {
                                Ok(Ok(samples)) if samples.is_empty() => eof = true,
                                Ok(Ok(samples)) => pending.extend(samples),
                                Ok(Err(error)) => return Err(error),
                                Err(mpsc::TryRecvError::Empty) => break,
                                Err(mpsc::TryRecvError::Disconnected) => {
                                    return Err("wasapi-exclusive-decoder-disconnected".into())
                                }
                            }
                        }
                        if started
                            && eof
                            && pending.is_empty()
                            && position >= timeline.last_media_end
                        {
                            unsafe { device.client.Stop() }.map_err(|e| e.to_string())?;
                            worker_completed.store(true, Ordering::Release);
                            return Ok(());
                        }
                        if started && last_event.elapsed() > Duration::from_secs(2) {
                            return Err("wasapi-exclusive-event-timeout".into());
                        }
                        let handles = [worker_wake.0, device.event.0];
                        // A stale notification after Stop does not authorize
                        // another write into the driver's paused ping-pong buffers.
                        let wait = unsafe {
                            WaitForMultipleObjects(
                                if started { &handles } else { &handles[..1] },
                                false,
                                100,
                            )
                        };
                        if wait == WAIT_OBJECT_0 || wait == WAIT_TIMEOUT {
                            continue;
                        }
                        if wait.0 != WAIT_OBJECT_0.0 + 1 {
                            return Err(format!("wasapi-exclusive-wait-failed: {}", wait.0));
                        }
                        let now = std::time::Instant::now();
                        if started {
                            worker_health.max_service_gap_us.fetch_max(
                                now.duration_since(last_service)
                                    .as_micros()
                                    .min(u64::MAX as u128) as u64,
                                Ordering::Relaxed,
                            );
                        }
                        last_service = now;
                        last_event = now;
                        let position = device.position(rate)?;
                        observe_output(
                            &mut timeline,
                            &mut inflight,
                            channels,
                            position,
                            &worker_cursor,
                        );
                        if started && position >= timeline.submitted && !(eof && pending.is_empty())
                        {
                            worker_health
                                .empty_buffer_events
                                .fetch_add(1, Ordering::Relaxed);
                        }
                        let media_frames = device.write_packet(
                            &mut pending,
                            &mut inflight,
                            channels,
                            f32::from_bits(worker_volume.load(Ordering::Acquire)),
                        )?;
                        if media_frames < device.frames && !eof {
                            worker_health
                                .decoder_starvations
                                .fetch_add(1, Ordering::Relaxed);
                        }
                        timeline.submit(position, device.frames, media_frames)?;
                        worker_health
                            .packets_written
                            .fetch_add(1, Ordering::Relaxed);
                    }
                    Ok(())
                })();
                if let Err(error) = result {
                    *worker_failure.lock().unwrap_or_else(|p| p.into_inner()) = Some(error.clone());
                    let _ = ready_tx.try_send(Err(error));
                }
            })
            .map_err(|e| {
                cancel.store(true, Ordering::Release);
                e.to_string()
            })?;
        let mut output = Self {
            commands,
            wake,
            cancel,
            volume,
            cursor,
            completed,
            failure,
            worker: Some(worker),
            sample_rate: rate,
            channels,
            bit_depth: 0,
            sample_format: "",
            buffer_frames: 0,
            health,
        };
        let (encoding, frames) = ready_rx
            .recv_timeout(Duration::from_secs(5))
            .map_err(|_| "wasapi-exclusive-open-timeout")??;
        output.bit_depth = u32::from(encoding.valid_bits());
        output.sample_format = encoding.name();
        output.buffer_frames = frames;
        Ok(output)
    }
    fn command(&self, command: Command) -> Result<(), String> {
        let (tx, rx) = mpsc::sync_channel(1);
        self.commands
            .send((command, tx))
            .map_err(|_| "wasapi-exclusive-output-closed")?;
        self.wake.signal()?;
        rx.recv_timeout(Duration::from_secs(2)).map_err(|_| {
            self.cancel.store(true, Ordering::Release);
            "wasapi-exclusive-control-timeout"
        })?
    }
    pub fn start(&self) -> Result<(), String> {
        self.command(Command::Start)
    }
    pub fn pause(&self) -> Result<(), String> {
        self.command(Command::Pause)
    }
    pub fn cursor_seconds(&self) -> f64 {
        self.cursor.load(Ordering::Acquire) as f64 / f64::from(self.sample_rate)
    }
    pub fn set_volume(&self, volume: f32) {
        self.volume.store(volume.to_bits(), Ordering::Release);
    }
    pub fn diagnostics(&self) -> OutputDiagnostics {
        OutputDiagnostics {
            scheduling: "device-event",
            sample_rate: self.sample_rate,
            buffer_frames: self.buffer_frames,
            empty_buffer_events: self.health.empty_buffer_events.load(Ordering::Relaxed),
            decoder_starvations: self.health.decoder_starvations.load(Ordering::Relaxed),
            max_service_gap_us: self.health.max_service_gap_us.load(Ordering::Relaxed),
            packets_written: self.health.packets_written.load(Ordering::Relaxed),
        }
    }
}
impl Drop for ExclusiveOutput {
    fn drop(&mut self) {
        self.cancel.store(true, Ordering::Release);
        let _ = self.wake.signal();
        // Wait for COM release before allowing a new exclusive client to open.
        if let Some(worker) = self.worker.take() {
            let _ = worker.join();
        }
        // One summary per output lifetime, on the owner thread after release.
        eprintln!(
            "ofplayer-wasapi-output {}",
            serde_json::to_string(&self.diagnostics()).unwrap_or_default()
        );
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    #[ignore = "explicit silent device probe with delayed decoding; no account or media files"]
    fn real_exclusive_survives_bounded_decoder_stalls() {
        assert!(std::env::var_os("OFPLAYER_EXCLUSIVE_REAL_DEVICE_TEST").is_some());
        struct StalledSource {
            samples: usize,
            stalls: Arc<AtomicU32>,
        }
        impl Iterator for StalledSource {
            type Item = f32;
            fn next(&mut self) -> Option<f32> {
                if self.samples >= 48_000 * 2 * 3 {
                    return None;
                }
                // A quarter-second scheduling/disk hiccup during sustained
                // playback must be absorbed without starving the endpoint.
                if self.samples > 0 && self.samples.is_multiple_of(72_000) {
                    self.stalls.fetch_add(1, Ordering::Relaxed);
                    thread::sleep(Duration::from_millis(250));
                }
                self.samples += 1;
                Some(0.0)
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
                48_000
            }
            fn total_duration(&self) -> Option<Duration> {
                Some(Duration::from_secs(3))
            }
        }
        let stalls = Arc::new(AtomicU32::new(0));
        let output = ExclusiveOutput::prepare(
            Box::new(StalledSource {
                samples: 0,
                stalls: stalls.clone(),
            }),
            48_000,
            2,
            0.0,
        )
        .unwrap();
        output.start().unwrap();
        let deadline = std::time::Instant::now() + Duration::from_secs(6);
        while !output.completed.load(Ordering::Acquire) && std::time::Instant::now() < deadline {
            assert!(output.failure.lock().unwrap().is_none());
            thread::sleep(Duration::from_millis(20));
        }
        assert!(output.completed.load(Ordering::Acquire));
        assert_eq!(stalls.load(Ordering::Relaxed), 3);
        assert_eq!(output.cursor_seconds(), 3.0);
        let health = output.diagnostics();
        assert_eq!(health.empty_buffer_events, 0, "{health:?}");
        assert_eq!(health.decoder_starvations, 0, "{health:?}");
        eprintln!("Bounded decoder stalls: 3 x 250 ms absorbed; {health:?}");
    }

    #[test]
    fn exclusive_format_negotiation_keeps_rate_and_channels() {
        assert!(validate_format(44_100, 2).is_ok());
        assert!(validate_format(96_000, 1).is_ok());
        assert!(validate_format(0, 2).is_err());
        assert!(validate_format(48_000, 6).is_err());
        let chosen = choose_format(|format, legacy| format == Encoding::Pcm24 && legacy).unwrap();
        let wave = wave_format(96_000, 2, chosen.0, chosen.1);
        let (rate, channels, align, bytes, extra) = (
            wave.Format.nSamplesPerSec,
            wave.Format.nChannels,
            wave.Format.nBlockAlign,
            wave.Format.nAvgBytesPerSec,
            wave.Format.cbSize,
        );
        assert_eq!(
            (rate, channels, align, bytes, extra),
            (96_000, 2, 6, 576_000, 0)
        );
        assert!(choose_format(|_, _| false).is_none());
    }
    #[test]
    fn pcm_packing_clamps_rounds_aligns_and_silences_nonfinite() {
        let mut b = [0u8; 4];
        pack_sample(1.0, 1.0, Encoding::Pcm16, &mut b[..2]);
        assert_eq!(&b[..2], &[0xff, 0x7f]);
        pack_sample(-1.0, 1.0, Encoding::Pcm24, &mut b[..3]);
        assert_eq!(&b[..3], &[0, 0, 0x80]);
        pack_sample(0.5, 1.0, Encoding::Pcm24In32, &mut b);
        assert_eq!(b, [0, 0, 0, 0x40]);
        pack_sample(1.0, 1.0, Encoding::Pcm32, &mut b);
        assert_eq!(i32::from_le_bytes(b), i32::MAX);
        pack_sample(f32::NAN, 1.0, Encoding::Float32, &mut b);
        assert_eq!(b, [0; 4]);
        pack_sample(0.5, 0.25, Encoding::Float32, &mut b);
        assert_eq!(f32::from_le_bytes(b), 0.125);
    }
    #[test]
    fn device_cursor_never_counts_unsubmitted_or_pending_audio() {
        // Drivers may use bytes, frames or another frequency for their clock.
        assert_eq!(clock_frames(192_000, 192_000, 48_000), 48_000);
        let mut t = RenderTimeline::new();
        t.submit(0, 960, 960).unwrap();
        assert_eq!(t.observe(0), 0);
        assert_eq!(t.observe(400), 400);
        assert_eq!(t.observe(300), 400);
        assert_eq!(t.observe(3000), 960);
        // A late write after a device drain must not skip source frames.
        t.submit(3000, 960, 500).unwrap();
        assert_eq!(t.observe(3200), 1160);
        assert_eq!(t.observe(3900), 1460);
        assert_eq!(t.last_media_end, 3500);
    }
    #[test]
    fn packet_clock_excludes_silence_and_waits_for_last_media_frame() {
        let mut t = RenderTimeline::new();
        t.submit(0, 960, 960).unwrap();
        t.submit(0, 960, 0).unwrap();
        assert_eq!(t.observe(1800), 960);
        t.submit(1800, 960, 123).unwrap();
        assert_eq!(t.last_media_end, 2043);
        assert_eq!(t.observe(2000), 1040);
        assert_eq!(t.observe(2042), 1082);
        assert_eq!(t.observe(2043), 1083);
        assert_eq!(t.observe(100_000), 1083);
    }
    #[test]
    fn source_and_device_packet_boundaries_preserve_stereo_samples() {
        // Decoder blocks (1024) and device packets deliberately do not align.
        // Independent ramp oracle detects drops, repeats, channel swaps and
        // stale nonzero bytes in a short final packet, unlike silence probes.
        for packet_frames in [127, 960, 1024, 1056] {
            let input: Vec<f32> = (0..4407)
                .flat_map(|i| {
                    let v = (i % 2000) as f32 / 4096.0;
                    [v, -v]
                })
                .collect();
            let mut source = rodio::buffer::SamplesBuffer::new(2, 48_000, input.clone());
            let mut pending = VecDeque::new();
            let mut eof = false;
            let mut output = Vec::new();
            while !eof || !pending.is_empty() {
                while !eof && pending.len() < packet_frames * 2 {
                    let block = read_pcm_block(&mut source, 48_000, 2).unwrap();
                    eof = block.is_empty();
                    pending.extend(block);
                }
                let mut bytes = vec![0xa5; packet_frames * 2 * 2];
                let n = fill_packet(&mut pending, &mut bytes, 2, Encoding::Pcm16, 1.0) as usize;
                output.extend(
                    bytes[..n * 4]
                        .as_chunks::<2>()
                        .0
                        .iter()
                        .map(|b| i16::from_le_bytes(*b)),
                );
                assert!(bytes[n * 4..].iter().all(|b| *b == 0));
            }
            let expected: Vec<i16> = (0..4407)
                .flat_map(|i| {
                    let v = ((i % 2000) * 8) as i16;
                    [v, -v]
                })
                .collect();
            assert_eq!(output, expected, "packet size {packet_frames}");
        }
    }
    #[test]
    fn stalled_device_clock_has_bounded_bookkeeping() {
        let mut t = RenderTimeline::new();
        for _ in 0..128 {
            t.submit(0, 960, 960).unwrap();
        }
        assert_eq!(
            t.submit(0, 960, 960).unwrap_err(),
            "wasapi-exclusive-clock-stalled"
        );
    }
    #[test]
    fn pause_reprime_retains_every_unplayed_sample_and_cursor() {
        let mut timeline = RenderTimeline::new();
        timeline.submit(0, 4, 4).unwrap();
        timeline.submit(0, 4, 2).unwrap();
        let mut inflight = VecDeque::from([0., 1., 2., 3., 4., 5., 6., 7., 8., 9., 10., 11.]);
        let mut pending = VecDeque::from([12., 13., 14., 15.]);
        let cursor = AtomicU64::new(0);
        observe_output(&mut timeline, &mut inflight, 2, 3, &cursor);
        assert_eq!(cursor.load(Ordering::Acquire), 3);
        restore_unplayed(&mut inflight, &mut pending);
        assert_eq!(
            pending,
            VecDeque::from([6., 7., 8., 9., 10., 11., 12., 13., 14., 15.])
        );
        timeline.restart_from_consumed();
        assert_eq!(timeline.observe(0), 3);
        timeline.submit(0, 4, 4).unwrap();
        assert_eq!(timeline.observe(1), 4);
        assert_eq!(timeline.observe(4), 7);
    }

    #[test]
    #[ignore = "explicit device probe: briefly reserves the system default output; no account or media files"]
    fn real_exclusive_silence_probe() {
        let mut accepted = 0;
        for rate in [44_100, 48_000, 96_000] {
            let source_frames = rate as usize + 13;
            let source = rodio::buffer::SamplesBuffer::new(2, rate, vec![0.0; source_frames * 2]);
            let output = match ExclusiveOutput::prepare(Box::new(source), rate, 2, 0.0) {
                Ok(output) => output,
                Err(error) if error == "wasapi-exclusive-format-unsupported" => {
                    eprintln!("exclusive silence probe: rate={rate} unsupported by default device; no alternate rate opened");
                    continue;
                }
                Err(error) => panic!("exclusive silence probe failed at {rate}: {error}"),
            };
            accepted += 1;
            assert_eq!(output.sample_rate, rate);
            output.start().unwrap();
            output.start().unwrap();
            thread::sleep(Duration::from_millis(160));
            output.pause().unwrap();
            let paused = output.cursor_seconds();
            assert!(paused > 0.0 && paused < 1.0, "invalid cursor: {paused}");
            thread::sleep(Duration::from_millis(80));
            assert_eq!(output.cursor_seconds(), paused);
            output.start().unwrap();
            let deadline = std::time::Instant::now() + Duration::from_secs(3);
            while !output.completed.load(Ordering::Acquire) && std::time::Instant::now() < deadline
            {
                assert!(
                    output.failure.lock().unwrap().is_none(),
                    "{:?}",
                    output.failure.lock().unwrap()
                );
                thread::sleep(Duration::from_millis(20));
            }
            assert!(output.completed.load(Ordering::Acquire));
            assert_eq!(
                output.cursor_seconds(),
                source_frames as f64 / f64::from(rate)
            );
            eprintln!(
                "exclusive silence probe: rate={rate}, format={}, validBits={}, cursor={}",
                output.sample_format,
                output.bit_depth,
                output.cursor_seconds()
            );
        }
        assert!(
            accepted > 0,
            "No supported exclusive rate was exercised on this device"
        );
    }
}
