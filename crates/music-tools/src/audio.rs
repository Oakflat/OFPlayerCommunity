//! Read-only, full-file audio analysis. Buffers and returned plots do not grow with duration.
use ebur128::{Channel, EbuR128, Mode};
use rustfft::{num_complex::Complex, Fft, FftPlanner};
use serde_json::{json, Value};
use std::{
    fs::File,
    io::{self, Read, Seek, SeekFrom},
    sync::{
        atomic::{AtomicBool, Ordering},
        Arc,
    },
};
use symphonia::core::{
    audio::{Channels, SampleBuffer, SignalSpec},
    codecs::{CodecParameters, DecoderOptions, CODEC_TYPE_NULL},
    errors::Error as DecodeError,
    formats::FormatOptions,
    io::{MediaSource, MediaSourceStream, MediaSourceStreamOptions},
    meta::{Limit, MetadataOptions},
    probe::Hint,
};

const FFT_SIZE: usize = 8192;
const MAX_CHANNELS: usize = 8;
const MAX_PACKET_FRAMES: usize = 262_144;
const MAX_PACKET_BYTES: usize = 16 * 1024 * 1024;
const WORK_FRAMES: usize = 4096;
const MIN_RATE: u32 = 8000;
const MAX_RATE: u32 = 384_000;

pub fn execute(
    request: &crate::ToolRequest,
    context: &crate::ToolContext,
) -> Result<Value, String> {
    context.check_cancelled()?;
    if request.operation != "run" || request.paths.len() != 1 {
        return Err("Choose one audio file and run the analysis.".into());
    }
    let point_count = match request.options.get("maxPoints") {
        None => 512,
        Some(value) => value
            .as_u64()
            .filter(|n| (32..=1024).contains(n))
            .ok_or("maxPoints must be an integer from 32 to 1024.")?
            as usize,
    };
    let path = crate::local_path(&request.paths[0])?;
    let file = File::open(&path).map_err(|e| format!("Cannot open audio: {e}"))?;
    let metadata = file.metadata().map_err(|e| e.to_string())?;
    if !metadata.is_file() {
        return Err("Input must be a regular audio file.".into());
    }
    let source = CancellableSource {
        file,
        length: metadata.len(),
        cancelled: context.cancelled.clone(),
    };
    let stream = MediaSourceStream::new(Box::new(source), MediaSourceStreamOptions::default());
    let mut hint = Hint::new();
    if let Some(extension) = path.extension().and_then(|e| e.to_str()) {
        hint.with_extension(extension);
    }
    context.progress(None, "Opening audio");
    context.check_cancelled()?;
    let probed = symphonia::default::get_probe()
        .format(
            &hint,
            stream,
            &FormatOptions {
                enable_gapless: true,
                seek_index_fill_rate: u16::MAX,
                ..Default::default()
            },
            &MetadataOptions {
                limit_metadata_bytes: Limit::Maximum(256 * 1024),
                limit_visual_bytes: Limit::Maximum(256 * 1024),
            },
        )
        .map_err(|e| format!("Cannot read this audio format: {e}"))?;
    let mut format = probed.format;
    let track = format
        .default_track()
        .filter(|t| t.codec_params.codec != CODEC_TYPE_NULL)
        .or_else(|| {
            format
                .tracks()
                .iter()
                .find(|t| t.codec_params.codec != CODEC_TYPE_NULL)
        })
        .ok_or("The file has no audio track.")?;
    let track_id = track.id;
    let parameters = track.codec_params.clone();
    validate_parameters(&parameters)?;
    let codec = symphonia::default::get_codecs()
        .get_codec(parameters.codec)
        .map(|c| c.short_name)
        .unwrap_or("unknown")
        .to_string();
    let mut decoder = symphonia::default::get_codecs()
        .make(&parameters, &DecoderOptions { verify: true })
        .map_err(|e| format!("Audio decoder is unavailable: {e}"))?;
    let loudness = request.tool == "loudness-scanner";
    let mut accumulator: Option<Analysis> = None;
    let mut converted: Option<SampleBuffer<f32>> = None;
    let mut last_progress: Option<f64> = None;
    let mut last_report = std::time::Instant::now();
    let mut warnings = Vec::new();
    if format
        .tracks()
        .iter()
        .filter(|t| t.codec_params.codec != CODEC_TYPE_NULL)
        .count()
        > 1
    {
        warnings.push(
            "The container has multiple tracks; the default audio track was analyzed.".to_string(),
        );
    }
    loop {
        context.check_cancelled()?;
        let packet = match format.next_packet() {
            Ok(packet) => packet,
            Err(DecodeError::IoError(e)) if e.kind() == io::ErrorKind::UnexpectedEof => break,
            Err(e) => {
                context.check_cancelled()?;
                return Err(format!("Audio reading failed: {e}"));
            }
        };
        context.check_cancelled()?;
        format.metadata().skip_to_latest();
        if packet.track_id() != track_id {
            continue;
        }
        if packet.buf().len() > MAX_PACKET_BYTES {
            return Err("Audio packet exceeds the analysis memory limit.".into());
        }
        let packet_end = packet
            .ts()
            .saturating_sub(parameters.start_ts)
            .saturating_add(packet.dur());
        let decoded = decoder
            .decode(&packet)
            .map_err(|e| format!("Audio decoding failed; no partial result was accepted: {e}"))?;
        let spec = *decoded.spec();
        validate_spec(spec)?;
        if decoded.capacity() > MAX_PACKET_FRAMES || decoded.frames() > MAX_PACKET_FRAMES {
            return Err("Decoded audio packet exceeds the analysis memory limit.".into());
        }
        let analysis = match &mut accumulator {
            Some(analysis) => {
                if analysis.spec != spec {
                    return Err(
                        "Changing sample rates or channel layouts within a file are not supported."
                            .into(),
                    );
                }
                analysis
            }
            slot @ None => slot.insert(Analysis::new(spec, loudness)?),
        };
        let needed = decoded.capacity().saturating_mul(spec.channels.count());
        let buffer = if converted.as_ref().is_none_or(|b| b.capacity() < needed) {
            converted.insert(SampleBuffer::<f32>::new(decoded.capacity() as u64, spec))
        } else {
            converted.as_mut().unwrap()
        };
        buffer.copy_interleaved_ref(decoded);
        for block in buffer.samples().chunks(WORK_FRAMES * spec.channels.count()) {
            context.check_cancelled()?;
            analysis.add(block, context)?;
        }
        let fraction = parameters
            .n_frames
            .filter(|n| *n > 0)
            .filter(|n| packet_end <= *n)
            .map(|n| (packet_end as f64 / n as f64).min(0.999));
        // Fractions come only from actual packet timestamps and the declared duration.
        if last_progress.is_none()
            || last_report.elapsed().as_millis() >= 100
            || fraction.is_some_and(|p| last_progress.is_some_and(|l| p - l >= 0.01))
        {
            context.progress(fraction, "Decoding and analyzing audio");
            last_progress = fraction;
            last_report = std::time::Instant::now();
        }
    }
    context.check_cancelled()?;
    if decoder.finalize().verify_ok == Some(false) {
        return Err("Audio integrity verification failed.".into());
    }
    let mut analysis = accumulator.ok_or("The file contains no decodable audio frames.")?;
    if analysis.frames == 0 {
        return Err("The file contains no decodable audio frames.".into());
    }
    if codec.starts_with("pcm") || matches!(codec.as_str(), "flac" | "alac") {
        if let (Some(frames), Some(timebase)) = (parameters.n_frames, parameters.time_base) {
            let duration = timebase.calc_time(frames);
            let expected = (duration.seconds as f64 + duration.frac) * analysis.spec.rate as f64;
            if expected - analysis.frames as f64 > 1.5 {
                return Err(
                    "The audio ended before its declared frame count; the file may be truncated."
                        .into(),
                );
            }
        }
    }
    analysis.finish_spectrum(context)?;
    let data = if loudness {
        analysis.loudness_result(&codec, context)?
    } else {
        let mut data = analysis.spectrum_result(point_count, &codec);
        if request.tool == "lossless-detector" {
            analysis.add_provenance_clues(&mut data, &codec);
        }
        data
    };
    if loudness && analysis.frames < shortterm_frames(analysis.spec.rate) {
        warnings.push("Loudness range requires at least three seconds of audio; it is undefined for this file.".into());
    }
    if analysis.spec.rate < 32_000 {
        warnings.push("The low sample rate limits observable bandwidth; it does not establish a lossy source.".into());
    }
    if analysis.is_silent() {
        warnings.push(
            "The decoded samples are silent; level and provenance measurements may be undefined."
                .into(),
        );
    }
    context.check_cancelled()?;
    let summary = match request.tool.as_str() {
        "spectrum-viewer" => "Full-file spectrum analysis completed",
        "lossless-detector" => "Source clues analyzed; provenance cannot be certified",
        "loudness-scanner" => "Full-file EBU R128 loudness scan completed",
        _ => return Err("Unknown audio analysis tool.".into()),
    };
    context.progress(Some(1.0), "Analysis complete");
    context.check_cancelled()?;
    Ok(json!({ "summary": summary, "data": data, "outputs": [], "warnings": warnings }))
}

struct CancellableSource {
    file: File,
    length: u64,
    cancelled: Arc<AtomicBool>,
}
impl CancellableSource {
    fn check(&self) -> io::Result<()> {
        if self.cancelled.load(Ordering::Acquire) {
            Err(io::Error::other("cancelled"))
        } else {
            Ok(())
        }
    }
}
impl Read for CancellableSource {
    fn read(&mut self, bytes: &mut [u8]) -> io::Result<usize> {
        self.check()?;
        self.file.read(bytes)
    }
}
impl Seek for CancellableSource {
    fn seek(&mut self, position: SeekFrom) -> io::Result<u64> {
        self.check()?;
        self.file.seek(position)
    }
}
impl MediaSource for CancellableSource {
    fn is_seekable(&self) -> bool {
        true
    }
    fn byte_len(&self) -> Option<u64> {
        Some(self.length)
    }
}

fn validate_parameters(parameters: &CodecParameters) -> Result<(), String> {
    if parameters
        .max_frames_per_packet
        .is_some_and(|n| n > MAX_PACKET_FRAMES as u64)
    {
        return Err("Declared audio packet exceeds the analysis memory limit.".into());
    }
    if parameters
        .extra_data
        .as_ref()
        .is_some_and(|data| data.len() > 1024 * 1024)
    {
        return Err("Codec configuration exceeds the analysis memory limit.".into());
    }
    if let Some(rate) = parameters.sample_rate {
        validate_rate(rate)?;
    }
    if let Some(channels) = parameters.channels {
        if channels.is_empty() || channels.count() > MAX_CHANNELS {
            return Err("Audio analysis supports one to eight channels.".into());
        }
    }
    Ok(())
}
fn validate_rate(rate: u32) -> Result<(), String> {
    if !(MIN_RATE..=MAX_RATE).contains(&rate) {
        Err(format!(
            "Audio analysis supports sample rates from {MIN_RATE} to {MAX_RATE} Hz."
        ))
    } else {
        Ok(())
    }
}
fn validate_spec(spec: SignalSpec) -> Result<(), String> {
    validate_rate(spec.rate)?;
    if spec.channels.is_empty() || spec.channels.count() > MAX_CHANNELS {
        return Err("Audio analysis supports one to eight channels.".into());
    }
    Ok(())
}

fn shortterm_frames(rate: u32) -> u64 {
    // Match the meter's rounded 100 ms block size, including rates such as 11025 Hz.
    ((rate as u64 + 5) / 10) * 30
}

/// Explicit Symphonia plane order -> BS.1770 position. Unknown/height/wide layouts fail clearly.
fn loudness_channel_map(channels: Channels) -> Result<Vec<Channel>, String> {
    let front_pair = Channels::FRONT_LEFT | Channels::FRONT_RIGHT;
    let rear_pair = Channels::REAR_LEFT | Channels::REAR_RIGHT;
    let side_pair = Channels::SIDE_LEFT | Channels::SIDE_RIGHT;
    if channels.count() > 1 && !channels.contains(front_pair) {
        return Err("Multichannel loudness requires an identified front left/right pair.".into());
    }
    if (channels.intersects(rear_pair) && !channels.contains(rear_pair))
        || (channels.intersects(side_pair) && !channels.contains(side_pair))
    {
        return Err(
            "Incomplete surround channel pairs are not supported for loudness measurement.".into(),
        );
    }
    let has_side_pair = channels.contains(side_pair);
    channels.iter().map(|channel| {
        if channel == Channels::FRONT_LEFT { Ok(Channel::Left) }
        else if channel == Channels::FRONT_RIGHT { Ok(Channel::Right) }
        else if channel == Channels::FRONT_CENTRE { Ok(Channel::Center) }
        else if channel == Channels::LFE1 { Ok(Channel::Unused) }
        // WAVE quad/5.1 uses its back bits for the conventional surround pair.
        // A separate side pair identifies a 7.1 back pair instead.
        else if channel == Channels::REAR_LEFT { Ok(if has_side_pair { Channel::Mp135 } else { Channel::LeftSurround }) }
        else if channel == Channels::REAR_RIGHT { Ok(if has_side_pair { Channel::Mm135 } else { Channel::RightSurround }) }
        else if channel == Channels::SIDE_LEFT { Ok(Channel::Mp090) }
        else if channel == Channels::SIDE_RIGHT { Ok(Channel::Mm090) }
        else { Err("This channel layout is not supported for standards-based loudness measurement.".into()) }
    }).collect()
}

struct Analysis {
    spec: SignalSpec,
    frames: u64,
    square_sums: Vec<f64>,
    peaks: Vec<f64>,
    spectrum: Option<Spectrum>,
    meter: Option<EbuR128>,
    next_shortterm_probe: u64,
    has_shortterm_above_gate: bool,
}
impl Analysis {
    fn new(spec: SignalSpec, loudness: bool) -> Result<Self, String> {
        let count = spec.channels.count();
        let meter = if loudness {
            let channel_map = loudness_channel_map(spec.channels)?;
            let mut meter = EbuR128::new(
                count as u32,
                spec.rate,
                Mode::I | Mode::LRA | Mode::TRUE_PEAK | Mode::SAMPLE_PEAK | Mode::HISTOGRAM,
            )
            .map_err(|e| format!("Cannot initialize EBU R128 meter: {e}"))?;
            meter
                .set_channel_map(&channel_map)
                .map_err(|e| e.to_string())?;
            Some(meter)
        } else {
            None
        };
        Ok(Self {
            spec,
            frames: 0,
            square_sums: vec![0.0; count],
            peaks: vec![0.0; count],
            spectrum: (!loudness).then(|| Spectrum::new(count)),
            meter,
            next_shortterm_probe: shortterm_frames(spec.rate),
            has_shortterm_above_gate: false,
        })
    }
    fn add(&mut self, samples: &[f32], context: &crate::ToolContext) -> Result<(), String> {
        let count = self.spec.channels.count();
        if !samples.len().is_multiple_of(count) {
            return Err("Decoder returned an incomplete audio frame.".into());
        }
        for frame in samples.chunks_exact(count) {
            for (channel, sample) in frame.iter().enumerate() {
                if !sample.is_finite() {
                    return Err("The decoded audio contains non-finite sample values.".into());
                }
                let sample = *sample as f64;
                self.square_sums[channel] += sample * sample;
                self.peaks[channel] = self.peaks[channel].max(sample.abs());
            }
        }
        if let Some(spectrum) = &mut self.spectrum {
            spectrum.add(samples, count, context)?;
        }
        if let Some(meter) = &mut self.meter {
            let mut rest = samples;
            while !rest.is_empty() {
                context.check_cancelled()?;
                let until_probe = self.next_shortterm_probe.saturating_sub(self.frames) as usize;
                let frames = (rest.len() / count).min(until_probe.max(1));
                let (block, next) = rest.split_at(frames * count);
                meter
                    .add_frames_f32(block)
                    .map_err(|e| format!("Loudness measurement failed: {e}"))?;
                self.frames = self
                    .frames
                    .checked_add(frames as u64)
                    .ok_or("Audio duration exceeds the analysis limit.")?;
                if self.frames >= self.next_shortterm_probe {
                    if meter
                        .loudness_shortterm()
                        .is_ok_and(|v| v.is_finite() && v >= -70.0)
                    {
                        self.has_shortterm_above_gate = true;
                    }
                    self.next_shortterm_probe = self
                        .next_shortterm_probe
                        .saturating_add(shortterm_frames(self.spec.rate) / 3);
                }
                rest = next;
            }
        } else {
            self.frames = self
                .frames
                .checked_add((samples.len() / count) as u64)
                .ok_or("Audio duration exceeds the analysis limit.")?;
        }
        Ok(())
    }
    fn is_silent(&self) -> bool {
        self.peaks.iter().all(|peak| *peak == 0.0)
    }
    fn mean_square(&self) -> f64 {
        self.square_sums.iter().sum::<f64>()
            / self.spec.channels.count() as f64
            / self.frames.max(1) as f64
    }
    fn finish_spectrum(&mut self, context: &crate::ToolContext) -> Result<(), String> {
        if let Some(spectrum) = &mut self.spectrum {
            spectrum.finish(context)?;
        }
        Ok(())
    }
    fn base_result(&self, codec: &str) -> Value {
        json!({ "sampleRate": self.spec.rate, "channels": self.spec.channels.count(),
            "channelLayout": format!("{:?}", self.spec.channels), "codec": codec,
            "durationSeconds": self.frames as f64 / self.spec.rate as f64, "framesAnalyzed": self.frames,
            "rmsDbfs": power_db(self.mean_square()),
            "channelRmsDbfs": self.square_sums.iter().map(|p| power_db(*p / self.frames.max(1) as f64)).collect::<Vec<_>>(),
            "samplePeakDbfs": amplitude_db(self.peaks.iter().copied().fold(0.0, f64::max)),
            "channelSamplePeakDbfs": self.peaks.iter().map(|p| amplitude_db(*p)).collect::<Vec<_>>() })
    }
    fn spectrum_result(&self, point_count: usize, codec: &str) -> Value {
        let mut data = self.base_result(codec);
        let spectrum = self.spectrum.as_ref().unwrap();
        data["points"] = spectrum.points(point_count, self.spec.rate);
        data["fftSize"] = json!(FFT_SIZE);
        data["windowCount"] = json!(spectrum.windows);
        data["frequencyResolutionHz"] = json!(self.spec.rate as f64 / FFT_SIZE as f64);
        data["dominantFrequencyHz"] = json!(spectrum
            .dominant_bin()
            .map(|i| i as f64 * self.spec.rate as f64 / FFT_SIZE as f64));
        data["method"] = json!("Whole-file Hann-window Welch power spectrum, 50% overlap, independent channel energies; dBFS is band mean-square power, not amplitude.");
        data
    }
    fn add_provenance_clues(&self, data: &mut Value, codec: &str) {
        let spectrum = self.spectrum.as_ref().unwrap();
        let powers = spectrum.mean_channel_powers();
        let total = powers.iter().sum::<f64>();
        let signal_db = power_db(self.mean_square());
        let insufficient = signal_db.is_none_or(|v| v < -90.0)
            || self.frames < self.spec.rate as u64
            || self.spec.rate < 32_000;
        let lossy_codec = matches!(
            codec,
            "mp1" | "mp2" | "mp3" | "aac" | "vorbis" | "adpcm_ms" | "adpcm_ima_wav"
        );
        let bandwidth = if total > 0.0 {
            let mut cumulative = 0.0;
            powers
                .iter()
                .position(|p| {
                    cumulative += p;
                    cumulative >= total * 0.999
                })
                .map(|i| i as f64 * self.spec.rate as f64 / FFT_SIZE as f64)
        } else {
            None
        };
        let high_energy = if self.spec.rate >= 40_000 && total > 0.0 {
            Some(
                powers
                    .iter()
                    .enumerate()
                    .filter(|(i, _)| {
                        *i as f64 * self.spec.rate as f64 / FFT_SIZE as f64 >= 16_000.0
                    })
                    .map(|(_, p)| *p)
                    .sum::<f64>()
                    / total,
            )
        } else {
            None
        };
        let mut clues = Vec::new();
        if lossy_codec {
            clues.push(json!({ "kind": "currentCodec", "confidence": "high", "message": format!("The current file uses the lossy {codec} codec. This identifies its present encoding, not its complete source history.") }));
        }
        if insufficient {
            clues.push(json!({ "kind": "insufficientEvidence", "confidence": "low", "message": "Silence, very quiet/short audio, or limited sample rate prevents a useful spectral source inference." }));
        } else {
            let occupied = powers.iter().filter(|p| **p >= total * 1e-5).count();
            if occupied >= 128
                && bandwidth.is_some_and(|hz| hz < 19_000.0)
                && high_energy.is_some_and(|p| p < 1e-4)
            {
                clues.push(json!({ "kind": "limitedHighFrequencyEnergy", "confidence": "low", "message": "Little high-frequency energy was observed. Lossy encoding is one possible explanation; the recording, mastering, filtering and musical content can produce the same result." }));
            } else {
                clues.push(json!({ "kind": "spectralObservation", "confidence": "low", "message": "The measured spectrum does not establish whether the original source was lossless. High-frequency energy can also be added by noise or processing." }));
            }
        }
        data["assessment"] = json!(if lossy_codec {
            "current-codec-lossy"
        } else {
            "inconclusive"
        });
        data["confidence"] = json!(if lossy_codec { "high" } else { "low" });
        data["provenanceCertified"] = json!(false);
        data["measuredBandwidthHz"] = json!(bandwidth);
        data["energyFractionAbove16Khz"] = json!(high_energy);
        data["clues"] = json!(clues);
        data["limits"] = json!(["Spectral clues cannot authenticate source provenance or prove a file is lossless.",
            "A lossless codec preserves its input; that input may already contain lossy encoding or upsampling.",
            "Bandwidth depends on sample rate, content, recording equipment and mastering; silence and low sample rates are not evidence of fake lossless audio.",
            "This whole-file average can hide changes between sections; no codec fingerprint or original-source comparison is performed."]);
    }
    fn loudness_result(
        &mut self,
        codec: &str,
        context: &crate::ToolContext,
    ) -> Result<Value, String> {
        let mut data = self.base_result(codec);
        let meter = self.meter.as_mut().unwrap();
        let integrated = meter.loudness_global().ok().filter(|v| v.is_finite());
        let range = if self.has_shortterm_above_gate {
            meter.loudness_range().ok().filter(|v| v.is_finite())
        } else {
            None
        };
        // Drain only the finite FIR peak interpolator. Do this AFTER saving loudness so padding
        // cannot change integrated loudness, LRA, measured duration or the reported sample peak.
        context.check_cancelled()?;
        meter
            .add_frames_f32(&vec![0.0; 64 * self.spec.channels.count()])
            .map_err(|e| e.to_string())?;
        let mut channel_measurements = Vec::new();
        let mut maximum_true_peak = 0.0_f64;
        for (index, channel) in self.spec.channels.iter().enumerate() {
            context.check_cancelled()?;
            let peak = meter.true_peak(index as u32).map_err(|e| e.to_string())?;
            maximum_true_peak = maximum_true_peak.max(peak);
            channel_measurements.push(json!({ "channel": format!("{:?}", channel),
                "samplePeakDbfs": amplitude_db(self.peaks[index]), "truePeakDbtp": amplitude_db(peak) }));
        }
        data["integratedLufs"] = json!(integrated);
        data["loudnessRangeLu"] = json!(range);
        data["truePeakDbtp"] = json!(amplitude_db(maximum_true_peak));
        data["channelMeasurements"] = json!(channel_measurements);
        data["standard"] = json!("ITU-R BS.1770 / EBU R128; EBU Tech 3342 loudness range");
        data["method"] = json!("ebur128 0.1.10: K-weighting, explicit channel map (LFE excluded from loudness), absolute/relative gates; bounded histogram integration (0.1 LU bins), interpolated true peak measured separately from sample peak.");
        data["truePeakOversampling"] = json!(if self.spec.rate < 96_000 {
            4
        } else if self.spec.rate < 192_000 {
            2
        } else {
            1
        });
        Ok(data)
    }
}

struct Spectrum {
    fft: Arc<dyn Fft<f32>>,
    scratch: Vec<Complex<f32>>,
    transform: Vec<Complex<f32>>,
    pending: Vec<Vec<f32>>,
    sums: Vec<Vec<f64>>,
    filled: usize,
    new_frames: usize,
    windows: u64,
    weight: f64,
}
impl Spectrum {
    fn new(channels: usize) -> Self {
        let fft = FftPlanner::<f32>::new().plan_fft_forward(FFT_SIZE);
        let scratch = vec![Complex::default(); fft.get_inplace_scratch_len()];
        Self {
            fft,
            scratch,
            transform: vec![Complex::default(); FFT_SIZE],
            pending: vec![vec![0.0; FFT_SIZE]; channels],
            sums: vec![vec![0.0; FFT_SIZE / 2 + 1]; channels],
            filled: 0,
            new_frames: 0,
            windows: 0,
            weight: 0.0,
        }
    }
    fn add(
        &mut self,
        samples: &[f32],
        channels: usize,
        context: &crate::ToolContext,
    ) -> Result<(), String> {
        for frame in samples.chunks_exact(channels) {
            for (channel, sample) in frame.iter().enumerate() {
                self.pending[channel][self.filled] = *sample;
            }
            self.filled += 1;
            self.new_frames += 1;
            if self.filled == FFT_SIZE {
                self.transform_window(context)?;
                for channel in &mut self.pending {
                    channel.copy_within(FFT_SIZE / 2.., 0);
                }
                self.filled = FFT_SIZE / 2;
                self.new_frames = 0;
            }
        }
        Ok(())
    }
    fn finish(&mut self, context: &crate::ToolContext) -> Result<(), String> {
        if self.new_frames > 0 {
            self.transform_window(context)?;
        }
        Ok(())
    }
    fn transform_window(&mut self, context: &crate::ToolContext) -> Result<(), String> {
        context.check_cancelled()?;
        if self.filled == 0 {
            return Ok(());
        }
        let window: Vec<f32> = (0..self.filled)
            .map(|i| {
                if self.filled == 1 {
                    1.0
                } else {
                    (0.5 - 0.5
                        * (2.0 * std::f64::consts::PI * i as f64 / (self.filled - 1) as f64).cos())
                        as f32
                }
            })
            .collect();
        let window_energy = window.iter().map(|w| (*w as f64).powi(2)).sum::<f64>();
        // A two-frame Hann window is zero at both ends. A rectangular fallback covers tiny files.
        let rectangular = window_energy <= f64::EPSILON;
        let normalization = FFT_SIZE as f64
            * if rectangular {
                self.filled as f64
            } else {
                window_energy
            };
        let weight = self.new_frames as f64;
        for (channel, sums) in self.pending.iter().zip(self.sums.iter_mut()) {
            context.check_cancelled()?;
            self.transform.fill(Complex::default());
            for i in 0..self.filled {
                self.transform[i].re = channel[i] * if rectangular { 1.0 } else { window[i] };
            }
            self.fft
                .process_with_scratch(&mut self.transform, &mut self.scratch);
            for (bin, sum) in sums.iter_mut().enumerate() {
                let sided = if bin == 0 || bin == FFT_SIZE / 2 {
                    1.0
                } else {
                    2.0
                };
                let value = self.transform[bin];
                if !value.re.is_finite() || !value.im.is_finite() {
                    return Err("Audio sample levels exceed the spectrum measurement range.".into());
                }
                let square = (value.re as f64).powi(2) + (value.im as f64).powi(2);
                *sum += square * sided / normalization * weight;
            }
        }
        self.weight += weight;
        self.windows += 1;
        Ok(())
    }
    fn mean_channel_powers(&self) -> Vec<f64> {
        (0..FFT_SIZE / 2 + 1)
            .map(|bin| {
                self.sums.iter().map(|s| s[bin]).sum::<f64>()
                    / self.weight.max(1.0)
                    / self.sums.len() as f64
            })
            .collect()
    }
    fn dominant_bin(&self) -> Option<usize> {
        self.mean_channel_powers()
            .iter()
            .copied()
            .enumerate()
            .skip(1)
            .filter(|(_, power)| *power > 0.0)
            .max_by(|a, b| a.1.total_cmp(&b.1))
            .map(|(bin, _)| bin)
    }
    fn points(&self, maximum: usize, rate: u32) -> Value {
        let bins = FFT_SIZE / 2 + 1;
        let width = bins.div_ceil(maximum);
        let points: Vec<Value> = (0..bins).step_by(width).map(|start| {
            let end = (start + width).min(bins);
            let channel_power: Vec<f64> = self.sums.iter().map(|s| s[start..end].iter().sum::<f64>() / self.weight.max(1.0)).collect();
            let power = channel_power.iter().sum::<f64>() / channel_power.len() as f64;
            json!({ "frequencyHz": (start + end - 1) as f64 * 0.5 * rate as f64 / FFT_SIZE as f64,
                "fromHz": start as f64 * rate as f64 / FFT_SIZE as f64,
                "toHz": (end - 1) as f64 * rate as f64 / FFT_SIZE as f64,
                "db": power_db(power), "channelDb": channel_power.into_iter().map(power_db).collect::<Vec<_>>() })
        }).collect();
        json!(points)
    }
}
fn power_db(power: f64) -> Option<f64> {
    if power > 0.0 && power.is_finite() {
        Some(10.0 * power.log10())
    } else {
        None
    }
}
fn amplitude_db(amplitude: f64) -> Option<f64> {
    if amplitude > 0.0 && amplitude.is_finite() {
        Some(20.0 * amplitude.log10())
    } else {
        None
    }
}

#[cfg(test)]
mod tests;
