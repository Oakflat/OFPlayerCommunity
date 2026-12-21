use cpal::{self, traits::DeviceTrait, traits::HostTrait};
use rodio::{source::SeekError, Decoder, OutputStream, OutputStreamBuilder, Sink, Source};
use rustfft::{num_complex::Complex, Fft, FftPlanner};
use serde::{Deserialize, Serialize};
use std::{
    fs::File,
    path::PathBuf,
    sync::{
        atomic::{AtomicBool, AtomicU32, AtomicU64, AtomicU8, AtomicUsize, Ordering},
        Arc, Mutex,
    },
    thread,
    time::{Duration, Instant, SystemTime, UNIX_EPOCH},
};

use crate::{
    audio_formats,
    audio_realtime::PlaybackBoostGuard,
    buffered_audio_source::BufferedAudioSource,
    dsd_playback::DsdPcmSource,
    system_media::{SystemMediaMetadata, SystemMediaSession, SystemPlaybackStatus},
};

const AUDIO_METER_LEVEL_COUNT: usize = 8;
const AUDIO_METER_FFT_SIZE: usize = 2048;
const AUDIO_METER_HOP_SIZE: usize = 1024;
const AUDIO_METER_RING_CAPACITY: usize = AUDIO_METER_FFT_SIZE * 8;
const AUDIO_METER_STALE_AFTER_MS: u64 = 700;
const AUDIO_METER_WORKER_IDLE_SLEEP_MS: u64 = 4;
const AUDIO_METER_GAIN: f32 = 34.0;
const AUDIO_METER_NOISE_FLOOR: f32 = 0.018;
const AUDIO_METER_ATTACK: f32 = 0.76;
const AUDIO_METER_RELEASE: f32 = 0.14;
const AUDIO_METER_BASELINE_ATTACK: f32 = 0.035;
const AUDIO_METER_BASELINE_RELEASE: f32 = 0.095;
const AUDIO_METER_PEAK_ATTACK: f32 = 0.32;
const AUDIO_METER_PEAK_RELEASE: f32 = 0.018;
const AUDIO_METER_FAST_ENERGY_ATTACK: f32 = 0.64;
const AUDIO_METER_FAST_ENERGY_RELEASE: f32 = 0.26;
const AUDIO_METER_SLOW_ENERGY_ATTACK: f32 = 0.075;
const AUDIO_METER_SLOW_ENERGY_RELEASE: f32 = 0.035;
const AUDIO_METER_LOCAL_CONTRAST_MIX: f32 = 0.16;
const AUDIO_METER_RHYTHM_BOOST: f32 = 0.42;
const AUDIO_METER_BANDS_HZ: [(f32, f32); AUDIO_METER_LEVEL_COUNT] = [
    (60.0, 120.0),
    (120.0, 250.0),
    (250.0, 500.0),
    (500.0, 1_000.0),
    (1_000.0, 2_000.0),
    (2_000.0, 4_000.0),
    (4_000.0, 8_000.0),
    (8_000.0, 12_000.0),
];
const AUDIO_METER_BAND_WEIGHTS: [f32; AUDIO_METER_LEVEL_COUNT] =
    [1.45, 1.35, 0.84, 0.78, 0.96, 1.2, 1.34, 1.08];
const AUDIO_METER_RHYTHM_WEIGHTS: [f32; AUDIO_METER_LEVEL_COUNT] =
    [1.18, 1.1, 0.96, 0.76, 0.54, 0.42, 0.32, 0.24];

#[derive(Clone, Copy, Debug, Eq, PartialEq, Serialize)]
#[serde(rename_all = "kebab-case")]
pub enum PlaybackStatus {
    Idle,
    Paused,
    Playing,
}

#[derive(Clone, Debug, PartialEq, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct PlaybackSnapshot {
    pub status: PlaybackStatus,
    /// 播放状态 revision（会话内单调递增）：换歌/播放暂停/seek/停止/自然结束都会推进，
    /// 用于接力事务 revision fencing 与客户端长轮询即时校正（验收 F02/F05）。
    pub playback_revision: u64,
    pub active_track_id: Option<String>,
    pub current_time: f64,
    pub duration: f64,
    pub volume: f64,
    pub ended_counter: u64,
    pub ended_track_id: Option<String>,
    pub error: Option<String>,
    pub backend: &'static str,
    pub signal_path: Option<PlaybackSignalPath>,
    pub audio_levels: Vec<f32>,
}

#[derive(Debug, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct LoadTrackRequest {
    pub track_id: String,
    pub path: String,
    pub autoplay: bool,
    pub start_time: Option<f64>,
    pub duration_hint: Option<f64>,
    pub sample_rate: Option<u32>,
    pub bit_depth: Option<u32>,
    pub volume: Option<f64>,
    pub delete_on_release: Option<bool>,
    pub media: Option<LoadTrackMediaMetadata>,
}

#[derive(Debug, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct SeekRequest {
    pub seconds: f64,
}

#[derive(Debug, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct VolumeRequest {
    pub volume: f64,
}

#[derive(Debug, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct OutputDevicePreferenceRequest {
    pub device_id: Option<String>,
}

#[derive(Clone, Debug, PartialEq, Eq, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct AudioEngineStatus {
    pub preferred_engine: &'static str,
    pub active_engine: Option<&'static str>,
    pub engines: Vec<AudioEngineOption>,
    pub error: Option<String>,
    #[cfg(target_os = "windows")]
    pub exclusive_diagnostics: Option<crate::wasapi_output::OutputDiagnostics>,
}

#[derive(Clone, Debug, PartialEq, Eq, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct AudioEngineOption {
    pub id: &'static str,
    pub name: &'static str,
    pub available: bool,
}

#[derive(Clone, Debug, Default, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct LoadTrackMediaMetadata {
    pub title: Option<String>,
    pub artist: Option<String>,
    pub album: Option<String>,
    pub cover_url: Option<String>,
}

#[derive(Clone, Debug, PartialEq, Eq, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct PlaybackOutputDevice {
    pub id: String,
    pub name: String,
    pub backend: String,
    pub backend_label: String,
    pub is_default: bool,
}

#[derive(Clone, Debug, PartialEq, Eq, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct PlaybackOutputDevicesSnapshot {
    pub devices: Vec<PlaybackOutputDevice>,
    pub preferred_device_id: Option<String>,
    pub active_device_id: Option<String>,
    pub active_device_name: Option<String>,
    pub prefers_system_default: bool,
    pub preferred_device_available: bool,
}

#[derive(Clone, Debug, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct PlaybackOutputDeviceChangeResult {
    pub playback: PlaybackSnapshot,
    pub devices: PlaybackOutputDevicesSnapshot,
}

#[derive(Clone, Debug, PartialEq, Eq, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct PlaybackSignalFormat {
    pub sample_rate: u32,
    pub channels: u16,
    pub bit_depth: Option<u32>,
    pub sample_format: Option<String>,
}

#[derive(Clone, Debug, PartialEq, Eq, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct PlaybackSignalPath {
    pub source: PlaybackSignalFormat,
    pub output: PlaybackSignalFormat,
    pub resampled: bool,
    pub channel_converted: bool,
    pub sample_format_converted: bool,
    pub software_mixer: bool,
    pub software_volume: bool,
    pub bit_perfect: bool,
    pub integrity_status: &'static str,
}

#[derive(Clone, Debug)]
struct LoadedTrack {
    id: String,
    path: PathBuf,
    duration: f64,
    sample_rate_hint: Option<u32>,
    bit_depth: Option<u32>,
    delete_on_release: bool,
    media: SystemMediaMetadata,
}

struct ResolvedOutputStream {
    stream: OutputStream,
    active_device_id: Option<String>,
    active_device_name: Option<String>,
    warning: Option<String>,
}

struct PreparedPlaybackSource {
    source: Box<dyn Source + Send>,
    decode_error: Option<Arc<Mutex<Option<String>>>>,
    source_sample_rate: u32,
    source_channels: u16,
    decoded_duration: f64,
    source_bit_depth: Option<u32>,
    source_sample_format: String,
    supports_seek: bool,
    warning: Option<String>,
}

#[derive(Clone, Debug)]
pub(crate) struct AudioMeter {
    inner: Arc<AudioMeterState>,
}

#[derive(Debug)]
struct AudioMeterState {
    levels: [AtomicU8; AUDIO_METER_LEVEL_COUNT],
    last_updated_ms: AtomicU64,
    sample_rate: AtomicU32,
    playing: AtomicBool,
    ring: MeterSampleRing,
}

#[derive(Debug)]
struct MeterSampleRing {
    read_index: AtomicUsize,
    write_index: AtomicUsize,
    samples: Box<[AtomicU32]>,
}

impl MeterSampleRing {
    fn new(capacity: usize) -> Self {
        let samples = (0..capacity)
            .map(|_| AtomicU32::new(0))
            .collect::<Vec<_>>()
            .into_boxed_slice();

        Self {
            read_index: AtomicUsize::new(0),
            write_index: AtomicUsize::new(0),
            samples,
        }
    }

    fn capacity(&self) -> usize {
        self.samples.len()
    }

    fn try_push(&self, sample: f32) -> bool {
        let write_index = self.write_index.load(Ordering::Relaxed);
        let next_write_index = (write_index + 1) % self.capacity();
        let read_index = self.read_index.load(Ordering::Acquire);

        if next_write_index == read_index {
            return false;
        }

        self.samples[write_index].store(sample.to_bits(), Ordering::Relaxed);
        self.write_index.store(next_write_index, Ordering::Release);
        true
    }

    fn pop(&self) -> Option<f32> {
        let read_index = self.read_index.load(Ordering::Relaxed);
        let write_index = self.write_index.load(Ordering::Acquire);

        if read_index == write_index {
            return None;
        }

        let bits = self.samples[read_index].load(Ordering::Relaxed);
        self.read_index
            .store((read_index + 1) % self.capacity(), Ordering::Release);
        Some(f32::from_bits(bits))
    }

    fn clear(&self) {
        let write_index = self.write_index.load(Ordering::Acquire);
        self.read_index.store(write_index, Ordering::Release);
    }
}

impl AudioMeterState {
    fn new() -> Self {
        Self {
            levels: std::array::from_fn(|_| AtomicU8::new(0)),
            last_updated_ms: AtomicU64::new(0),
            sample_rate: AtomicU32::new(0),
            playing: AtomicBool::new(false),
            ring: MeterSampleRing::new(AUDIO_METER_RING_CAPACITY),
        }
    }
}

impl Default for AudioMeter {
    fn default() -> Self {
        let meter = Self {
            inner: Arc::new(AudioMeterState::new()),
        };
        spawn_audio_meter_worker(meter.inner.clone());
        meter
    }
}

impl AudioMeter {
    fn configure(&self, sample_rate: u32) {
        self.inner.sample_rate.store(sample_rate, Ordering::Release);
        self.inner.ring.clear();
    }

    fn push_sample(&self, sample: f32) {
        let _ = self.inner.ring.try_push(sample);
    }

    fn push_levels(&self, levels: [f32; AUDIO_METER_LEVEL_COUNT]) {
        for (index, target) in levels.into_iter().enumerate() {
            let current = self.inner.levels[index].load(Ordering::Relaxed) as f32 / 255.0;
            let coefficient = if target > current {
                AUDIO_METER_ATTACK
            } else {
                AUDIO_METER_RELEASE
            };
            let next = current + (target.clamp(0.0, 1.0) - current) * coefficient;
            self.inner.levels[index].store(level_to_u8(next), Ordering::Relaxed);
        }

        self.inner
            .last_updated_ms
            .store(audio_meter_now_ms(), Ordering::Release);
    }

    fn reset(&self) {
        for level in &self.inner.levels {
            level.store(0, Ordering::Relaxed);
        }

        self.inner.last_updated_ms.store(0, Ordering::Release);
        self.inner.ring.clear();
    }

    fn set_playback_state(&self, playing: bool, _volume: f32) {
        self.inner.playing.store(playing, Ordering::Release);
    }

    fn snapshot(&self, playing: bool) -> Vec<f32> {
        let last_updated_ms = self.inner.last_updated_ms.load(Ordering::Acquire);
        let is_stale = last_updated_ms == 0
            || audio_meter_now_ms().saturating_sub(last_updated_ms) > AUDIO_METER_STALE_AFTER_MS;

        if !playing || is_stale {
            return vec![0.0; AUDIO_METER_LEVEL_COUNT];
        }

        self.inner
            .levels
            .iter()
            .map(|level| (level.load(Ordering::Relaxed) as f32 / 255.0).clamp(0.0, 1.0))
            .collect()
    }
}

fn spawn_audio_meter_worker(inner: Arc<AudioMeterState>) {
    let _ = thread::Builder::new()
        .name(String::from("ofplayer-meter-worker"))
        .spawn(move || {
            let meter = AudioMeter {
                inner: inner.clone(),
            };
            let mut analyzer_sample_rate = 0_u32;
            let mut analyzer = SpectrumAnalyzer::new(48_000);

            loop {
                let sample_rate = inner.sample_rate.load(Ordering::Acquire);

                if sample_rate == 0 {
                    thread::sleep(Duration::from_millis(AUDIO_METER_WORKER_IDLE_SLEEP_MS));
                    continue;
                }

                if sample_rate != analyzer_sample_rate {
                    analyzer = SpectrumAnalyzer::new(sample_rate);
                    analyzer_sample_rate = sample_rate;
                    inner.ring.clear();
                }

                let mut processed_samples = 0usize;

                while let Some(sample) = inner.ring.pop() {
                    if let Some(levels) = analyzer.push_mono_sample(sample) {
                        meter.push_levels(levels);
                    }

                    processed_samples += 1;

                    if processed_samples >= AUDIO_METER_RING_CAPACITY {
                        break;
                    }
                }

                if processed_samples == 0 {
                    thread::sleep(Duration::from_millis(AUDIO_METER_WORKER_IDLE_SLEEP_MS));
                }
            }
        });
}

fn level_to_u8(level: f32) -> u8 {
    (level.clamp(0.0, 1.0) * 255.0).round().clamp(0.0, 255.0) as u8
}

fn audio_meter_now_ms() -> u64 {
    SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .map(|duration| duration.as_millis().min(u128::from(u64::MAX)) as u64)
        .unwrap_or_default()
}

struct SpectrumAnalyzer {
    sample_rate: u32,
    write_index: usize,
    filled_samples: usize,
    samples_since_analysis: usize,
    fast_energy: f32,
    slow_energy: f32,
    band_baselines: [f32; AUDIO_METER_LEVEL_COUNT],
    band_peaks: [f32; AUDIO_METER_LEVEL_COUNT],
    window_samples: Vec<f32>,
    fft_buffer: Vec<Complex<f32>>,
    fft: Arc<dyn Fft<f32>>,
}

impl SpectrumAnalyzer {
    fn new(sample_rate: u32) -> Self {
        let mut planner = FftPlanner::<f32>::new();
        let fft = planner.plan_fft_forward(AUDIO_METER_FFT_SIZE);

        Self {
            sample_rate,
            write_index: 0,
            filled_samples: 0,
            samples_since_analysis: 0,
            fast_energy: 0.0,
            slow_energy: 0.0,
            band_baselines: [0.0; AUDIO_METER_LEVEL_COUNT],
            band_peaks: [0.48; AUDIO_METER_LEVEL_COUNT],
            window_samples: vec![0.0; AUDIO_METER_FFT_SIZE],
            fft_buffer: vec![Complex::new(0.0, 0.0); AUDIO_METER_FFT_SIZE],
            fft,
        }
    }

    fn push_mono_sample(&mut self, sample: f32) -> Option<[f32; AUDIO_METER_LEVEL_COUNT]> {
        self.window_samples[self.write_index] = sample;
        self.write_index = (self.write_index + 1) % AUDIO_METER_FFT_SIZE;
        self.filled_samples = (self.filled_samples + 1).min(AUDIO_METER_FFT_SIZE);
        self.samples_since_analysis += 1;

        if self.filled_samples < AUDIO_METER_FFT_SIZE
            || self.samples_since_analysis < AUDIO_METER_HOP_SIZE
        {
            return None;
        }

        self.samples_since_analysis = 0;
        Some(self.analyze())
    }

    fn analyze(&mut self) -> [f32; AUDIO_METER_LEVEL_COUNT] {
        for index in 0..AUDIO_METER_FFT_SIZE {
            let source_index = (self.write_index + index) % AUDIO_METER_FFT_SIZE;
            let window_position = index as f32 / (AUDIO_METER_FFT_SIZE - 1) as f32;
            let hann = 0.5 - 0.5 * (std::f32::consts::TAU * window_position).cos();
            self.fft_buffer[index] = Complex::new(self.window_samples[source_index] * hann, 0.0);
        }

        self.fft.process(&mut self.fft_buffer);

        let mut levels = [0.0; AUDIO_METER_LEVEL_COUNT];
        for (index, (low_hz, high_hz)) in AUDIO_METER_BANDS_HZ.iter().copied().enumerate() {
            levels[index] = self.band_level(low_hz, high_hz, AUDIO_METER_BAND_WEIGHTS[index]);
        }

        self.shape_levels(&mut levels);

        levels
    }

    fn shape_levels(&mut self, levels: &mut [f32; AUDIO_METER_LEVEL_COUNT]) {
        let energy = weighted_meter_energy(levels);
        let next_fast_energy = smooth_meter_value(
            self.fast_energy,
            energy,
            AUDIO_METER_FAST_ENERGY_ATTACK,
            AUDIO_METER_FAST_ENERGY_RELEASE,
        );
        let next_slow_energy = smooth_meter_value(
            self.slow_energy,
            energy,
            AUDIO_METER_SLOW_ENERGY_ATTACK,
            AUDIO_METER_SLOW_ENERGY_RELEASE,
        );
        let energy_gate = smoothstep(0.14, 0.46, energy);
        let transient = ((next_fast_energy - self.slow_energy.max(next_slow_energy * 1.08)) * 2.8)
            .clamp(0.0, 1.0)
            * energy_gate;

        self.fast_energy = next_fast_energy;
        self.slow_energy = next_slow_energy;

        for (index, level) in levels.iter_mut().enumerate() {
            let raw_level = level.clamp(0.0, 1.0);
            let baseline = (self.band_baselines[index] * 0.72).clamp(0.0, 0.92);
            let peak = self.band_peaks[index].max(baseline + 0.16).min(1.0);
            let dynamic_range = (peak - baseline).max(0.28);
            let local_contrast = ((raw_level - baseline).max(0.0) / dynamic_range)
                .clamp(0.0, 1.0)
                .powf(0.56);
            let absolute_level = raw_level.powf(0.82);
            let shaped = absolute_level * (1.0 - AUDIO_METER_LOCAL_CONTRAST_MIX)
                + local_contrast * AUDIO_METER_LOCAL_CONTRAST_MIX;
            let boost =
                1.0 + transient * AUDIO_METER_RHYTHM_BOOST * AUDIO_METER_RHYTHM_WEIGHTS[index];

            *level = (shaped * boost).clamp(0.0, 1.0);

            self.band_baselines[index] = smooth_meter_value(
                self.band_baselines[index],
                raw_level,
                AUDIO_METER_BASELINE_ATTACK,
                AUDIO_METER_BASELINE_RELEASE,
            );
            self.band_peaks[index] = smooth_meter_value(
                self.band_peaks[index],
                raw_level,
                AUDIO_METER_PEAK_ATTACK,
                AUDIO_METER_PEAK_RELEASE,
            )
            .max(raw_level * 0.86);
        }
    }

    fn band_level(&self, low_hz: f32, high_hz: f32, weight: f32) -> f32 {
        let Some((start_bin, end_bin)) =
            frequency_bin_range(self.sample_rate, AUDIO_METER_FFT_SIZE, low_hz, high_hz)
        else {
            return 0.0;
        };

        let mut power_sum = 0.0;
        let mut bin_count = 0usize;

        for bin in start_bin..end_bin {
            let magnitude = self.fft_buffer[bin].norm() / AUDIO_METER_FFT_SIZE as f32;
            power_sum += magnitude * magnitude;
            bin_count += 1;
        }

        if bin_count == 0 {
            return 0.0;
        }

        normalize_band_magnitude((power_sum / bin_count as f32).sqrt(), weight)
    }
}

fn frequency_bin_range(
    sample_rate: u32,
    fft_size: usize,
    low_hz: f32,
    high_hz: f32,
) -> Option<(usize, usize)> {
    if sample_rate == 0 || fft_size < 2 || low_hz >= high_hz {
        return None;
    }

    let nyquist = sample_rate as f32 / 2.0;
    let low_hz = low_hz.clamp(0.0, nyquist);
    let high_hz = high_hz.clamp(0.0, nyquist);
    if low_hz >= high_hz {
        return None;
    }

    let hz_per_bin = sample_rate as f32 / fft_size as f32;
    let max_bin_exclusive = fft_size / 2;
    if max_bin_exclusive <= 1 {
        return None;
    }

    let start_bin = ((low_hz / hz_per_bin).ceil() as usize).clamp(1, max_bin_exclusive - 1);
    let end_bin =
        ((high_hz / hz_per_bin).floor() as usize + 1).clamp(start_bin + 1, max_bin_exclusive);

    Some((start_bin, end_bin))
}

fn normalize_band_magnitude(magnitude: f32, weight: f32) -> f32 {
    let gated = (magnitude * AUDIO_METER_GAIN * weight - AUDIO_METER_NOISE_FLOOR).max(0.0);

    gated.clamp(0.0, 1.0).powf(0.52)
}

fn weighted_meter_energy(levels: &[f32; AUDIO_METER_LEVEL_COUNT]) -> f32 {
    let mut weighted_sum = 0.0;
    let mut weight_sum = 0.0;

    for (level, weight) in levels.iter().zip(AUDIO_METER_RHYTHM_WEIGHTS.iter()) {
        weighted_sum += level.clamp(0.0, 1.0) * weight;
        weight_sum += weight;
    }

    if weight_sum <= 0.0 {
        0.0
    } else {
        (weighted_sum / weight_sum).clamp(0.0, 1.0)
    }
}

fn smooth_meter_value(current: f32, target: f32, attack: f32, release: f32) -> f32 {
    let coefficient = if target > current { attack } else { release };
    current + (target.clamp(0.0, 1.0) - current.clamp(0.0, 1.0)) * coefficient
}

fn smoothstep(edge0: f32, edge1: f32, value: f32) -> f32 {
    if edge0 >= edge1 {
        return 0.0;
    }

    let t = ((value - edge0) / (edge1 - edge0)).clamp(0.0, 1.0);
    t * t * (3.0 - 2.0 * t)
}

struct MeteredSource<S> {
    inner: S,
    meter: AudioMeter,
    channels: usize,
    channel_index: usize,
    frame_sum: f32,
}

impl<S> MeteredSource<S>
where
    S: Source,
{
    fn new(inner: S, meter: AudioMeter) -> Self {
        meter.configure(inner.sample_rate());

        Self {
            channels: usize::from(inner.channels()).max(1),
            inner,
            meter,
            channel_index: 0,
            frame_sum: 0.0,
        }
    }

    fn record_sample(&mut self, sample: f32) {
        self.frame_sum += sample;
        self.channel_index += 1;

        if self.channel_index < self.channels {
            return;
        }

        let mono_sample = self.frame_sum / self.channels as f32;
        self.channel_index = 0;
        self.frame_sum = 0.0;
        self.meter.push_sample(mono_sample);
    }

    fn reset_frame_state(&mut self) {
        self.channels = usize::from(self.inner.channels()).max(1);
        self.channel_index = 0;
        self.frame_sum = 0.0;
        self.meter.reset();
        self.meter.configure(self.inner.sample_rate());
    }
}

impl<S> Iterator for MeteredSource<S>
where
    S: Source,
{
    type Item = f32;

    fn next(&mut self) -> Option<Self::Item> {
        let sample = self.inner.next()?;
        self.record_sample(sample);
        Some(sample)
    }
}

impl<S> Source for MeteredSource<S>
where
    S: Source,
{
    fn current_span_len(&self) -> Option<usize> {
        self.inner.current_span_len()
    }

    fn channels(&self) -> u16 {
        self.inner.channels()
    }

    fn sample_rate(&self) -> u32 {
        self.inner.sample_rate()
    }

    fn total_duration(&self) -> Option<Duration> {
        self.inner.total_duration()
    }

    fn try_seek(&mut self, pos: Duration) -> Result<(), SeekError> {
        self.inner.try_seek(pos)?;
        self.reset_frame_state();
        Ok(())
    }
}

pub struct PlaybackManager {
    output_stream: Option<OutputStream>,
    sink: Option<Sink>,
    playback_boost: Option<PlaybackBoostGuard>,
    #[cfg(target_os = "windows")]
    xaudio: Option<crate::xaudio_output::XAudioOutput>,
    #[cfg(target_os = "windows")]
    xaudio_position_offset: f64,
    #[cfg(target_os = "windows")]
    exclusive: Option<crate::wasapi_output::ExclusiveOutput>,
    #[cfg(target_os = "windows")]
    exclusive_position_offset: f64,
    preferred_engine: &'static str,

    engine_error: Option<String>,
    active_track: Option<LoadedTrack>,
    source_decode_error: Option<Arc<Mutex<Option<String>>>>,
    status: PlaybackStatus,
    current_time: f64,
    playback_anchor_time: f64,
    playback_anchor_started_at: Option<Instant>,
    volume: f32,
    ended_counter: u64,
    ended_track_id: Option<String>,
    error: Option<String>,
    signal_path: Option<PlaybackSignalPath>,
    audio_meter: AudioMeter,
    preferred_output_device_id: Option<String>,
    active_output_device_id: Option<String>,
    active_output_device_name: Option<String>,
    system_media: SystemMediaSession,
    playback_revision: u64,
    /// 测试专用：注入的合成播放状态（不触碰真实输出设备/文件）。
    #[cfg(test)]
    test_playback: Option<TestPlaybackState>,
}

/// 测试专用合成播放状态（验收 M0 隔离测试入口）。
#[cfg(test)]
#[derive(Debug, Clone)]
pub(crate) struct TestPlaybackState {
    pub track_id: Option<String>,
    pub position_seconds: f64,
    pub duration_seconds: f64,
    pub status: PlaybackStatus,
    pub next_load_error: Option<String>,
}

impl Default for PlaybackManager {
    fn default() -> Self {
        Self::new()
    }
}

impl PlaybackManager {
    fn xaudio_active(&self) -> bool {
        #[cfg(target_os = "windows")]
        {
            self.xaudio.as_ref().is_some_and(|output| {
                output.failure.lock().unwrap().is_none()
                    && !output.completed.load(Ordering::Acquire)
            })
        }
        #[cfg(not(target_os = "windows"))]
        {
            false
        }
    }

    pub fn audio_engine_status(&self) -> AudioEngineStatus {
        AudioEngineStatus {
            preferred_engine: self.preferred_engine,
            active_engine: if self.exclusive_active() {
                Some("wasapi-exclusive")
            } else if self.xaudio_active() {
                Some("xaudio2")
            } else if self.output_stream.is_some() {
                Some(
                    if cfg!(target_os = "windows") && self.preferred_engine != "default" {
                        "wasapi-shared"
                    } else {
                        "default"
                    },
                )
            } else {
                None
            },
            engines: vec![
                AudioEngineOption {
                    id: "default",
                    name: "System audio",
                    available: true,
                },
                AudioEngineOption {
                    id: "wasapi-shared",
                    name: "WASAPI shared",
                    available: cfg!(target_os = "windows"),
                },
                AudioEngineOption {
                    id: "xaudio2",
                    name: "XAudio2",
                    available: cfg!(target_os = "windows"),
                },
                AudioEngineOption {
                    id: "wasapi-exclusive",
                    name: "WASAPI exclusive (local)",
                    available: cfg!(target_os = "windows"),
                },
            ],
            error: self.engine_error.clone().or_else(|| {
                #[cfg(target_os = "windows")]
                {
                    self.exclusive
                        .as_ref()
                        .and_then(|output| {
                            output
                                .failure
                                .lock()
                                .unwrap_or_else(|p| p.into_inner())
                                .clone()
                        })
                        .or_else(|| {
                            self.xaudio
                                .as_ref()
                                .and_then(|output| output.failure.lock().unwrap().clone())
                        })
                }
                #[cfg(not(target_os = "windows"))]
                {
                    None
                }
            }),
            #[cfg(target_os = "windows")]
            exclusive_diagnostics: self.exclusive.as_ref().map(|output| output.diagnostics()),
        }
    }

    pub fn set_audio_engine(&mut self, engine: &str) -> Result<AudioEngineStatus, String> {
        if !matches!(
            engine,
            "default" | "wasapi-shared" | "xaudio2" | "wasapi-exclusive"
        ) {
            return Err("Unsupported audio engine ID.".into());
        }
        if matches!(engine, "wasapi-exclusive" | "wasapi-shared") && !cfg!(target_os = "windows") {
            return Err("WASAPI exclusive requires Windows.".into());
        }
        if engine == "xaudio2" && !cfg!(target_os = "windows") {
            return Err("XAudio2 requires Windows.".into());
        }
        let engine = match engine {
            "wasapi-shared" => "wasapi-shared",
            "wasapi-exclusive" => "wasapi-exclusive",
            "xaudio2" => "xaudio2",
            _ => "default",
        };
        if engine == self.preferred_engine {
            return Ok(self.audio_engine_status());
        }
        if engine == "wasapi-exclusive" || self.preferred_engine == "wasapi-exclusive" {
            return self.switch_exclusive_engine(engine);
        }
        self.sync_runtime_state();
        let position = self.current_time;
        let playing = self.status == PlaybackStatus::Playing;
        if let Some(track) = self.active_track.clone() {
            if self.track_has_completed() {
                // A completed track has no PCM left to prepare. Keep its position,
                // status and ended marker while changing the next output choice.
                self.release_output();
                self.preferred_engine = engine;
                self.engine_error = None;
                self.bump_revision();
                return Ok(self.audio_engine_status());
            }
            if engine == "xaudio2" {
                #[cfg(target_os = "windows")]
                {
                    let mut prepared = prepare_playback_source(&track)?;
                    let duration = prepared.decoded_duration.max(track.duration);
                    if position > 0.0 {
                        prepared
                            .source
                            .try_seek(Duration::from_secs_f64(position))
                            .map_err(|e| format!("XAudio2 resume seek failed: {e}"))?;
                    }
                    let output = crate::xaudio_output::XAudioOutput::prepare(
                        Box::new(MeteredSource::new(
                            prepared.source,
                            self.audio_meter.clone(),
                        )),
                        prepared.source_sample_rate,
                        prepared.source_channels,
                        self.volume,
                    )?;
                    if playing {
                        if let Some(sink) = &self.sink {
                            sink.pause();
                        }
                        if let Err(error) = output.start() {
                            if let Some(sink) = &self.sink {
                                sink.play();
                            }
                            return Err(error);
                        }
                    }
                    self.release_output();
                    let output_sample_rate = output.output_sample_rate;
                    let output_channels = output.output_channels;
                    self.xaudio = Some(output);
                    self.xaudio_position_offset = position;
                    self.source_decode_error = prepared.decode_error;
                    self.preferred_engine = "xaudio2";
                    self.active_output_device_id = Some("xaudio2:default".into());
                    self.active_output_device_name = Some("System default (XAudio2)".into());
                    self.signal_path = Some(build_signal_path(
                        PlaybackSignalFormat {
                            sample_rate: track
                                .sample_rate_hint
                                .unwrap_or(prepared.source_sample_rate),
                            channels: prepared.source_channels,
                            bit_depth: track.bit_depth.or(prepared.source_bit_depth),
                            sample_format: Some(prepared.source_sample_format),
                        },
                        PlaybackSignalFormat {
                            sample_rate: output_sample_rate,
                            channels: output_channels,
                            bit_depth: Some(32),
                            sample_format: Some("f32".into()),
                        },
                        self.volume,
                    ));
                    if let Some(active) = &mut self.active_track {
                        active.duration = duration;
                    }
                    self.set_runtime_position(position, playing);
                }
            } else {
                // Build a paused Rodio sink before releasing XAudio2, so a device or
                // decode failure leaves the old output intact.
                let resolved = self.resolve_sink_output(engine)?;
                let prepared = prepare_playback_source(&track)?;
                let start = (position > 0.0).then(|| Duration::from_secs_f64(position));
                let buffered = BufferedAudioSource::new(prepared.source, start)?;
                let sink = Sink::connect_new(resolved.stream.mixer());
                sink.pause();
                sink.set_volume(self.volume);
                sink.append(MeteredSource::new(buffered, self.audio_meter.clone()));
                let output_format = playback_output_format(&resolved.stream);
                let signal = build_signal_path(
                    PlaybackSignalFormat {
                        sample_rate: track
                            .sample_rate_hint
                            .unwrap_or(prepared.source_sample_rate),
                        channels: prepared.source_channels,
                        bit_depth: track.bit_depth.or(prepared.source_bit_depth),
                        sample_format: Some(prepared.source_sample_format),
                    },
                    output_format,
                    self.volume,
                );
                self.release_output();
                self.output_stream = Some(resolved.stream);
                self.sink = Some(sink);
                self.source_decode_error = prepared.decode_error;
                self.active_output_device_id = resolved.active_device_id;
                self.active_output_device_name = resolved.active_device_name;
                self.signal_path = Some(signal);
                self.preferred_engine = engine;
                self.set_runtime_position(position, playing);
                if playing {
                    self.sink.as_ref().unwrap().play();
                }
            }
        } else {
            self.release_output();
            self.preferred_engine = engine;
        }
        self.engine_error = None;
        self.bump_revision();
        Ok(self.audio_engine_status())
    }

    pub fn new() -> Self {
        Self {
            output_stream: None,
            sink: None,
            #[cfg(target_os = "windows")]
            xaudio: None,
            #[cfg(target_os = "windows")]
            xaudio_position_offset: 0.0,
            #[cfg(target_os = "windows")]
            exclusive: None,
            #[cfg(target_os = "windows")]
            exclusive_position_offset: 0.0,
            preferred_engine: "default",

            engine_error: None,
            active_track: None,
            source_decode_error: None,
            status: PlaybackStatus::Idle,
            playback_boost: None,
            current_time: 0.0,
            playback_anchor_time: 0.0,
            playback_anchor_started_at: None,
            volume: 0.8,
            ended_counter: 0,
            ended_track_id: None,
            error: None,
            signal_path: None,
            audio_meter: AudioMeter::default(),
            preferred_output_device_id: None,
            active_output_device_id: None,
            active_output_device_name: None,
            system_media: SystemMediaSession,
            playback_revision: 0,
            #[cfg(test)]
            test_playback: None,
        }
    }

    /// 测试专用：注入合成播放状态（不触碰真实输出设备/文件）。
    #[cfg(test)]
    pub(crate) fn inject_test_playback(
        &mut self,
        track_id: Option<String>,
        position_seconds: f64,
        duration_seconds: f64,
        status: PlaybackStatus,
    ) {
        self.test_playback = Some(TestPlaybackState {
            track_id,
            position_seconds,
            duration_seconds,
            status,
            next_load_error: None,
        });
        self.bump_revision();
    }

    fn bump_revision(&mut self) {
        self.playback_revision = self.playback_revision.wrapping_add(1);
    }
    pub fn snapshot(&mut self) -> PlaybackSnapshot {
        #[cfg(test)]
        if let Some(test) = &self.test_playback {
            return PlaybackSnapshot {
                status: test.status,
                playback_revision: self.playback_revision,
                active_track_id: test.track_id.clone(),
                current_time: test.position_seconds,
                duration: test.duration_seconds,
                volume: self.volume as f64,
                ended_counter: self.ended_counter,
                ended_track_id: self.ended_track_id.clone(),
                error: self.error.clone(),
                backend: "test",
                signal_path: None,
                audio_levels: Vec::new(),
            };
        }

        self.sync_runtime_state();
        self.sync_system_media_session();

        PlaybackSnapshot {
            status: self.status,
            playback_revision: self.playback_revision,
            active_track_id: self.active_track.as_ref().map(|track| track.id.clone()),
            current_time: self.current_time,
            duration: self
                .active_track
                .as_ref()
                .map(|track| track.duration)
                .unwrap_or(0.0),
            volume: self.volume as f64,
            ended_counter: self.ended_counter,
            ended_track_id: self.ended_track_id.clone(),
            error: self.error.clone(),
            backend: "rust",
            signal_path: self.signal_path.clone(),
            audio_levels: self.audio_levels(),
        }
    }

    pub fn load_track(&mut self, request: LoadTrackRequest) -> Result<PlaybackSnapshot, String> {
        #[cfg(test)]
        if let Some(error) = self
            .test_playback
            .as_mut()
            .and_then(|test| test.next_load_error.take())
        {
            return Err(error);
        }
        // Synthetic playback tests do not need an audio device.
        #[cfg(test)]
        if let Some(test) = &mut self.test_playback {
            test.track_id = Some(request.track_id.clone());
            test.position_seconds = request.start_time.unwrap_or(0.0).max(0.0);
            if let Some(duration) = request.duration_hint.filter(|value| *value > 0.0) {
                test.duration_seconds = duration;
            }
            test.status = if request.autoplay {
                PlaybackStatus::Playing
            } else {
                PlaybackStatus::Paused
            };
            self.bump_revision();
            return Ok(self.snapshot());
        }

        let media = build_system_media_metadata(&request);
        let path = PathBuf::from(request.path.clone());

        if !path.is_file() {
            return Err("Selected track path is not available on disk.".into());
        }

        let candidate = LoadedTrack {
            id: request.track_id.clone(),
            path,
            duration: clamp_time(request.duration_hint.unwrap_or(0.0)),
            sample_rate_hint: request.sample_rate.filter(|value| *value > 0),
            bit_depth: request.bit_depth.filter(|value| *value > 0),
            delete_on_release: request.delete_on_release.unwrap_or(false),
            media,
        };
        // Reject a malformed source or unsupported XAudio2 format before
        // retiring the currently playable track.
        let preflight = prepare_playback_source(&candidate)?;
        #[cfg(target_os = "windows")]
        if self.preferred_engine == "xaudio2" {
            crate::xaudio_output::validate_source_format(
                preflight.source_sample_rate,
                preflight.source_channels,
            )?;
        }
        drop(preflight);

        let previous_track = self.active_track.take();
        self.release_sink();
        cleanup_released_track(previous_track);

        self.volume = clamp_volume(request.volume.unwrap_or(self.volume as f64));
        self.install_loaded_track(candidate, request.start_time.unwrap_or(0.0));

        self.build_requested_output(self.current_time, request.autoplay)?;
        Ok(self.snapshot())
    }

    /// Install an already validated source after retiring the previous output.
    fn install_loaded_track(&mut self, candidate: LoadedTrack, start_seconds: f64) {
        self.replace_loaded_track(candidate);
        self.ended_track_id = None;
        self.error = None;
        self.signal_path = None;
        self.reset_audio_meter();
        self.current_time = clamp_time(start_seconds);
    }

    fn replace_loaded_track(&mut self, candidate: LoadedTrack) -> Option<LoadedTrack> {
        // Source identity changes independently of position/status. In particular,
        // paused A@0 -> paused B@0 (or reloading A) must invalidate old UI progress.
        self.bump_revision();
        self.active_track.replace(candidate)
    }

    pub fn play(&mut self) -> Result<PlaybackSnapshot, String> {
        #[cfg(test)]
        if let Some(test) = &mut self.test_playback {
            if test.track_id.is_none() {
                return Err(String::from(
                    "No track has been loaded into the Rust playback backend.",
                ));
            }
            if test.status != PlaybackStatus::Playing {
                test.status = PlaybackStatus::Playing;
                self.bump_revision();
            }
            return Ok(self.snapshot());
        }

        if self.active_track.is_none() {
            return self.fail("No track has been loaded into the Rust playback backend.");
        }

        self.sync_runtime_state();
        let should_restart = if self.exclusive_active() {
            self.track_has_completed()
        } else if self.preferred_engine == "xaudio2" {
            !self.xaudio_active() || self.track_has_completed()
        } else {
            self.sink.is_none() || self.track_has_completed()
        };

        if should_restart {
            let restart_at = if self.track_has_completed() {
                0.0
            } else {
                self.current_time
            };
            self.build_requested_output(restart_at, true)?;
        } else if self.exclusive_active() {
            #[cfg(target_os = "windows")]
            self.exclusive.as_ref().unwrap().start()?;
            self.set_runtime_position(self.current_time, true);
            self.error = None;
            self.ended_track_id = None;
        } else if self.preferred_engine == "xaudio2" {
            #[cfg(target_os = "windows")]
            self.xaudio.as_ref().unwrap().start()?;
            self.set_runtime_position(self.current_time, true);
            self.error = None;
            self.ended_track_id = None;
        } else if let Some(sink) = &self.sink {
            sink.play();
            self.set_runtime_position(self.current_time, true);
            self.error = None;
            self.ended_track_id = None;
        }

        Ok(self.snapshot())
    }

    pub fn pause(&mut self) -> PlaybackSnapshot {
        // Existing internal callers keep their snapshot contract, but an
        // unconfirmed output stop must not manufacture a Paused transition.
        if let Err(error) = self.pause_confirmed() {
            self.error = Some(error);
        }
        self.snapshot()
    }

    pub fn pause_confirmed(&mut self) -> Result<PlaybackSnapshot, String> {
        #[cfg(test)]
        if let Some(test) = &mut self.test_playback {
            if test.status == PlaybackStatus::Playing {
                test.status = PlaybackStatus::Paused;
                self.bump_revision();
            }
            return Ok(self.snapshot());
        }

        // Confirm while we still own the voice; runtime reconciliation may
        // otherwise retire an output on a decoder error before acknowledging Stop.
        #[cfg(target_os = "windows")]
        let mut confirmed_cursor = None;
        #[cfg(target_os = "windows")]
        if let Some(output) = &self.exclusive {
            if !output.completed.load(Ordering::Acquire) {
                output.pause()?;
                confirmed_cursor = Some(self.exclusive_position_offset + output.cursor_seconds());
            }
        }
        #[cfg(target_os = "windows")]
        if let Some(output) = &self.xaudio {
            let deadline = Instant::now() + Duration::from_secs(2);
            if let Err(error) = output.pause() {
                self.error = Some(error.clone());
                // A revoked room may already have destroyed its voice. This
                // proves silence only; preserve the decode/authority error.
                if !output.wait_voice_silence_until(deadline) {
                    return Err(error);
                }
            }
            if self.xaudio_active() {
                if let Ok(cursor) = output.paused_cursor_seconds() {
                    confirmed_cursor = Some(self.xaudio_position_offset + cursor);
                }
            }
        }

        self.sync_runtime_state();
        if let Some(sink) = &self.sink {
            sink.pause();
        }
        #[cfg(target_os = "windows")]
        if let Some(cursor) = confirmed_cursor {
            self.current_time = cursor;
        }
        self.set_runtime_position(self.current_time, false);
        Ok(self.snapshot())
    }

    pub fn suspend_output(&mut self) -> Result<PlaybackSnapshot, String> {
        self.pause_confirmed()?;
        self.release_output();
        self.bump_revision();
        Ok(self.snapshot())
    }

    pub fn seek(&mut self, request: SeekRequest) -> Result<PlaybackSnapshot, String> {
        #[cfg(test)]
        if let Some(test) = &mut self.test_playback {
            if test.track_id.is_none() {
                return Err(String::from("Cannot seek because no track is loaded."));
            }
            let max = if test.duration_seconds > 0.0 {
                test.duration_seconds
            } else {
                request.seconds.max(0.0)
            };
            test.position_seconds = request.seconds.clamp(0.0, max);
            self.bump_revision();
            return Ok(self.snapshot());
        }

        let Some(active_track) = self.active_track.clone() else {
            return self.fail("Cannot seek because no track is loaded.");
        };

        let max_seek_time = if active_track.duration > 0.0 {
            active_track.duration
        } else {
            clamp_time(request.seconds)
        };
        let safe_seconds = clamp_time(request.seconds).min(max_seek_time);
        let should_autoplay = self.status == PlaybackStatus::Playing;

        if active_track.duration > 0.0 && safe_seconds >= active_track.duration {
            // Scrubbing to the exact end is valid even though the decoder has no
            // sample there. This is a user seek, not a natural completion event.
            self.release_sink();
            self.set_runtime_position(active_track.duration, false);
            return Ok(self.snapshot());
        }

        if self.preferred_engine == "wasapi-exclusive" {
            self.build_requested_output(safe_seconds, should_autoplay)?;
            return Ok(self.snapshot());
        }
        if self.preferred_engine == "xaudio2" {
            self.build_xaudio(safe_seconds, should_autoplay)?;
            return Ok(self.snapshot());
        }

        // Sink::try_seek runs under Rodio's mixer callback. Prime the target
        // source before replacing the currently attached sink.
        self.rebuild_sink(safe_seconds, should_autoplay)?;

        Ok(self.snapshot())
    }

    pub fn set_volume(&mut self, request: VolumeRequest) -> PlaybackSnapshot {
        self.volume = clamp_volume(request.volume);
        self.audio_meter
            .set_playback_state(self.status == PlaybackStatus::Playing, self.volume);

        if let Some(sink) = &self.sink {
            sink.set_volume(self.volume);
        }
        #[cfg(target_os = "windows")]
        if let Some(output) = &self.xaudio {
            let _ = output.set_volume(self.volume);
        }
        #[cfg(target_os = "windows")]
        if let Some(output) = &self.exclusive {
            output.set_volume(self.volume);
        }
        if let Some(signal) = &mut self.signal_path {
            signal.software_volume = self.volume != 1.0;
        }

        self.snapshot()
    }

    pub fn reset(&mut self) -> PlaybackSnapshot {
        let previous_track = self.active_track.take();
        self.release_output();
        cleanup_released_track(previous_track);

        self.status = PlaybackStatus::Idle;
        self.current_time = 0.0;
        self.playback_anchor_time = 0.0;
        self.playback_anchor_started_at = None;
        self.ended_track_id = None;
        self.error = None;
        self.signal_path = None;
        self.reset_audio_meter();
        self.bump_revision();
        self.snapshot()
    }

    pub fn recover_output(&mut self) -> Result<PlaybackSnapshot, String> {
        self.sync_runtime_state();

        if self.active_track.is_none() {
            self.release_output();
            self.error = None;
            return Ok(self.snapshot());
        }

        let resume_position = self.current_time;
        let should_autoplay = self.status == PlaybackStatus::Playing;
        self.release_output();
        self.build_requested_output(resume_position, should_autoplay)?;
        Ok(self.snapshot())
    }

    pub fn output_devices(&self) -> Result<PlaybackOutputDevicesSnapshot, String> {
        if self.preferred_engine == "wasapi-exclusive" {
            return Ok(PlaybackOutputDevicesSnapshot {
                devices: vec![PlaybackOutputDevice {
                    id: "wasapi-exclusive:default".into(),
                    name: "System default (WASAPI exclusive)".into(),
                    backend: "wasapi-exclusive".into(),
                    backend_label: "WASAPI exclusive".into(),
                    is_default: true,
                }],
                preferred_device_id: None,
                active_device_id: self.active_output_device_id.clone(),
                active_device_name: self.active_output_device_name.clone(),
                prefers_system_default: true,
                preferred_device_available: true,
            });
        }
        if self.preferred_engine == "xaudio2" {
            let active = self.xaudio_active();
            return Ok(PlaybackOutputDevicesSnapshot {
                devices: vec![PlaybackOutputDevice {
                    id: "xaudio2:default".into(),
                    name: "System default (XAudio2)".into(),
                    backend: "xaudio2".into(),
                    backend_label: "XAudio2".into(),
                    is_default: true,
                }],
                preferred_device_id: None,
                active_device_id: active.then(|| "xaudio2:default".into()),
                active_device_name: active.then(|| "System default (XAudio2)".into()),
                prefers_system_default: true,
                preferred_device_available: true,
            });
        }
        build_output_devices_snapshot(
            self.preferred_output_device_id.clone(),
            self.active_output_device_id.clone(),
            self.active_output_device_name.clone(),
        )
    }

    pub fn set_output_device_preference(
        &mut self,
        request: OutputDevicePreferenceRequest,
    ) -> Result<PlaybackOutputDeviceChangeResult, String> {
        if self.preferred_engine == "wasapi-exclusive" {
            if normalize_output_device_id(request.device_id)
                .is_some_and(|id| id != "wasapi-exclusive:default")
            {
                return Err(
                    "WASAPI exclusive currently uses the system default output device.".into(),
                );
            }
            return Ok(PlaybackOutputDeviceChangeResult {
                playback: self.snapshot(),
                devices: self.output_devices()?,
            });
        }
        if self.preferred_engine == "xaudio2" {
            if normalize_output_device_id(request.device_id)
                .is_some_and(|id| id != "xaudio2:default")
            {
                return Err(
                    "XAudio2 currently supports only the system default output device.".into(),
                );
            }
            return Ok(PlaybackOutputDeviceChangeResult {
                playback: self.snapshot(),
                devices: self.output_devices()?,
            });
        }
        self.sync_runtime_state();
        self.preferred_output_device_id = normalize_output_device_id(request.device_id);

        let resume_position = self.current_time;
        let should_autoplay = self.status == PlaybackStatus::Playing;
        let has_loaded_track = self.active_track.is_some();

        self.release_output();

        if has_loaded_track {
            self.rebuild_sink(resume_position, should_autoplay)?;
        } else {
            self.error = None;
        }

        let playback = self.snapshot();
        let devices = self.output_devices()?;

        Ok(PlaybackOutputDeviceChangeResult { playback, devices })
    }

    fn fail<T>(&mut self, message: impl Into<String>) -> Result<T, String> {
        let error = message.into();
        self.error = Some(error.clone());
        Err(error)
    }

    fn source_decode_failure(&self) -> Option<String> {
        self.source_decode_error.as_ref().and_then(|handle| {
            handle
                .lock()
                .unwrap_or_else(|poisoned| poisoned.into_inner())
                .clone()
        })
    }

    fn stop_on_decode_failure(&mut self, error: String) {
        let was_playing = self.status == PlaybackStatus::Playing;
        self.release_sink();
        self.error = Some(format!("Audio decode failed: {error}"));
        self.set_runtime_position(self.current_time, false);
        if !was_playing {
            self.bump_revision();
        }
    }

    fn finish_natural_end(&mut self, track_id: &str, duration: f64) {
        // A missing duration is common for some containers. The drained
        // output, not the metadata clock, is authoritative for completion.
        let final_position = if duration > 0.0 {
            duration
        } else {
            self.current_time
        };
        self.set_runtime_position(final_position, false);
        self.sink = None;
        #[cfg(target_os = "windows")]
        {
            self.xaudio = None;
        }
        #[cfg(target_os = "windows")]
        if self.exclusive.take().is_some() {
            self.active_output_device_id = None;
            self.active_output_device_name = None;
        }
        self.source_decode_error = None;
        if self.ended_track_id.as_deref() != Some(track_id) {
            self.ended_counter += 1;
            self.ended_track_id = Some(track_id.to_string());
            self.bump_revision();
        }
    }

    fn sync_runtime_state(&mut self) {
        // A decoder that stops at a damaged frame must not be reported as a
        // natural end, even if the output worker has already reached EOF.
        if let Some(error) = self.source_decode_failure() {
            self.stop_on_decode_failure(error);
            return;
        }
        #[cfg(target_os = "windows")]
        if let Some(error) = self.exclusive.as_ref().and_then(|output| {
            output
                .failure
                .lock()
                .unwrap_or_else(|p| p.into_inner())
                .clone()
        }) {
            if let Some(output) = &self.exclusive {
                self.current_time = self.exclusive_position_offset + output.cursor_seconds();
            }
            self.exclusive = None;
            self.active_output_device_id = None;
            self.active_output_device_name = None;
            self.signal_path = None;
            self.engine_error = Some(error.clone());
            self.error = Some(error);
            self.set_runtime_position(self.current_time, false);
        }
        #[cfg(target_os = "windows")]
        if let Some(error) = self
            .xaudio
            .as_ref()
            .and_then(|output| output.failure.lock().unwrap().clone())
        {
            self.engine_error = Some(error.clone());
            self.error = Some(error);
            self.set_runtime_position(self.current_time, false);
            self.xaudio = None;
        }
        let Some(active_track) = &self.active_track else {
            self.status = PlaybackStatus::Idle;
            self.current_time = 0.0;
            self.playback_anchor_time = 0.0;
            self.playback_anchor_started_at = None;
            return;
        };

        if self.status == PlaybackStatus::Playing {
            let elapsed_seconds = self
                .playback_anchor_started_at
                .map(|started_at| started_at.elapsed().as_secs_f64())
                .unwrap_or(0.0);
            let runtime_position = clamp_time(self.playback_anchor_time + elapsed_seconds);
            #[cfg(target_os = "windows")]
            let runtime_position = self
                .xaudio
                .as_ref()
                .map(|output| clamp_time(self.xaudio_position_offset + output.cursor_seconds()))
                .unwrap_or(runtime_position);
            #[cfg(target_os = "windows")]
            let runtime_position = self
                .exclusive
                .as_ref()
                .map(|output| clamp_time(self.exclusive_position_offset + output.cursor_seconds()))
                .unwrap_or(runtime_position);
            self.current_time = if active_track.duration > 0.0 {
                runtime_position.min(active_track.duration)
            } else {
                runtime_position
            };

            let xaudio_finished = self.preferred_engine == "xaudio2" && {
                #[cfg(target_os = "windows")]
                {
                    self.xaudio
                        .as_ref()
                        .is_some_and(|output| output.completed.load(Ordering::Acquire))
                }
                #[cfg(not(target_os = "windows"))]
                {
                    false
                }
            };
            let default_finished =
                self.preferred_engine != "xaudio2" && self.sink.as_ref().is_some_and(Sink::empty);
            let exclusive_finished = {
                #[cfg(target_os = "windows")]
                {
                    self.exclusive
                        .as_ref()
                        .is_some_and(|output| output.completed.load(Ordering::Acquire))
                }
                #[cfg(not(target_os = "windows"))]
                {
                    false
                }
            };
            if xaudio_finished || default_finished || exclusive_finished {
                // The worker may set the decoder error between our first
                // check and its completed flag. Recheck before emitting end.
                if let Some(error) = self.source_decode_failure() {
                    self.stop_on_decode_failure(error);
                    return;
                }
                let track_id = active_track.id.clone();
                let duration = active_track.duration;
                self.finish_natural_end(&track_id, duration);
            }
        } else {
            self.current_time = if active_track.duration > 0.0 {
                self.playback_anchor_time.min(active_track.duration)
            } else {
                self.playback_anchor_time
            };

            if self.status != PlaybackStatus::Paused {
                self.status = PlaybackStatus::Paused;
                self.bump_revision();
            }
        }
    }

    fn exclusive_active(&self) -> bool {
        #[cfg(target_os = "windows")]
        {
            self.exclusive.as_ref().is_some_and(|output| {
                output
                    .failure
                    .lock()
                    .unwrap_or_else(|p| p.into_inner())
                    .is_none()
                    && !output.completed.load(Ordering::Acquire)
            })
        }
        #[cfg(not(target_os = "windows"))]
        {
            false
        }
    }

    fn switch_exclusive_engine(&mut self, engine: &str) -> Result<AudioEngineStatus, String> {
        self.sync_runtime_state();
        let position = self.current_time;
        let playing = self.status == PlaybackStatus::Playing;
        let finished = self.track_has_completed();
        // Decode validation precedes exclusive device retirement.
        if !finished {
            if let Some(track) = &self.active_track {
                drop(prepare_playback_source(track)?);
            }
        }
        let previous = self.preferred_engine;
        self.release_output();
        self.preferred_engine = match engine {
            "wasapi-exclusive" => "wasapi-exclusive",
            "wasapi-shared" => "wasapi-shared",
            "xaudio2" => "xaudio2",
            _ => "default",
        };
        self.engine_error = None;
        if self.active_track.is_some() && !finished {
            if let Err(error) = self.build_requested_output(position, playing) {
                self.release_output();
                self.preferred_engine = previous;
                if let Err(restore_error) = self.build_requested_output(position, playing) {
                    self.release_output();
                    self.set_runtime_position(position, false);
                    self.error = Some(format!("{error}; output restore failed: {restore_error}"));
                }
                self.bump_revision();
                return Err(error);
            }
        }
        self.bump_revision();
        Ok(self.audio_engine_status())
    }

    fn build_requested_output(&mut self, position: f64, autoplay: bool) -> Result<(), String> {
        if self.preferred_engine == "xaudio2" {
            return self.build_xaudio(position, autoplay);
        }
        if self.preferred_engine == "wasapi-exclusive" {
            match self.build_exclusive(position, autoplay) {
                Ok(()) => return Ok(()),
                Err(error) => {
                    self.release_output();
                    // Keep the explicit preference but label the actual active
                    // renderer as shared. ensure_output_stream limits this
                    // fallback to the system default: never route to another
                    // speaker just because the default endpoint is occupied.
                    let fallback = self.rebuild_sink(position, autoplay);
                    self.engine_error = Some(format!("wasapi-exclusive-fallback: {error}"));
                    if let Err(fallback_error) = fallback {
                        self.release_output();
                        self.set_runtime_position(position, false);
                        self.error = Some(fallback_error.clone());
                        return Err(format!("{error}; shared output failed: {fallback_error}"));
                    }
                    return Ok(());
                }
            }
        }
        self.rebuild_sink(position, autoplay)
    }

    fn build_exclusive(&mut self, start_seconds: f64, autoplay: bool) -> Result<(), String> {
        #[cfg(not(target_os = "windows"))]
        {
            let _ = (start_seconds, autoplay);
            Err("WASAPI exclusive requires Windows.".into())
        }
        #[cfg(target_os = "windows")]
        {
            let track = self
                .active_track
                .clone()
                .ok_or("Cannot play without an active track.")?;
            let mut prepared = prepare_playback_source(&track)?;
            let position = if prepared.decoded_duration > 0.0 {
                clamp_time(start_seconds).min(prepared.decoded_duration)
            } else {
                clamp_time(start_seconds)
            };
            if position > 0.0 {
                if !prepared.supports_seek {
                    return Err("wasapi-exclusive-seek-unsupported".into());
                }
                prepared
                    .source
                    .try_seek(Duration::from_secs_f64(position))
                    .map_err(|e| format!("WASAPI exclusive seek failed: {e}"))?;
            }
            self.release_output();
            let output = crate::wasapi_output::ExclusiveOutput::prepare(
                Box::new(MeteredSource::new(
                    prepared.source,
                    self.audio_meter.clone(),
                )),
                prepared.source_sample_rate,
                prepared.source_channels,
                self.volume,
            )?;
            if autoplay {
                output.start()?;
            }
            let mut signal = build_signal_path(
                PlaybackSignalFormat {
                    sample_rate: track
                        .sample_rate_hint
                        .unwrap_or(prepared.source_sample_rate),
                    channels: prepared.source_channels,
                    bit_depth: track.bit_depth.or(prepared.source_bit_depth),
                    sample_format: Some(prepared.source_sample_format),
                },
                PlaybackSignalFormat {
                    sample_rate: output.sample_rate,
                    channels: output.channels,
                    bit_depth: Some(output.bit_depth),
                    sample_format: Some(output.sample_format.into()),
                },
                self.volume,
            );
            signal.software_mixer = false;
            // f32 decoding and PCM packing remain in the path. A matching rate
            // or bypassed mixer alone never establishes bit-perfect output.
            signal.bit_perfect = false;
            signal.integrity_status =
                if signal.resampled || signal.channel_converted || signal.sample_format_converted {
                    "converted"
                } else {
                    "not-bit-perfect"
                };
            self.exclusive = Some(output);
            self.exclusive_position_offset = position;
            self.source_decode_error = prepared.decode_error;
            self.active_output_device_id = Some("wasapi-exclusive:default".into());
            self.active_output_device_name = Some("System default (WASAPI exclusive)".into());
            self.signal_path = Some(signal);
            if let Some(active) = &mut self.active_track {
                active.duration = prepared.decoded_duration.max(track.duration);
            }
            self.set_runtime_position(position, autoplay);
            self.error = prepared.warning;
            self.engine_error = None;
            self.ended_track_id = None;
            Ok(())
        }
    }

    fn build_xaudio(&mut self, start_seconds: f64, autoplay: bool) -> Result<(), String> {
        #[cfg(not(target_os = "windows"))]
        {
            let _ = (start_seconds, autoplay);
            return Err("XAudio2 requires Windows.".into());
        }
        #[cfg(target_os = "windows")]
        {
            let track = self
                .active_track
                .clone()
                .ok_or("Cannot play without an active track.")?;
            let mut prepared = prepare_playback_source(&track)?;
            let position = if prepared.decoded_duration > 0.0 {
                start_seconds.min(prepared.decoded_duration)
            } else {
                start_seconds
            };
            if position > 0.0 {
                if !prepared.supports_seek {
                    return Err("This audio source cannot seek in XAudio2.".into());
                }
                prepared
                    .source
                    .try_seek(Duration::from_secs_f64(position))
                    .map_err(|e| format!("XAudio2 seek failed: {e}"))?;
            }
            let output = crate::xaudio_output::XAudioOutput::prepare(
                Box::new(MeteredSource::new(
                    prepared.source,
                    self.audio_meter.clone(),
                )),
                prepared.source_sample_rate,
                prepared.source_channels,
                self.volume,
            )?;
            if autoplay {
                if let Some(old) = &self.xaudio {
                    old.pause()?;
                }
                if let Err(error) = output.start() {
                    if let Some(old) = &self.xaudio {
                        let _ = old.start();
                    }
                    return Err(error);
                }
            }
            self.release_output();
            let output_sample_rate = output.output_sample_rate;
            let output_channels = output.output_channels;
            self.xaudio = Some(output);
            self.xaudio_position_offset = position;
            self.source_decode_error = prepared.decode_error;
            self.active_output_device_id = Some("xaudio2:default".into());
            self.active_output_device_name = Some("System default (XAudio2)".into());
            self.signal_path = Some(build_signal_path(
                PlaybackSignalFormat {
                    sample_rate: track
                        .sample_rate_hint
                        .unwrap_or(prepared.source_sample_rate),
                    channels: prepared.source_channels,
                    bit_depth: track.bit_depth.or(prepared.source_bit_depth),
                    sample_format: Some(prepared.source_sample_format),
                },
                PlaybackSignalFormat {
                    sample_rate: output_sample_rate,
                    channels: output_channels,
                    bit_depth: Some(32),
                    sample_format: Some("f32".into()),
                },
                self.volume,
            ));
            if let Some(active) = &mut self.active_track {
                active.duration = prepared.decoded_duration.max(track.duration);
            }
            self.set_runtime_position(position, autoplay);
            self.error = prepared.warning;
            self.engine_error = None;
            self.ended_track_id = None;
            Ok(())
        }
    }

    fn resolve_sink_output(&self, engine: &str) -> Result<ResolvedOutputStream, String> {
        let preferred = self.preferred_output_device_id.as_deref();
        if engine == "wasapi-exclusive" {
            return open_strict_default_output_stream();
        }
        if engine == "wasapi-shared" {
            let wasapi = preferred.filter(|id| {
                parse_output_device_preference(id).backend.as_deref() == Some("wasapi")
            });
            return if wasapi.is_some() {
                resolve_output_stream(wasapi)
            } else {
                open_strict_default_output_stream()
            };
        }
        resolve_output_stream(preferred)
    }

    fn ensure_output_stream(&mut self) -> Result<Option<String>, String> {
        if self.output_stream.is_some() {
            return Ok(None);
        }

        let resolved_stream = self.resolve_sink_output(self.preferred_engine)?;

        self.active_output_device_id = resolved_stream.active_device_id;
        self.active_output_device_name = resolved_stream.active_device_name;
        self.output_stream = Some(resolved_stream.stream);
        Ok(resolved_stream.warning)
    }

    fn rebuild_sink(&mut self, start_seconds: f64, autoplay: bool) -> Result<(), String> {
        let profile_started_at = Instant::now();
        let mut step_started_at = Instant::now();
        let output_warning = self.ensure_output_stream()?;
        debug_playback_log_step("ensure_output_stream", step_started_at, profile_started_at);

        let Some(active_track) = self.active_track.clone() else {
            return self.fail("Cannot build a playback sink without an active track.");
        };

        let file_size = active_track
            .path
            .metadata()
            .map(|metadata| metadata.len())
            .unwrap_or_default();
        step_started_at = Instant::now();
        let PreparedPlaybackSource {
            source,
            decode_error,
            source_sample_rate,
            source_channels,
            decoded_duration,
            source_bit_depth,
            source_sample_format,
            supports_seek,
            warning: source_warning,
        } = prepare_playback_source(&active_track)?;
        let mut playback_warning = append_optional_warning(output_warning, source_warning);
        debug_playback_log_step("prepare_source", step_started_at, profile_started_at);

        let output_stream = self
            .output_stream
            .as_ref()
            .ok_or_else(|| String::from("Rust playback output stream is unavailable."))?;
        step_started_at = Instant::now();
        let output_format = playback_output_format(output_stream);
        let signal_path = build_signal_path(
            PlaybackSignalFormat {
                sample_rate: active_track.sample_rate_hint.unwrap_or(source_sample_rate),
                channels: source_channels,
                bit_depth: active_track.bit_depth.or(source_bit_depth),
                sample_format: Some(source_sample_format),
            },
            output_format,
            self.volume,
        );
        let safe_start_seconds = if decoded_duration > 0.0 {
            clamp_time(start_seconds).min(decoded_duration)
        } else {
            clamp_time(start_seconds)
        };
        let mut actual_start_seconds = safe_start_seconds;
        if safe_start_seconds > 0.0 && !supports_seek {
            actual_start_seconds = 0.0;
            playback_warning = append_warning(
                playback_warning,
                "This audio source cannot seek. Playback started from the beginning.",
            );
        }
        let start =
            (actual_start_seconds > 0.0).then(|| Duration::from_secs_f64(actual_start_seconds));
        let buffered = BufferedAudioSource::new(source, start)?;
        let sink = Sink::connect_new(output_stream.mixer());
        sink.pause();
        sink.set_volume(self.volume);
        sink.append(MeteredSource::new(buffered, self.audio_meter.clone()));
        debug_playback_log_step("build_sink", step_started_at, profile_started_at);

        step_started_at = Instant::now();
        self.set_runtime_position(actual_start_seconds, autoplay);
        self.ended_track_id = None;
        self.error = playback_warning;
        self.signal_path = Some(signal_path);
        self.reset_audio_meter();
        debug_playback_log_step("apply_state", step_started_at, profile_started_at);

        if let Some(track) = &mut self.active_track {
            track.duration = decoded_duration.max(track.duration);
        }

        let sink = self.sink.insert(sink);
        if autoplay {
            sink.play();
        }
        self.source_decode_error = decode_error;
        self.engine_error = None;
        debug_playback_log(
            "rebuild_sink_complete",
            format!(
                "totalMs={} fileBytes={} autoplay={} startSeconds={:.3} duration={:.3} sampleRate={} channels={}",
                elapsed_ms_u64(profile_started_at),
                file_size,
                autoplay,
                actual_start_seconds,
                decoded_duration,
                source_sample_rate,
                source_channels
            ),
        );

        Ok(())
    }

    fn set_runtime_position(&mut self, seconds: f64, playing: bool) {
        let safe_seconds = clamp_time(seconds);
        let next_status = if playing {
            PlaybackStatus::Playing
        } else if self.active_track.is_some() {
            PlaybackStatus::Paused
        } else {
            PlaybackStatus::Idle
        };
        // 播放状态或位置发生变化 → 推进 revision（接力 fencing / 长轮询即时校正）。
        if next_status != self.status || (self.current_time - safe_seconds).abs() > 1e-6 {
            self.bump_revision();
        }
        self.current_time = safe_seconds;
        self.playback_anchor_time = safe_seconds;
        self.playback_anchor_started_at = if playing { Some(Instant::now()) } else { None };
        self.status = next_status;
        if playing {
            self.playback_boost
                .get_or_insert_with(PlaybackBoostGuard::enter);
        } else {
            self.playback_boost = None;
        }
        self.audio_meter
            .set_playback_state(self.status == PlaybackStatus::Playing, self.volume);
    }

    fn track_has_completed(&self) -> bool {
        self.active_track.as_ref().is_some_and(|track| {
            self.ended_track_id.as_deref() == Some(track.id.as_str())
                || (track.duration > 0.0
                    && self.current_time >= track.duration
                    && if self.preferred_engine == "xaudio2" {
                        !self.xaudio_active()
                    } else if self.exclusive_active() {
                        false
                    } else {
                        self.sink.is_none()
                    })
        })
    }

    fn release_sink(&mut self) {
        self.sink = None;
        #[cfg(target_os = "windows")]
        {
            self.xaudio = None;
        }
        #[cfg(target_os = "windows")]
        if self.exclusive.take().is_some() {
            self.active_output_device_id = None;
            self.active_output_device_name = None;
        }
        self.source_decode_error = None;
        self.signal_path = None;
        self.playback_anchor_started_at = None;
        self.stop_audio_meter();
        self.playback_boost = None;
    }

    fn release_output(&mut self) {
        self.sink = None;
        #[cfg(target_os = "windows")]
        {
            self.xaudio = None;
        }
        #[cfg(target_os = "windows")]
        {
            self.exclusive = None;
        }
        self.source_decode_error = None;
        self.output_stream = None;
        self.active_output_device_id = None;
        self.active_output_device_name = None;
        self.signal_path = None;
        self.playback_anchor_started_at = None;
        self.stop_audio_meter();
        self.playback_boost = None;
    }

    fn reset_audio_meter(&self) {
        self.audio_meter.reset();
        self.audio_meter
            .set_playback_state(self.status == PlaybackStatus::Playing, self.volume);
    }

    fn stop_audio_meter(&self) {
        self.audio_meter.reset();
        self.audio_meter.set_playback_state(false, self.volume);
    }

    fn audio_levels(&self) -> Vec<f32> {
        self.audio_meter
            .snapshot(self.status == PlaybackStatus::Playing)
    }

    fn sync_system_media_session(&mut self) {
        let status = match self.status {
            PlaybackStatus::Playing => SystemPlaybackStatus::Playing,
            PlaybackStatus::Paused if self.active_track.is_some() => SystemPlaybackStatus::Paused,
            _ => SystemPlaybackStatus::Stopped,
        };

        let metadata = self.active_track.as_ref().map(|track| {
            let mut media = track.media.clone();
            media.duration = track.duration.max(media.duration);
            media
        });

        self.system_media
            .sync(status, self.current_time, metadata.as_ref());
    }
}

fn clamp_time(value: f64) -> f64 {
    if value.is_finite() && value >= 0.0 {
        value
    } else {
        0.0
    }
}

impl Drop for PlaybackManager {
    fn drop(&mut self) {
        let previous_track = self.active_track.take();
        self.release_output();
        cleanup_released_track(previous_track);
    }
}

fn prepare_playback_source(active_track: &LoadedTrack) -> Result<PreparedPlaybackSource, String> {
    if audio_formats::is_dsd_audio_path(&active_track.path) {
        let dsd_source = DsdPcmSource::open(&active_track.path)?;
        let dsd_label = dsd_source.dsd_sample_rate / 44_100;
        let decoded_duration = dsd_source
            .duration
            .map(|duration| duration.as_secs_f64())
            .unwrap_or(active_track.duration);

        return Ok(PreparedPlaybackSource {
            source: Box::new(dsd_source.source),
            decode_error: Some(dsd_source.decode_error),
            source_sample_rate: dsd_source.pcm_sample_rate,
            source_channels: dsd_source.channels,
            decoded_duration,
            source_bit_depth: Some(1),
            source_sample_format: format!("dsd{dsd_label}-to-pcm-f32"),
            supports_seek: true,
            warning: None,
        });
    }

    let file = File::open(&active_track.path).map_err(|error| {
        format!(
            "Failed to open '{}' for playback: {error}",
            active_track.path.display()
        )
    })?;
    let decoder = Decoder::try_from(file).map_err(|error| {
        format!(
            "Failed to decode '{}' for playback: {error}",
            active_track.path.display()
        )
    })?;
    let source_sample_rate = decoder.sample_rate();
    let source_channels = decoder.channels();
    let decoded_duration = decoder
        .total_duration()
        .map(|duration| duration.as_secs_f64())
        .unwrap_or(active_track.duration);

    Ok(PreparedPlaybackSource {
        source: Box::new(decoder),
        decode_error: None,
        source_sample_rate,
        source_channels,
        decoded_duration,
        source_bit_depth: active_track.bit_depth,
        source_sample_format: String::from("decoded-f32"),
        supports_seek: true,
        warning: None,
    })
}

fn cleanup_released_track(track: Option<LoadedTrack>) {
    let Some(track) = track else {
        return;
    };

    if track.delete_on_release {
        let _ = std::fs::remove_file(track.path);
    }
}

fn append_optional_warning(left: Option<String>, right: Option<String>) -> Option<String> {
    match (left, right) {
        (Some(left), Some(right)) => append_warning(Some(left), &right),
        (Some(left), None) => Some(left),
        (None, Some(right)) => Some(right),
        (None, None) => None,
    }
}

fn append_warning(existing: Option<String>, message: &str) -> Option<String> {
    let message = message.trim();

    if message.is_empty() {
        return existing;
    }

    Some(match existing {
        Some(existing) if !existing.trim().is_empty() => format!("{} {}", existing.trim(), message),
        _ => String::from(message),
    })
}

fn elapsed_ms_u64(started_at: Instant) -> u64 {
    let millis = started_at.elapsed().as_millis();
    millis.min(u128::from(u64::MAX)) as u64
}

fn debug_playback_log(event: &str, detail: impl AsRef<str>) {
    #[cfg(debug_assertions)]
    {
        eprintln!("[OFPlayer playback] {event} {}", detail.as_ref());
    }

    #[cfg(not(debug_assertions))]
    {
        let _ = event;
        let _ = detail;
    }
}

fn debug_playback_log_step(event: &str, step_started_at: Instant, profile_started_at: Instant) {
    debug_playback_log(
        event,
        format!(
            "stepMs={} totalMs={}",
            elapsed_ms_u64(step_started_at),
            elapsed_ms_u64(profile_started_at)
        ),
    );
}

fn clamp_volume(value: f64) -> f32 {
    value.clamp(0.0, 1.0) as f32
}

fn normalize_output_device_id(value: Option<String>) -> Option<String> {
    value.and_then(|value| {
        let trimmed = value.trim();

        if trimmed.is_empty() {
            None
        } else {
            Some(String::from(trimmed))
        }
    })
}

const OUTPUT_DEVICE_ID_SEPARATOR: &str = "::";

struct OutputHost {
    key: String,
    label: String,
    is_default: bool,
    host: cpal::Host,
}

struct ParsedOutputDevicePreference {
    backend: Option<String>,
    device_name: String,
}

fn output_device_name(device: &cpal::Device) -> Option<String> {
    device
        .name()
        .ok()
        .map(|value| value.trim().to_string())
        .filter(|value| !value.is_empty())
}

fn playback_output_format(output_stream: &OutputStream) -> PlaybackSignalFormat {
    let config = output_stream.config();
    let sample_format = config.sample_format();

    PlaybackSignalFormat {
        sample_rate: config.sample_rate(),
        channels: config.channel_count(),
        bit_depth: sample_format_bit_depth(sample_format),
        sample_format: Some(format_sample_format(sample_format)),
    }
}

fn build_signal_path(
    source: PlaybackSignalFormat,
    output: PlaybackSignalFormat,
    volume: f32,
) -> PlaybackSignalPath {
    let resampled = source.sample_rate != output.sample_rate;
    let channel_converted = source.channels != output.channels;
    let sample_format_converted = source
        .bit_depth
        .zip(output.bit_depth)
        .is_some_and(|(source_bit_depth, output_bit_depth)| source_bit_depth != output_bit_depth);
    let software_mixer = true;
    let software_volume = volume != 1.0;

    PlaybackSignalPath {
        source,
        output,
        resampled,
        channel_converted,
        sample_format_converted,
        software_mixer,
        software_volume,
        bit_perfect: false,
        integrity_status: if resampled || channel_converted || sample_format_converted {
            "converted"
        } else if software_mixer || software_volume {
            "not-bit-perfect"
        } else {
            "bit-perfect"
        },
    }
}

fn format_sample_format(sample_format: cpal::SampleFormat) -> String {
    match sample_format {
        cpal::SampleFormat::I8 => String::from("i8"),
        cpal::SampleFormat::I16 => String::from("i16"),
        cpal::SampleFormat::I24 => String::from("i24"),
        cpal::SampleFormat::I32 => String::from("i32"),
        cpal::SampleFormat::I64 => String::from("i64"),
        cpal::SampleFormat::U8 => String::from("u8"),
        cpal::SampleFormat::U16 => String::from("u16"),
        cpal::SampleFormat::U32 => String::from("u32"),
        cpal::SampleFormat::U64 => String::from("u64"),
        cpal::SampleFormat::F32 => String::from("f32"),
        cpal::SampleFormat::F64 => String::from("f64"),
        _ => String::from("unknown"),
    }
}

fn sample_format_bit_depth(sample_format: cpal::SampleFormat) -> Option<u32> {
    match sample_format {
        cpal::SampleFormat::I8 | cpal::SampleFormat::U8 => Some(8),
        cpal::SampleFormat::I16 | cpal::SampleFormat::U16 => Some(16),
        cpal::SampleFormat::I24 => Some(24),
        cpal::SampleFormat::I32 | cpal::SampleFormat::U32 | cpal::SampleFormat::F32 => Some(32),
        cpal::SampleFormat::I64 | cpal::SampleFormat::U64 | cpal::SampleFormat::F64 => Some(64),
        _ => None,
    }
}

fn list_output_devices() -> Result<Vec<PlaybackOutputDevice>, String> {
    let hosts = available_output_hosts();
    let mut entries = Vec::new();
    let mut errors = Vec::new();

    for output_host in hosts {
        let default_device_name = if output_host.is_default {
            output_host
                .host
                .default_output_device()
                .and_then(|device| output_device_name(&device))
        } else {
            None
        };
        let devices = match output_host.host.output_devices() {
            Ok(devices) => devices,
            Err(error) => {
                errors.push(format!(
                    "Failed to enumerate {} output devices: {error}",
                    output_host.label
                ));
                continue;
            }
        };

        for device in devices {
            let Some(device_name) = output_device_name(&device) else {
                continue;
            };
            let device_id = encode_output_device_id(&output_host.key, &device_name);

            entries.push(PlaybackOutputDevice {
                id: device_id,
                name: device_name.clone(),
                backend: output_host.key.clone(),
                backend_label: output_host.label.clone(),
                is_default: output_host.is_default
                    && default_device_name.as_deref() == Some(device_name.as_str()),
            });
        }
    }

    if entries.is_empty() && !errors.is_empty() {
        return Err(errors.join(" "));
    }

    entries.sort_by(|left, right| {
        right
            .is_default
            .cmp(&left.is_default)
            .then_with(|| {
                output_backend_sort_key(&left.backend).cmp(&output_backend_sort_key(&right.backend))
            })
            .then_with(|| left.name.to_lowercase().cmp(&right.name.to_lowercase()))
    });

    Ok(entries)
}

fn build_output_devices_snapshot(
    preferred_output_device_id: Option<String>,
    active_output_device_id: Option<String>,
    active_output_device_name: Option<String>,
) -> Result<PlaybackOutputDevicesSnapshot, String> {
    let devices = list_output_devices()?;
    let preferred_device = preferred_output_device_id
        .as_ref()
        .and_then(|preferred_device_id| find_device_for_preference(&devices, preferred_device_id));
    let preferred_device_available =
        preferred_output_device_id.is_none() || preferred_device.is_some();
    let normalized_preferred_device_id = preferred_device
        .map(|device| device.id.clone())
        .or_else(|| preferred_output_device_id.clone());
    let resolved_active_device_id = active_output_device_id
        .as_ref()
        .and_then(|active_device_id| {
            find_device_for_preference(&devices, active_device_id).map(|device| device.id.clone())
        })
        .or_else(|| {
            normalized_preferred_device_id
                .as_ref()
                .and_then(|preferred_device_id| {
                    find_device_for_preference(&devices, preferred_device_id)
                        .map(|device| device.id.clone())
                })
        })
        .or_else(|| {
            devices
                .iter()
                .find(|device| device.is_default)
                .map(|device| device.id.clone())
        });
    let active_device_name = resolved_active_device_id
        .as_ref()
        .and_then(|active_device_id| {
            devices
                .iter()
                .find(|device| device.id == *active_device_id)
                .map(|device| device.name.clone())
        });
    let active_device_name = active_device_name.or(active_output_device_name);

    Ok(PlaybackOutputDevicesSnapshot {
        devices,
        preferred_device_id: normalized_preferred_device_id,
        active_device_id: resolved_active_device_id,
        active_device_name,
        prefers_system_default: preferred_output_device_id.is_none(),
        preferred_device_available,
    })
}

fn open_stream_for_device(device: cpal::Device) -> Result<OutputStream, String> {
    OutputStreamBuilder::from_device(device)
        .map_err(|error| format!("Failed to prepare the selected audio output device: {error}"))?
        .open_stream_or_fallback()
        .map_err(|error| format!("Failed to open the selected audio output device: {error}"))
}

/// Exclusive fallback may change the audio mode, but must not enumerate and
/// switch to another physical output when the system default is unavailable.
fn open_strict_default_output_stream() -> Result<ResolvedOutputStream, String> {
    let output_host = output_host_from_host(cpal::default_host(), true);
    let device = output_host
        .host
        .default_output_device()
        .ok_or("No system default audio output device is currently available.")?;
    let device_name = output_device_name(&device);
    // Rodio's fallback negotiates other formats on this same device only.
    let stream = open_stream_for_device(device)?;
    Ok(ResolvedOutputStream {
        stream,
        active_device_id: device_name
            .as_ref()
            .map(|name| encode_output_device_id(&output_host.key, name)),
        active_device_name: device_name,
        warning: None,
    })
}

fn open_first_available_output_stream(
    output_host: &OutputHost,
    excluded_device_name: Option<&str>,
) -> Result<ResolvedOutputStream, String> {
    let devices = output_host
        .host
        .output_devices()
        .map_err(|error| format!("Failed to enumerate audio output devices: {error}"))?;
    let mut last_error: Option<String> = None;

    for device in devices {
        let device_name = output_device_name(&device);

        if excluded_device_name.is_some() && device_name.as_deref() == excluded_device_name {
            continue;
        }

        match open_stream_for_device(device) {
            Ok(stream) => {
                return Ok(ResolvedOutputStream {
                    stream,
                    active_device_id: device_name
                        .as_ref()
                        .map(|name| encode_output_device_id(&output_host.key, name)),
                    active_device_name: device_name,
                    warning: None,
                });
            }
            Err(error) => {
                last_error = Some(error);
            }
        }
    }

    Err(last_error
        .unwrap_or_else(|| String::from("No audio output device is currently available.")))
}

fn open_default_output_stream() -> Result<ResolvedOutputStream, String> {
    let output_host = output_host_from_host(cpal::default_host(), true);
    let default_device = output_host.host.default_output_device();

    if let Some(device) = default_device {
        let default_device_name = output_device_name(&device);

        match open_stream_for_device(device) {
            Ok(stream) => {
                return Ok(ResolvedOutputStream {
                    stream,
                    active_device_id: default_device_name
                        .as_ref()
                        .map(|name| encode_output_device_id(&output_host.key, name)),
                    active_device_name: default_device_name,
                    warning: None,
                });
            }
            Err(default_error) => {
                let mut fallback_stream = open_first_available_output_stream(
                    &output_host,
                    default_device_name.as_deref(),
                )?;
                let fallback_name = fallback_stream
                    .active_device_name
                    .as_deref()
                    .unwrap_or("another output");
                fallback_stream.warning = Some(format!(
                    "Failed to open the system default output device: {default_error}. Switched playback to {fallback_name} instead.",
                ));
                return Ok(fallback_stream);
            }
        }
    }

    open_first_available_output_stream(&output_host, None)
}

fn resolve_output_stream(
    preferred_output_device_id: Option<&str>,
) -> Result<ResolvedOutputStream, String> {
    if let Some(preferred_output_device_id) = preferred_output_device_id
        .map(str::trim)
        .filter(|device_id| !device_id.is_empty())
    {
        match find_output_device_by_preference(preferred_output_device_id)? {
            Some((device, output_host, device_name)) => match open_stream_for_device(device) {
                Ok(stream) => {
                    return Ok(ResolvedOutputStream {
                        stream,
                        active_device_id: Some(encode_output_device_id(
                            &output_host.key,
                            &device_name,
                        )),
                        active_device_name: Some(device_name),
                        warning: None,
                    });
                }
                Err(preferred_error) => {
                    let mut fallback_stream = open_default_output_stream()?;
                    let fallback_name = fallback_stream
                        .active_device_name
                        .as_deref()
                        .unwrap_or("the system default output");
                    fallback_stream.warning = Some(format!(
                        "Failed to open preferred output device \"{preferred_output_device_id}\": {preferred_error}. Using {fallback_name} instead.",
                    ));
                    return Ok(fallback_stream);
                }
            },
            None => {
                let mut fallback_stream = open_default_output_stream()?;
                let fallback_name = fallback_stream
                    .active_device_name
                    .as_deref()
                    .unwrap_or("the system default output");
                fallback_stream.warning = Some(format!(
                    "Preferred output device \"{preferred_output_device_id}\" is unavailable. Using {fallback_name} instead.",
                ));
                return Ok(fallback_stream);
            }
        }
    }

    open_default_output_stream()
}

fn available_output_hosts() -> Vec<OutputHost> {
    let default_host = cpal::default_host();
    let default_host_id = default_host.id();
    let mut hosts = cpal::available_hosts()
        .into_iter()
        .filter_map(|host_id| {
            cpal::host_from_id(host_id).ok().map(|host| {
                let is_default = host_id == default_host_id;
                output_host_from_host(host, is_default)
            })
        })
        .collect::<Vec<_>>();

    if hosts.is_empty() {
        hosts.push(output_host_from_host(default_host, true));
    }

    hosts.sort_by(|left, right| {
        right.is_default.cmp(&left.is_default).then_with(|| {
            output_backend_sort_key(&left.key).cmp(&output_backend_sort_key(&right.key))
        })
    });
    hosts
}

fn output_host_from_host(host: cpal::Host, is_default: bool) -> OutputHost {
    let host_id = host.id();
    let label = host_id.name().to_string();
    let key = output_backend_key(&label);

    OutputHost {
        key,
        label,
        is_default,
        host,
    }
}

fn output_backend_key(label: &str) -> String {
    label.trim().to_ascii_lowercase()
}

fn output_backend_sort_key(key: &str) -> u8 {
    match key {
        "wasapi" => 0,
        "asio" => 1,
        _ => 2,
    }
}

fn encode_output_device_id(backend: &str, device_name: &str) -> String {
    format!("{backend}{OUTPUT_DEVICE_ID_SEPARATOR}{device_name}")
}

fn parse_output_device_preference(value: &str) -> ParsedOutputDevicePreference {
    let trimmed = value.trim();

    if let Some((backend, device_name)) = trimmed.split_once(OUTPUT_DEVICE_ID_SEPARATOR) {
        let backend = backend.trim();
        let device_name = device_name.trim();

        if !backend.is_empty() && !device_name.is_empty() {
            return ParsedOutputDevicePreference {
                backend: Some(output_backend_key(backend)),
                device_name: device_name.to_string(),
            };
        }
    }

    ParsedOutputDevicePreference {
        backend: None,
        device_name: trimmed.to_string(),
    }
}

fn find_device_for_preference<'a>(
    devices: &'a [PlaybackOutputDevice],
    preferred_device_id: &str,
) -> Option<&'a PlaybackOutputDevice> {
    let preference = parse_output_device_preference(preferred_device_id);

    devices.iter().find(|device| {
        if device.id == preferred_device_id {
            return true;
        }

        if let Some(backend) = &preference.backend {
            device.backend == *backend && device.name == preference.device_name
        } else {
            device.backend != "asio" && device.name == preference.device_name
        }
    })
}

fn find_output_device_by_preference(
    preferred_device_id: &str,
) -> Result<Option<(cpal::Device, OutputHost, String)>, String> {
    let preference = parse_output_device_preference(preferred_device_id);

    for output_host in available_output_hosts() {
        if let Some(backend) = &preference.backend {
            if output_host.key != *backend {
                continue;
            }
        } else if !output_host.is_default {
            continue;
        }

        let devices = output_host.host.output_devices().map_err(|error| {
            format!(
                "Failed to enumerate {} output devices: {error}",
                output_host.label
            )
        })?;

        for device in devices {
            let Some(device_name) = output_device_name(&device) else {
                continue;
            };

            if device_name == preference.device_name {
                return Ok(Some((device, output_host, device_name)));
            }
        }
    }

    Ok(None)
}

fn build_system_media_metadata(request: &LoadTrackRequest) -> SystemMediaMetadata {
    let media = request.media.clone().unwrap_or_default();
    let fallback_title = request
        .path
        .rsplit(['\\', '/'])
        .next()
        .unwrap_or("Untitled")
        .trim()
        .to_string();

    SystemMediaMetadata {
        track_id: request.track_id.clone(),
        title: media
            .title
            .map(|value| value.trim().to_string())
            .filter(|value| !value.is_empty())
            .unwrap_or(fallback_title),
        artist: media
            .artist
            .map(|value| value.trim().to_string())
            .unwrap_or_default(),
        album: media
            .album
            .map(|value| value.trim().to_string())
            .unwrap_or_default(),
        cover_url: media
            .cover_url
            .map(|value| value.trim().to_string())
            .unwrap_or_default(),
        duration: clamp_time(request.duration_hint.unwrap_or(0.0)),
    }
}

#[cfg(test)]
#[path = "playback_community_tests.rs"]
mod community_tests;
