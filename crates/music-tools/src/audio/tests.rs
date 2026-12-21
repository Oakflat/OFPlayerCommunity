use super::*;
use std::{fs, path::Path, sync::Mutex};
use tempfile::TempDir;

fn wav(
    path: &Path,
    rate: u32,
    channels: u16,
    frames: usize,
    mask: Option<u32>,
    sample: impl Fn(usize, usize) -> f32,
) {
    let mut bytes = Vec::new();
    bytes.extend_from_slice(b"RIFF");
    let format_size = if mask.is_some() { 40_u32 } else { 16_u32 };
    let data_size = frames as u32 * channels as u32 * 4;
    bytes.extend_from_slice(&(4 + 8 + format_size + 8 + data_size).to_le_bytes());
    bytes.extend_from_slice(b"WAVEfmt ");
    bytes.extend_from_slice(&format_size.to_le_bytes());
    bytes.extend_from_slice(&(if mask.is_some() { 0xfffe_u16 } else { 3_u16 }).to_le_bytes());
    bytes.extend_from_slice(&channels.to_le_bytes());
    bytes.extend_from_slice(&rate.to_le_bytes());
    bytes.extend_from_slice(
        &rate
            .saturating_mul(channels as u32)
            .saturating_mul(4)
            .to_le_bytes(),
    );
    bytes.extend_from_slice(&(channels * 4).to_le_bytes());
    bytes.extend_from_slice(&32_u16.to_le_bytes());
    if let Some(mask) = mask {
        bytes.extend_from_slice(&22_u16.to_le_bytes());
        bytes.extend_from_slice(&32_u16.to_le_bytes());
        bytes.extend_from_slice(&mask.to_le_bytes());
        bytes.extend_from_slice(&[
            3, 0, 0, 0, 0, 0, 0x10, 0, 0x80, 0, 0, 0xaa, 0, 0x38, 0x9b, 0x71,
        ]);
    }
    bytes.extend_from_slice(b"data");
    bytes.extend_from_slice(&data_size.to_le_bytes());
    for frame in 0..frames {
        for channel in 0..channels as usize {
            bytes.extend_from_slice(&sample(frame, channel).to_le_bytes());
        }
    }
    fs::write(path, bytes).unwrap();
}
fn request(path: &Path, tool: &str) -> crate::ToolRequest {
    serde_json::from_value(
        json!({"version": 1, "id": "audio-test", "tool": tool, "paths": [path], "options": {}}),
    )
    .unwrap()
}
fn data(path: &Path, tool: &str) -> Value {
    execute(&request(path, tool), &crate::ToolContext::default()).unwrap()["data"].clone()
}
fn number(value: &Value, name: &str) -> f64 {
    value[name]
        .as_f64()
        .unwrap_or_else(|| panic!("{name}: {value}"))
}
fn tone(frame: usize, rate: u32, frequency: f64, amplitude: f64, phase: f64) -> f32 {
    (amplitude
        * (2.0 * std::f64::consts::PI * frequency * frame as f64 / rate as f64 + phase).sin())
        as f32
}

#[test]
fn antiphase_stereo_retains_spectrum_and_full_file_energy() {
    let directory = TempDir::new().unwrap();
    let mono = directory.path().join("mono.wav");
    let stereo = directory.path().join("antiphase.wav");
    wav(&mono, 48_000, 1, 96_000, None, |i, _| {
        tone(i, 48_000, 1000.0, 0.25, 0.0)
    });
    wav(&stereo, 48_000, 2, 96_000, None, |i, channel| {
        tone(
            i,
            48_000,
            1000.0,
            if channel == 0 { 0.25 } else { -0.25 },
            0.0,
        )
    });
    let left = data(&mono, "spectrum-viewer");
    let right = data(&stereo, "spectrum-viewer");
    assert_eq!(right["framesAnalyzed"], 96_000);
    assert!((number(&right, "durationSeconds") - 2.0).abs() < 1e-9);
    assert!((number(&left, "rmsDbfs") - number(&right, "rmsDbfs")).abs() < 1e-6);
    assert!((number(&right, "dominantFrequencyHz") - 1000.0).abs() < 6.0);
    assert!(right["points"].as_array().unwrap().len() <= 512);
    let a = left["points"].as_array().unwrap();
    for (mono, stereo) in a.iter().zip(right["points"].as_array().unwrap()) {
        assert!((mono["db"].as_f64().unwrap() - stereo["db"].as_f64().unwrap()).abs() < 1e-6);
        assert_eq!(stereo["channelDb"][0], stereo["channelDb"][1]);
    }
}

#[test]
fn spectrum_includes_late_audio_and_bounds_result_size() {
    let directory = TempDir::new().unwrap();
    let path = directory.path().join("late.wav");
    wav(&path, 48_000, 1, 240_000, None, |i, _| {
        if i < 192_000 {
            0.0
        } else {
            tone(i, 48_000, 6000.0, 0.4, 0.0)
        }
    });
    let mut req = request(&path, "spectrum-viewer");
    req.options = json!({"maxPoints": 32});
    let result = execute(&req, &crate::ToolContext::default()).unwrap();
    assert_eq!(result["data"]["framesAnalyzed"], 240_000);
    assert!(result["data"]["points"].as_array().unwrap().len() <= 32);
    assert!((number(&result["data"], "dominantFrequencyHz") - 6000.0).abs() < 6.0);
    for bad in [json!(0), json!(31), json!(1025), json!(1.5), json!("512")] {
        req.options = json!({"maxPoints": bad});
        assert!(execute(&req, &crate::ToolContext::default()).is_err());
    }
}

#[test]
fn silence_is_undefined_and_never_certifies_provenance() {
    let directory = TempDir::new().unwrap();
    let path = directory.path().join("silence.wav");
    wav(&path, 48_000, 2, 192_000, None, |_, _| 0.0);
    let level = data(&path, "loudness-scanner");
    for field in [
        "integratedLufs",
        "loudnessRangeLu",
        "truePeakDbtp",
        "samplePeakDbfs",
    ] {
        assert!(level[field].is_null(), "{field}: {level}");
    }
    let spectrum = data(&path, "spectrum-viewer");
    assert!(spectrum["points"]
        .as_array()
        .unwrap()
        .iter()
        .all(|point| point["db"].is_null()));
    assert!(spectrum["dominantFrequencyHz"].is_null());
    let lossless = data(&path, "lossless-detector");
    assert_eq!(lossless["assessment"], "inconclusive");
    assert_eq!(lossless["provenanceCertified"], false);
    assert_eq!(lossless["clues"][0]["kind"], "insufficientEvidence");
}

#[test]
fn low_sample_rate_and_narrowband_signal_are_not_fake_lossless_verdicts() {
    let directory = TempDir::new().unwrap();
    for rate in [8000, 48_000] {
        let path = directory.path().join(format!("{rate}.wav"));
        wav(&path, rate, 1, rate as usize * 2, None, |i, _| {
            tone(i, rate, 1000.0, 0.25, 0.0)
        });
        let result = data(&path, "lossless-detector");
        assert_eq!(result["assessment"], "inconclusive");
        assert_eq!(result["confidence"], "low");
        assert_eq!(result["provenanceCertified"], false);
        assert!(result["clues"]
            .as_array()
            .unwrap()
            .iter()
            .all(|c| c["kind"] != "limitedHighFrequencyEnergy"));
    }
}

#[test]
fn calibrated_sine_and_gain_have_standard_loudness() {
    let directory = TempDir::new().unwrap();
    let loud = directory.path().join("minus20dbfs-sine.wav");
    let quiet = directory.path().join("minus26dbfs-sine.wav");
    wav(&loud, 48_000, 1, 240_000, None, |i, _| {
        tone(i, 48_000, 1000.0, 0.1, 0.0)
    });
    wav(&quiet, 48_000, 1, 240_000, None, |i, _| {
        tone(i, 48_000, 1000.0, 0.1 * 10_f64.powf(-6.0 / 20.0), 0.0)
    });
    let a = data(&loud, "loudness-scanner");
    let b = data(&quiet, "loudness-scanner");
    // 1 kHz mono sine: -20 dBFS sample peak, approximately -23 LUFS after K weighting.
    assert!((number(&a, "integratedLufs") + 23.0).abs() < 0.2, "{a}");
    assert!((number(&a, "integratedLufs") - number(&b, "integratedLufs") - 6.0).abs() < 0.15);
    assert!((number(&a, "samplePeakDbfs") + 20.0).abs() < 0.001);
    assert!(number(&a, "loudnessRangeLu") < 0.2);
}

#[test]
fn loudness_range_tracks_level_changes_and_relative_gate_excludes_silence() {
    let directory = TempDir::new().unwrap();
    let varied = directory.path().join("varied.wav");
    let gated = directory.path().join("gated.wav");
    wav(&varied, 48_000, 1, 480_000, None, |i, _| {
        tone(i, 48_000, 1000.0, if i < 240_000 { 0.1 } else { 0.01 }, 0.0)
    });
    let range = data(&varied, "loudness-scanner");
    assert!(
        (number(&range, "loudnessRangeLu") - 20.0).abs() < 0.5,
        "{range}"
    );
    wav(&gated, 48_000, 1, 192_000, None, |i, _| {
        if i < 96_000 {
            tone(i, 48_000, 1000.0, 0.1, 0.0)
        } else {
            0.0
        }
    });
    let gated = data(&gated, "loudness-scanner");
    // A plain RMS of tone+silence would be about -26 LUFS; R128 excludes the quiet tail.
    assert!(
        (number(&gated, "integratedLufs") + 23.0).abs() < 0.6,
        "{gated}"
    );
}

#[test]
fn true_peak_detects_intersample_peak_separately() {
    let directory = TempDir::new().unwrap();
    let path = directory.path().join("intersample.wav");
    wav(&path, 48_000, 1, 48_000, None, |i, _| {
        let fade = (i.min(47_999 - i) as f64 / 256.0).min(1.0);
        tone(i, 48_000, 12_000.0, 0.8 * fade, std::f64::consts::FRAC_PI_4)
    });
    let result = data(&path, "loudness-scanner");
    let difference = number(&result, "truePeakDbtp") - number(&result, "samplePeakDbfs");
    assert!(difference > 2.5 && difference < 3.5, "{result}");
    assert!(result["loudnessRangeLu"].is_null());
}

#[test]
fn very_short_audio_has_peaks_but_no_integrated_or_range_measurement() {
    let directory = TempDir::new().unwrap();
    let path = directory.path().join("short.wav");
    wav(&path, 48_000, 1, 4800, None, |i, _| {
        tone(i, 48_000, 1000.0, 0.25, 0.0)
    });
    let result = data(&path, "loudness-scanner");
    assert!(result["integratedLufs"].is_null());
    assert!(result["loudnessRangeLu"].is_null());
    assert!(result["truePeakDbtp"].is_number());
    assert!(result["samplePeakDbfs"].is_number());
}

#[test]
fn lfe_is_excluded_from_loudness_but_retains_its_peaks() {
    let directory = TempDir::new().unwrap();
    let path = directory.path().join("5point1-lfe.wav");
    let mask = (Channels::FRONT_LEFT
        | Channels::FRONT_RIGHT
        | Channels::FRONT_CENTRE
        | Channels::LFE1
        | Channels::REAR_LEFT
        | Channels::REAR_RIGHT)
        .bits();
    wav(&path, 48_000, 6, 192_000, Some(mask), |i, channel| {
        if channel == 3 {
            tone(i, 48_000, 100.0, 0.5, 0.0)
        } else {
            0.0
        }
    });
    let result = data(&path, "loudness-scanner");
    assert!(result["integratedLufs"].is_null(), "{result}");
    assert!(result["loudnessRangeLu"].is_null(), "{result}");
    assert!((number(&result, "samplePeakDbfs") + 6.0206).abs() < 0.001);
    assert!(result["channelMeasurements"][3]["truePeakDbtp"].is_number());
    let map = loudness_channel_map(
        Channels::FRONT_LEFT | Channels::FRONT_RIGHT | Channels::SIDE_LEFT | Channels::SIDE_RIGHT,
    )
    .unwrap();
    assert_eq!(
        map,
        [
            Channel::Left,
            Channel::Right,
            Channel::Mp090,
            Channel::Mm090
        ]
    );
    assert!(loudness_channel_map(Channels::TOP_CENTRE).is_err());
}

#[test]
fn conventional_surround_channels_receive_bs1770_weight() {
    let directory = TempDir::new().unwrap();
    let front = directory.path().join("quad-front.wav");
    let surround = directory.path().join("quad-surround.wav");
    let mask =
        (Channels::FRONT_LEFT | Channels::FRONT_RIGHT | Channels::REAR_LEFT | Channels::REAR_RIGHT)
            .bits();
    wav(&front, 48_000, 4, 96_000, Some(mask), |i, channel| {
        if channel == 0 {
            tone(i, 48_000, 1000.0, 0.1, 0.0)
        } else {
            0.0
        }
    });
    wav(&surround, 48_000, 4, 96_000, Some(mask), |i, channel| {
        if channel == 2 {
            tone(i, 48_000, 1000.0, 0.1, 0.0)
        } else {
            0.0
        }
    });
    let a = data(&front, "loudness-scanner");
    let b = data(&surround, "loudness-scanner");
    assert!(
        (number(&b, "integratedLufs") - number(&a, "integratedLufs") - 10.0 * 1.41_f64.log10())
            .abs()
            < 0.15
    );
}

#[test]
fn peak_filter_tail_is_measured_without_extending_duration() {
    let directory = TempDir::new().unwrap();
    let path = directory.path().join("last-two.wav");
    wav(&path, 48_000, 1, 4800, None, |i, _| {
        if i >= 4798 {
            0.8
        } else {
            0.0
        }
    });
    let result = data(&path, "loudness-scanner");
    assert_eq!(result["framesAnalyzed"], 4800);
    assert_eq!(result["durationSeconds"], 0.1);
    assert!(
        number(&result, "truePeakDbtp") > number(&result, "samplePeakDbfs") + 0.5,
        "{result}"
    );
    assert!(result["integratedLufs"].is_null());
}

#[test]
fn cancellation_and_corrupt_inputs_never_return_partial_success() {
    let directory = TempDir::new().unwrap();
    let path = directory.path().join("cancel.wav");
    wav(&path, 48_000, 1, 96_000, None, |i, _| {
        tone(i, 48_000, 1000.0, 0.25, 0.0)
    });
    let cancelled = Arc::new(AtomicBool::new(true));
    let context = crate::ToolContext::new(cancelled.clone(), |_, _| {});
    assert_eq!(
        execute(&request(&path, "spectrum-viewer"), &context).unwrap_err(),
        "cancelled"
    );
    cancelled.store(false, Ordering::Release);
    let received = Arc::new(Mutex::new(Vec::new()));
    let received_copy = received.clone();
    let cancelled_copy = cancelled.clone();
    let context = crate::ToolContext::new(cancelled, move |fraction, _| {
        received_copy.lock().unwrap().push(fraction);
        if fraction.is_some_and(|f| f > 0.0) {
            cancelled_copy.store(true, Ordering::Release);
        }
    });
    assert_eq!(
        execute(&request(&path, "loudness-scanner"), &context).unwrap_err(),
        "cancelled"
    );
    assert!(received.lock().unwrap().iter().flatten().all(|f| *f < 1.0));
    let broken = directory.path().join("broken.wav");
    fs::write(&broken, b"not audio").unwrap();
    assert!(execute(
        &request(&broken, "spectrum-viewer"),
        &crate::ToolContext::default()
    )
    .is_err());
    let mut bytes = fs::read(&path).unwrap();
    bytes.truncate(bytes.len() / 2);
    fs::write(&broken, bytes).unwrap();
    assert!(execute(
        &request(&broken, "spectrum-viewer"),
        &crate::ToolContext::default()
    )
    .is_err());
}

#[test]
fn malformed_rates_channels_and_samples_are_rejected() {
    let directory = TempDir::new().unwrap();
    let path = directory.path().join("malformed.wav");
    wav(&path, 48_000, 1, 1024, None, |_, _| f32::NAN);
    assert!(execute(
        &request(&path, "loudness-scanner"),
        &crate::ToolContext::default()
    )
    .is_err());
    wav(&path, 4_000_000_000, 1, 1024, None, |_, _| 0.0);
    assert!(execute(
        &request(&path, "spectrum-viewer"),
        &crate::ToolContext::default()
    )
    .is_err());
    wav(&path, 48_000, 9, 1024, Some(0x1ff), |_, _| 0.0);
    assert!(execute(
        &request(&path, "spectrum-viewer"),
        &crate::ToolContext::default()
    )
    .is_err());
    wav(
        &path,
        48_000,
        1,
        1024,
        Some(Channels::TOP_CENTRE.bits()),
        |_, _| 0.1,
    );
    assert!(execute(
        &request(&path, "loudness-scanner"),
        &crate::ToolContext::default()
    )
    .is_err());
}

#[test]
fn progress_is_measured_monotonic_and_finishes_after_full_analysis() {
    let directory = TempDir::new().unwrap();
    let path = directory.path().join("progress.wav");
    wav(&path, 48_000, 1, 96_000, None, |i, _| {
        tone(i, 48_000, 1000.0, 0.25, 0.0)
    });
    let reports = Arc::new(Mutex::new(Vec::new()));
    let copy = reports.clone();
    let context = crate::ToolContext::new(Arc::new(AtomicBool::new(false)), move |p, _| {
        copy.lock().unwrap().push(p);
    });
    execute(&request(&path, "spectrum-viewer"), &context).unwrap();
    let values: Vec<f64> = reports.lock().unwrap().iter().copied().flatten().collect();
    assert!(values.len() > 2);
    assert!(values.windows(2).all(|p| p[1] >= p[0]));
    assert_eq!(values.last().copied(), Some(1.0));
    assert!(values[..values.len() - 1].iter().all(|p| *p < 1.0));
}
