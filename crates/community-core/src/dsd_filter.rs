//! Streaming DSD low-pass decimator. The 3-stage CIC runs at the bit rate;
//! a symmetric Kaiser FIR both rejects the output-rate aliases and corrects
//! CIC passband droop. All output rates are within XAudio2's 200 kHz limit.

const FIR_LEN: usize = 129;
const FIR_DELAY: u64 = ((FIR_LEN - 1) / 2) as u64;
const CIC_RATE: u32 = 352_800;

pub(crate) struct DsdFilter {
    channels: Vec<CicChannel>,
    cic_factor: u32,
    output_factor: u32,
    bit_phase: u32,
    cic_index: u64,
    next_frame: u64,
    next_target: u64,
    history: Vec<[f64; FIR_LEN]>,
    history_pos: usize,
    taps: [f64; FIR_LEN],
}

#[derive(Default, Clone)]
struct CicChannel {
    integrator: [i64; 3],
    comb_delay: [i64; 3],
}

impl DsdFilter {
    pub fn new(sample_rate: u32, channels: u16) -> Result<(Self, u32), String> {
        if !sample_rate.is_multiple_of(CIC_RATE) {
            return Err("Unsupported DSD rate for PCM conversion.".into());
        }
        let cic_factor = sample_rate / CIC_RATE;
        let output_factor = if sample_rate == 2_822_400 { 4 } else { 2 };
        if ![8, 16, 32, 64].contains(&cic_factor) {
            return Err("Unsupported DSD decimation factor.".into());
        }
        let output_rate = CIC_RATE / output_factor;
        let filter = Self {
            channels: vec![CicChannel::default(); usize::from(channels)],
            cic_factor,
            output_factor,
            bit_phase: 0,
            cic_index: 0,
            next_frame: 0,
            next_target: FIR_DELAY,
            history: vec![[0.0; FIR_LEN]; usize::from(channels)],
            history_pos: 0,
            taps: design_taps(),
        };
        Ok((filter, output_rate))
    }

    pub fn decimation_bits(&self) -> u32 {
        self.cic_factor * self.output_factor
    }

    pub fn reset_at_frame(&mut self, frame: u64) {
        self.channels.fill(CicChannel::default());
        for channel in &mut self.history {
            channel.fill(0.0);
        }
        self.bit_phase = 0;
        self.cic_index = frame * u64::from(self.output_factor);
        self.next_frame = frame;
        self.next_target = self.cic_index + FIR_DELAY;
        self.history_pos = 0;
    }

    /// Feed one bit from each channel, encoded as 0 or 1. Returns a complete
    /// interleaved PCM frame when the centered FIR position is reached.
    pub fn push_bits(&mut self, bits: &[u8]) -> Option<[f32; 6]> {
        let mut levels = [0i64; 6];
        for (level, bit) in levels.iter_mut().zip(bits) {
            *level = if *bit == 0 { -1 } else { 1 };
        }
        self.push_levels(&levels[..self.channels.len()])
    }

    fn push_levels(&mut self, levels: &[i64]) -> Option<[f32; 6]> {
        for (channel, &x) in self.channels.iter_mut().zip(levels) {
            channel.integrator[0] = channel.integrator[0].wrapping_add(x);
            channel.integrator[1] = channel.integrator[1].wrapping_add(channel.integrator[0]);
            channel.integrator[2] = channel.integrator[2].wrapping_add(channel.integrator[1]);
        }
        self.bit_phase += 1;
        if self.bit_phase < self.cic_factor {
            return None;
        }
        self.bit_phase = 0;
        let gain = f64::from(self.cic_factor).powi(3);
        let mut output = [0.0f64; 6];
        for (index, channel) in self.channels.iter_mut().enumerate() {
            let mut value = channel.integrator[2];
            for previous in &mut channel.comb_delay {
                let next = value.wrapping_sub(*previous);
                *previous = value;
                value = next;
            }
            output[index] = value as f64 / gain;
        }
        self.push_cic_values(&output[..self.channels.len()])
    }

    /// Flush centered FIR lookahead after logical EOF without inventing DSD
    /// samples or allowing the padding bytes in a DSF block into the stream.
    pub fn push_silence(&mut self) -> Option<[f32; 6]> {
        let mut frame = None;
        for _ in 0..self.cic_factor {
            frame = self.push_levels(&[0; 6][..self.channels.len()]).or(frame);
        }
        frame
    }

    pub fn finish_partial_cic(&mut self) -> Option<[f32; 6]> {
        let mut frame = None;
        while self.bit_phase != 0 {
            frame = self.push_levels(&[0; 6][..self.channels.len()]).or(frame);
        }
        frame
    }

    fn push_cic_values(&mut self, values: &[f64]) -> Option<[f32; 6]> {
        for (history, &value) in self.history.iter_mut().zip(values) {
            history[self.history_pos] = value;
        }
        let result = if self.cic_index == self.next_target {
            let mut frame = [0.0f32; 6];
            for (channel, history) in self.history.iter().enumerate() {
                let mut sum = self.taps[FIR_DELAY as usize]
                    * history[(self.history_pos + FIR_LEN - FIR_DELAY as usize) % FIR_LEN];
                let mut newest = self.history_pos;
                let mut oldest = (self.history_pos + 1) % FIR_LEN;
                for tap in &self.taps[..FIR_DELAY as usize] {
                    sum += *tap * (history[newest] + history[oldest]);
                    newest = if newest == 0 { FIR_LEN - 1 } else { newest - 1 };
                    oldest += 1;
                    if oldest == FIR_LEN {
                        oldest = 0;
                    }
                }
                frame[channel] = sum.clamp(-1.0, 1.0) as f32;
            }
            self.next_frame += 1;
            self.next_target += u64::from(self.output_factor);
            Some(frame)
        } else {
            None
        };
        self.history_pos = (self.history_pos + 1) % FIR_LEN;
        self.cic_index += 1;
        result
    }
}

fn design_taps() -> [f64; FIR_LEN] {
    // 20 kHz passband; ~44.1 kHz stopband for DSD64's 88.2 kHz output.
    // The other rates output 176.4 kHz, so this is deliberately conservative.
    const CUTOFF: f64 = 32_000.0 / CIC_RATE as f64;
    const BETA: f64 = 8.6;
    let denominator = bessel_i0(BETA);
    let mut lowpass = [0.0; FIR_LEN];
    for (i, tap) in lowpass.iter_mut().enumerate() {
        let x = i as f64 - FIR_DELAY as f64;
        let sinc = if x == 0.0 {
            2.0 * CUTOFF
        } else {
            (2.0 * std::f64::consts::PI * CUTOFF * x).sin() / (std::f64::consts::PI * x)
        };
        let scaled = x / FIR_DELAY as f64;
        *tap = sinc * bessel_i0(BETA * (1.0 - scaled * scaled).sqrt()) / denominator;
    }
    // H_comp(f) = 1 + k (1-cos(w)); approximates inverse CIC^3 droop
    // across the 0–20 kHz passband. The correction does not loosen FIR stopband.
    let k = 0.25;
    let mut taps = [0.0; FIR_LEN];
    for i in 0..FIR_LEN {
        taps[i] += (1.0 + k) * lowpass[i];
        if i > 0 {
            taps[i] -= 0.5 * k * lowpass[i - 1];
        }
        if i + 1 < FIR_LEN {
            taps[i] -= 0.5 * k * lowpass[i + 1];
        }
    }
    let dc = taps.iter().sum::<f64>();
    for tap in &mut taps {
        *tap /= dc;
    }
    taps
}

fn bessel_i0(x: f64) -> f64 {
    let mut term = 1.0;
    let mut sum = 1.0;
    for k in 1..=24 {
        term *= (x * x / 4.0) / (k * k) as f64;
        sum += term;
        if term < 1e-15 * sum {
            break;
        }
    }
    sum
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn output_rates_fit_xaudio_and_taps_are_symmetric() {
        for (input, output) in [
            (2_822_400, 88_200),
            (5_644_800, 176_400),
            (11_289_600, 176_400),
            (22_579_200, 176_400),
        ] {
            let (filter, actual) = DsdFilter::new(input, 2).unwrap();
            assert_eq!(actual, output);
            assert_eq!(filter.decimation_bits(), input / output);
            for i in 0..FIR_LEN {
                assert!((filter.taps[i] - filter.taps[FIR_LEN - 1 - i]).abs() < 1e-10);
            }
        }
    }
}
