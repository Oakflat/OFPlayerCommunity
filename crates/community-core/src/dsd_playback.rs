use crate::{
    dsd_container::{self, BitOrder, DsdByteReader},
    dsd_filter::DsdFilter,
};
use rodio::{source::SeekError, Source};
use std::{
    collections::VecDeque,
    io,
    path::Path,
    sync::{Arc, Mutex},
    time::Duration,
};

const MAX_CHANNELS: usize = 6;
const SEEK_PREROLL_FRAMES: u64 = 256;

pub(crate) struct DsdPcmSource {
    reader: DsdByteReader,
    filter: DsdFilter,
    channels: u16,
    bit_order: BitOrder,
    pcm_sample_rate: u32,
    duration: Duration,
    total_frames: u64,
    next_frame: u64,
    pending_samples: VecDeque<f32>,
    input_ended: bool,
    exhausted: bool,
    decode_error: Arc<Mutex<Option<String>>>,
}

pub(crate) struct DsdPcmSourceInfo {
    pub source: DsdPcmSource,
    pub dsd_sample_rate: u32,
    pub pcm_sample_rate: u32,
    pub channels: u16,
    pub duration: Option<Duration>,
    pub decode_error: Arc<Mutex<Option<String>>>,
}

impl DsdPcmSource {
    pub(crate) fn open(path: &Path) -> Result<DsdPcmSourceInfo, String> {
        let info = dsd_container::inspect(path)?;
        let reader = DsdByteReader::open(path, info.clone())?;
        let (filter, pcm_sample_rate) = DsdFilter::new(info.sample_rate, info.channels)?;
        // Keep the final partial PCM frame; DSF sample_count remains the exact duration.
        let total_frames = info
            .sample_count
            .div_ceil(u64::from(filter.decimation_bits()));
        let duration = Duration::from_secs_f64(info.duration_seconds());
        let decode_error = Arc::new(Mutex::new(None));
        let source = Self {
            reader,
            filter,
            channels: info.channels,
            bit_order: info.bit_order,
            pcm_sample_rate,
            duration,
            total_frames,
            next_frame: 0,
            pending_samples: VecDeque::with_capacity(MAX_CHANNELS),
            input_ended: false,
            exhausted: false,
            decode_error: decode_error.clone(),
        };
        Ok(DsdPcmSourceInfo {
            source,
            dsd_sample_rate: info.sample_rate,
            pcm_sample_rate,
            channels: info.channels,
            duration: Some(duration),
            decode_error,
        })
    }

    fn fill_pending_samples(&mut self) {
        if self.exhausted {
            return;
        }
        if self.next_frame >= self.total_frames {
            self.exhausted = true;
            return;
        }
        let mut frame_bytes = [0u8; MAX_CHANNELS];
        let mut bits = [0u8; MAX_CHANNELS];
        while self.pending_samples.is_empty() {
            if self.input_ended {
                if let Some(frame) = self.filter.push_silence() {
                    self.queue_frame(frame);
                }
                continue;
            }
            match self
                .reader
                .next_frame(&mut frame_bytes[..usize::from(self.channels)])
            {
                Ok(Some(valid_bits)) => {
                    for index in 0..valid_bits {
                        let shift = match self.bit_order {
                            BitOrder::LeastFirst => index,
                            BitOrder::MostFirst => 7 - index,
                        };
                        for channel in 0..usize::from(self.channels) {
                            bits[channel] = (frame_bytes[channel] >> shift) & 1;
                        }
                        if let Some(frame) =
                            self.filter.push_bits(&bits[..usize::from(self.channels)])
                        {
                            self.queue_frame(frame);
                        }
                    }
                }
                Ok(None) => {
                    self.input_ended = true;
                    if let Some(frame) = self.filter.finish_partial_cic() {
                        self.queue_frame(frame);
                    }
                }
                Err(error) => {
                    if let Ok(mut shared) = self.decode_error.lock() {
                        if shared.is_none() {
                            *shared = Some(error);
                        }
                    }
                    self.exhausted = true;
                    return;
                }
            }
        }
    }

    fn queue_frame(&mut self, frame: [f32; 6]) {
        if self.next_frame < self.total_frames {
            self.pending_samples
                .extend(frame[..usize::from(self.channels)].iter().copied());
            self.next_frame += 1;
        } else {
            self.exhausted = true;
        }
    }

    fn seek_frame(&mut self, frame: u64) -> Result<(), String> {
        let frame = frame.min(self.total_frames);
        let start_frame = frame.saturating_sub(SEEK_PREROLL_FRAMES);
        let byte_index = start_frame
            .checked_mul(u64::from(self.filter.decimation_bits() / 8))
            .ok_or("DSD seek offset overflow.")?;
        self.reader.seek_byte(byte_index)?;
        self.filter.reset_at_frame(start_frame);
        self.next_frame = start_frame;
        self.pending_samples.clear();
        self.input_ended = false;
        self.exhausted = false;
        if let Ok(mut shared) = self.decode_error.lock() {
            *shared = None;
        }
        while self.next_frame < frame {
            self.fill_pending_samples();
            if self.pending_samples.is_empty() {
                return Err("Failed to decode DSD seek preroll.".into());
            }
            self.pending_samples.clear();
        }
        if frame == self.total_frames {
            self.exhausted = true;
        }
        Ok(())
    }
}

impl Iterator for DsdPcmSource {
    type Item = f32;
    fn next(&mut self) -> Option<Self::Item> {
        if self.pending_samples.is_empty() {
            self.fill_pending_samples();
        }
        self.pending_samples.pop_front()
    }
}

impl Source for DsdPcmSource {
    fn current_span_len(&self) -> Option<usize> {
        None
    }
    fn channels(&self) -> u16 {
        self.channels
    }
    fn sample_rate(&self) -> u32 {
        self.pcm_sample_rate
    }
    fn total_duration(&self) -> Option<Duration> {
        Some(self.duration)
    }
    fn try_seek(&mut self, pos: Duration) -> Result<(), SeekError> {
        let frame = pos
            .as_secs()
            .saturating_mul(u64::from(self.pcm_sample_rate))
            .saturating_add(
                u64::from(pos.subsec_nanos()) * u64::from(self.pcm_sample_rate) / 1_000_000_000,
            );
        self.seek_frame(frame)
            .map_err(|error| SeekError::Other(Box::new(io::Error::other(error))))
    }
}

#[cfg(test)]
pub(crate) fn dsd_duration_seconds(
    audio_length_bytes: u64,
    channels: u16,
    sample_rate: u32,
) -> f64 {
    if channels == 0 || sample_rate == 0 {
        return 0.0;
    }
    audio_length_bytes as f64 * 8.0 / f64::from(channels) / f64::from(sample_rate)
}

#[cfg(test)]
pub(crate) fn dsd_sample_rate_from_multiplier(multiplier: i32) -> Result<u32, String> {
    let multiplier = u32::try_from(multiplier).map_err(|_| "Invalid DSD multiplier.")?;
    let rate = 2_822_400u32
        .checked_mul(multiplier)
        .ok_or("DSD rate overflow.")?;
    if [2_822_400, 5_644_800, 11_289_600, 22_579_200].contains(&rate) {
        Ok(rate)
    } else {
        Err("Unsupported DSD sample rate.".into())
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::dsd_container::tests::{dff_bytes, dsf_bytes, temp_path};
    use std::{fs, fs::OpenOptions};
    #[test]
    fn dsd_duration_uses_one_bit_samples() {
        assert_eq!(dsd_duration_seconds(705_600, 2, 2_822_400), 1.0);
    }
    #[test]
    fn dsd_sample_rate_scales_from_dsd64() {
        assert_eq!(dsd_sample_rate_from_multiplier(4).unwrap(), 11_289_600);
    }

    fn dsd_from_sine(rate: u32, frequency: f64, seconds: f64) -> Vec<u8> {
        let count = (f64::from(rate) * seconds) as usize;
        let mut bytes = vec![0u8; count.div_ceil(8)];
        let mut integrator = 0.0;
        let mut previous = 0.0;
        let angle = 2.0 * std::f64::consts::PI * frequency / f64::from(rate);
        let (step_sin, step_cos) = angle.sin_cos();
        let (mut phase_sin, mut phase_cos) = (0.0, 1.0);
        for i in 0..count {
            integrator += 0.3 * phase_sin - previous;
            let bit = integrator >= 0.0;
            previous = if bit { 1.0 } else { -1.0 };
            if bit {
                bytes[i / 8] |= 1 << (i % 8);
            }
            (phase_sin, phase_cos) = (
                phase_sin * step_cos + phase_cos * step_sin,
                phase_cos * step_cos - phase_sin * step_sin,
            );
        }
        bytes
    }

    fn tone_amplitude(samples: &[f32], sample_rate: u32, frequency: f64) -> f64 {
        let start = (sample_rate / 50) as usize;
        let end = samples.len().saturating_sub(start);
        let mut sin_sum = 0.0;
        let mut cos_sum = 0.0;
        for (index, sample) in samples[start..end].iter().enumerate() {
            let angle = 2.0 * std::f64::consts::PI * frequency * (index + start) as f64
                / f64::from(sample_rate);
            sin_sum += f64::from(*sample) * angle.sin();
            cos_sum += f64::from(*sample) * angle.cos();
        }
        2.0 * sin_sum.hypot(cos_sum) / (end - start) as f64
    }

    #[test]
    fn dsd64_tone_passband_and_alias_rejection() {
        let rate = 2_822_400;
        for (frequency, seconds) in [
            (20.0, 0.6),
            (1_000.0, 0.12),
            (20_000.0, 0.12),
            (50_000.0, 0.12),
        ] {
            let bits = dsd_from_sine(rate, frequency, seconds);
            let path = temp_path("dsf");
            fs::write(
                &path,
                dsf_bytes(rate, (f64::from(rate) * seconds) as u64, &[bits]),
            )
            .unwrap();
            let info = DsdPcmSource::open(&path).unwrap();
            let output = info.source.collect::<Vec<_>>();
            assert_eq!(
                output.len(),
                ((f64::from(rate) * seconds) as u64).div_ceil(32) as usize
            );
            let measured_frequency = if frequency > 44_100.0 {
                88_200.0 - frequency
            } else {
                frequency
            };
            let amplitude = tone_amplitude(&output, 88_200, measured_frequency);
            if frequency <= 20_000.0 {
                let deviation_db = 20.0 * (amplitude / 0.3).log10();
                println!("DSD64 {frequency}Hz passband {deviation_db:.2} dB");
                assert!(
                    deviation_db.abs() <= 0.5,
                    "{frequency}Hz gain = {deviation_db:.2} dB"
                );
            } else {
                let attenuation_db = 20.0 * (amplitude / 0.3).log10();
                println!("DSD64 {frequency}Hz alias {attenuation_db:.2} dB");
                assert!(
                    attenuation_db <= -60.0,
                    "{frequency}Hz alias = {attenuation_db:.2} dB"
                );
            }
            fs::remove_file(path).unwrap();
        }
    }

    #[test]
    fn higher_dsd_rates_reject_out_of_band_tone() {
        for rate in [5_644_800, 11_289_600, 22_579_200] {
            for frequency in [20_000.0, 100_000.0] {
                let seconds = 0.08;
                let bits = dsd_from_sine(rate, frequency, seconds);
                let path = temp_path("dsf");
                fs::write(
                    &path,
                    dsf_bytes(rate, (f64::from(rate) * seconds) as u64, &[bits]),
                )
                .unwrap();
                let output = DsdPcmSource::open(&path)
                    .unwrap()
                    .source
                    .collect::<Vec<_>>();
                let folded = if frequency > 88_200.0 {
                    176_400.0 - frequency
                } else {
                    frequency
                };
                let amplitude = tone_amplitude(&output, 176_400, folded);
                let db = 20.0 * (amplitude / 0.3).log10();
                println!(
                    "DSD{} {frequency}Hz gain/alias {db:.2} dB",
                    rate / 2_822_400 * 64
                );
                if frequency <= 20_000.0 {
                    assert!(db.abs() <= 0.5);
                } else {
                    assert!(db <= -60.0);
                }
                fs::remove_file(path).unwrap();
            }
        }
    }

    #[test]
    fn random_seek_matches_linear_decode_across_dsf_blocks_and_tail() {
        let path = temp_path("dsf");
        let sample_count: u64 = 2 * 4096 * 8 + 17;
        let mut left: Vec<u8> = (0..sample_count.div_ceil(8))
            .map(|i| (i as u8).wrapping_mul(73))
            .collect();
        *left.last_mut().unwrap() &= 1;
        fs::write(&path, dsf_bytes(2_822_400, sample_count, &[left])).unwrap();
        let baseline = DsdPcmSource::open(&path)
            .unwrap()
            .source
            .collect::<Vec<_>>();
        assert_eq!(baseline.len(), sample_count.div_ceil(32) as usize);
        for frame in [
            0,
            1,
            255,
            1023,
            1024,
            1025,
            baseline.len() - 3,
            baseline.len() - 1,
        ] {
            let mut source = DsdPcmSource::open(&path).unwrap().source;
            let nanos = (frame as u64 * 1_000_000_000).div_ceil(88_200);
            source.try_seek(Duration::from_nanos(nanos)).unwrap();
            let got = source.take(8).collect::<Vec<_>>();
            assert_eq!(got.len(), 8.min(baseline.len() - frame));
            for (actual, expected) in got.iter().zip(&baseline[frame..]) {
                assert!(
                    (actual - expected).abs() < 1e-6,
                    "frame {frame}: {actual} != {expected}"
                );
            }
        }
        fs::remove_file(path).unwrap();
    }

    #[test]
    fn dff_stereo_backward_seek_matches_linear_decode() {
        let path = temp_path("dff");
        let mut audio = Vec::new();
        for i in 0..8192u64 {
            audio.push((i as u8).wrapping_mul(31));
            audio.push((i as u8).wrapping_mul(67));
        }
        fs::write(&path, dff_bytes(5_644_800, &audio)).unwrap();
        let baseline = DsdPcmSource::open(&path)
            .unwrap()
            .source
            .collect::<Vec<_>>();
        let mut source = DsdPcmSource::open(&path).unwrap().source;
        for frame in [200, 1000, 512, 101, 2047] {
            let nanos = (frame as u64 * 1_000_000_000).div_ceil(176_400);
            source.try_seek(Duration::from_nanos(nanos)).unwrap();
            let got = source.by_ref().take(16).collect::<Vec<_>>();
            let expected = &baseline[frame * 2..];
            assert_eq!(got.len(), 16.min(expected.len()));
            for (a, b) in got.iter().zip(expected) {
                assert!((a - b).abs() < 1e-6, "DFF frame {frame}: {a} != {b}");
            }
        }
        fs::remove_file(path).unwrap();
    }

    #[test]
    fn runtime_truncation_sets_error_instead_of_natural_end() {
        let path = temp_path("dsf");
        let count = 3 * 4096 * 8;
        fs::write(
            &path,
            dsf_bytes(2_822_400, count, &[vec![0x69; count as usize / 8]]),
        )
        .unwrap();
        let mut info = DsdPcmSource::open(&path).unwrap();
        OpenOptions::new()
            .write(true)
            .open(&path)
            .unwrap()
            .set_len(92 + 4096)
            .unwrap();
        let values = info.source.by_ref().count();
        assert!(values < count as usize / 32);
        assert!(info.decode_error.lock().unwrap().as_ref().is_some());
        fs::remove_file(path).unwrap();
    }

    #[test]
    fn partial_sample_counts_are_not_silent_or_lost() {
        for count in [1u64, 7, 9, 17] {
            let path = temp_path("dsf");
            let mut data = vec![0xff; count.div_ceil(8) as usize];
            if count % 8 != 0 {
                *data.last_mut().unwrap() &= (1u8 << (count % 8)) - 1;
            }
            fs::write(&path, dsf_bytes(2_822_400, count, &[data])).unwrap();
            let output = DsdPcmSource::open(&path)
                .unwrap()
                .source
                .collect::<Vec<_>>();
            assert_eq!(output.len(), 1);
            assert!(output[0] > 0.0, "{count} valid bits became silence");
            fs::remove_file(path).unwrap();
        }
    }

    #[test]
    fn dsf_padding_never_leaks_into_pcm() {
        let path = temp_path("dsf");
        let count: u64 = 4096 * 8 + 5;
        let mut bytes = dsf_bytes(2_822_400, count, &[vec![0x69; 4096 + 1]]);
        fs::write(&path, &bytes).unwrap();
        let baseline = DsdPcmSource::open(&path)
            .unwrap()
            .source
            .collect::<Vec<_>>();
        let last_block_start = 92 + 4096;
        bytes[last_block_start] |= 0xe0; // high 3 bits of final logical byte
        bytes[last_block_start + 1..last_block_start + 4096].fill(0xff);
        fs::write(&path, bytes).unwrap();
        let with_padding = DsdPcmSource::open(&path)
            .unwrap()
            .source
            .collect::<Vec<_>>();
        assert_eq!(with_padding, baseline);
        fs::remove_file(path).unwrap();
    }

    #[test]
    #[ignore = "local end-to-end decode throughput measurement"]
    fn benchmark_full_dsd_source_throughput() {
        for rate in [2_822_400, 5_644_800, 22_579_200] {
            let path = temp_path("dsf");
            let count = u64::from(rate);
            let channel = vec![0x69; count.div_ceil(8) as usize];
            fs::write(&path, dsf_bytes(rate, count, &[channel.clone(), channel])).unwrap();
            let begin = std::time::Instant::now();
            let source = DsdPcmSource::open(&path).unwrap();
            let output_rate = source.pcm_sample_rate;
            let mut values = 0usize;
            let mut checksum = 0.0f64;
            for sample in source.source {
                checksum += f64::from(std::hint::black_box(sample));
                values += 1;
            }
            let elapsed = begin.elapsed().as_secs_f64();
            assert_eq!(values, output_rate as usize * 2);
            println!("DSD{} stereo full source: {:.2} audio seconds / wall second ({elapsed:.3}s wall, checksum={:.4})",
                rate / 2_822_400 * 64, 1.0 / elapsed, std::hint::black_box(checksum));
            fs::remove_file(path).unwrap();
        }
    }
}
