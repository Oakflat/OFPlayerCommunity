use crate::{cue, local_path, read_text, NewOutput, ToolContext, ToolRequest};
use serde_json::{json, Value};
use std::{
    fs,
    io::{BufRead, BufReader},
    path::{Path, PathBuf},
    process::{Command, Stdio},
    sync::mpsc,
    time::{Duration, Instant},
};

const TOOLS: &[&str] = &[
    "lrc-offset",
    "lrc-validator",
    "lrc-to-srt",
    "srt-to-lrc",
    "audio-metadata-viewer",
    "filename-normalizer",
    "spectrum-viewer",
    "lossless-detector",
    "loudness-scanner",
    "cue-splitter",
    "audio-converter",
];
const FORMATS: &[&str] = &["wav", "flac", "mp3", "m4a", "opus", "ogg"];
fn encoder() -> Result<PathBuf, String> {
    let executable = std::env::current_exe().map_err(|e| e.to_string())?;
    let path = executable
        .parent()
        .ok_or("Worker location unavailable.")?
        .join("encoder/ffmpeg.exe");
    // Release-time validation supplies exact provenance. Runtime does not hash-lock
    // the LGPL component; a user's compatible replacement remains possible.
    if !path.is_file() {
        return Err("The local audio encoder is not installed. Install the complete OFPlayer music tools package.".into());
    }
    Ok(path)
}
pub fn capabilities() -> Value {
    let encoder = encoder();
    json!({"summary":"Local music tools", "data":{"tools":TOOLS,"encoder":{"available":encoder.is_ok(),"formats":if encoder.is_ok(){FORMATS}else{&[]},"reason":encoder.err()}},"outputs":[],"warnings":[]})
}

fn codec_args(format: &str, bitrate: u64) -> Result<Vec<String>, String> {
    let (codec, muxer) = match format {
        "wav" => ("pcm_s24le", "wav"),
        "flac" => ("flac", "flac"),
        "mp3" => ("libmp3lame", "mp3"),
        "m4a" => ("aac", "ipod"),
        "opus" => ("libopus", "opus"),
        "ogg" => ("libvorbis", "ogg"),
        _ => return Err("Choose WAV, FLAC, MP3, M4A, Opus or Ogg.".into()),
    };
    let mut args = vec!["-c:a".into(), codec.into(), "-f".into(), muxer.into()];
    if !matches!(format, "wav" | "flac") {
        if !(32..=320).contains(&bitrate) {
            return Err("Bitrate must be between 32 and 320 kbps.".into());
        }
        args.extend(["-b:a".into(), format!("{bitrate}k")]);
    }
    Ok(args)
}
fn output_name(raw: &str) -> String {
    let text: String = raw
        .chars()
        .map(|c| {
            if c.is_control() || "<>:\"/\\|?*".contains(c) {
                '_'
            } else {
                c
            }
        })
        .take(160)
        .collect();
    let text = text.trim().trim_end_matches([' ', '.']);
    let base = text.split('.').next().unwrap_or("").to_ascii_uppercase();
    if text.is_empty() {
        "audio".into()
    } else if matches!(base.as_str(), "CON" | "PRN" | "AUX" | "NUL")
        || (base.len() == 4
            && (base.starts_with("COM") || base.starts_with("LPT"))
            && base.as_bytes()[3].is_ascii_digit())
    {
        format!("_{text}")
    } else {
        text.to_string()
    }
}
fn validate_input(path: &Path) -> Result<PathBuf, String> {
    let canonical = fs::canonicalize(path).map_err(|e| e.to_string())?;
    if !canonical.is_file() {
        return Err("Input is not a regular file.".into());
    }
    // canonicalize on Windows produces the ordinary extended drive prefix.
    let rendered = canonical.to_string_lossy();
    if rendered.starts_with("\\\\?\\UNC\\") || rendered.starts_with("//") {
        return Err("Network inputs are not supported.".into());
    }
    let extension = path
        .extension()
        .and_then(|e| e.to_str())
        .unwrap_or("")
        .to_ascii_lowercase();
    if ![
        "wav", "wave", "flac", "mp3", "m4a", "m4b", "aac", "opus", "ogg", "oga", "aif", "aiff",
        "wma", "alac", "ape", "wv",
    ]
    .contains(&extension.as_str())
    {
        return Err("Unsupported local audio file type.".into());
    }
    Ok(path.to_path_buf())
}

struct TrackJob {
    source: PathBuf,
    destination: PathBuf,
    start: Option<u64>,
    end: Option<u64>,
    title: Option<String>,
    artist: Option<String>,
    number: Option<u32>,
}

fn transcode(
    program: &Path,
    job: &TrackJob,
    format: &str,
    bitrate: u64,
    context: &ToolContext,
) -> Result<String, String> {
    context.check_cancelled()?;
    validate_input(&job.source)?;
    let args = codec_args(format, bitrate)?;
    let output = NewOutput::new(&job.destination)?;
    let mut command = Command::new(program);
    command
        .args([
            "-nostdin",
            "-hide_banner",
            "-loglevel",
            "error",
            "-xerror",
            "-abort_on",
            "empty_output_stream",
            "-protocol_whitelist",
            "file,pipe",
            "-threads",
            "2",
            "-i",
        ])
        .arg(&job.source);
    if let Some(start) = job.start {
        command.args(["-ss", &format!("{:.9}", start as f64 / 75.0)]);
    }
    if let (Some(start), Some(end)) = (job.start, job.end) {
        if end <= start {
            return Err("CUE track has no positive duration.".into());
        }
        command.args(["-t", &format!("{:.9}", (end - start) as f64 / 75.0)]);
    }
    command.args([
        "-map",
        "0:a:0",
        "-vn",
        "-sn",
        "-dn",
        "-map_metadata",
        "0",
        "-threads",
        "2",
    ]);
    if let Some(title) = &job.title {
        command.arg("-metadata").arg(format!("title={title}"));
    }
    if let Some(artist) = &job.artist {
        command.arg("-metadata").arg(format!("artist={artist}"));
    }
    if let Some(number) = job.number {
        command.arg("-metadata").arg(format!("track={number}"));
    }
    command
        .args(args)
        .args(["-progress", "pipe:1", "-y"])
        .arg(&output.temporary)
        .stdin(Stdio::null())
        .stdout(Stdio::piped())
        .stderr(Stdio::piped());
    #[cfg(windows)]
    {
        use std::os::windows::process::CommandExt;
        command.creation_flags(0x08000000);
    }
    let mut child = command
        .spawn()
        .map_err(|e| format!("Cannot start local audio encoder: {e}"))?;
    let (sender, receiver) = mpsc::sync_channel::<()>(4);
    let stdout = child.stdout.take().ok_or("Encoder output unavailable.")?;
    let progress = std::thread::spawn(move || {
        for line in BufReader::new(stdout).lines() {
            if line.is_err() {
                break;
            }
            let _ = sender.try_send(());
        }
    });
    let stderr = child
        .stderr
        .take()
        .ok_or("Encoder diagnostics unavailable.")?;
    let diagnostics = std::thread::spawn(move || {
        use std::io::Read;
        let mut reader = stderr;
        let mut retained = Vec::new();
        let mut buffer = [0u8; 4096];
        loop {
            match reader.read(&mut buffer) {
                Ok(0) | Err(_) => break,
                Ok(n) => {
                    let keep = n.min(16_384usize.saturating_sub(retained.len()));
                    retained.extend_from_slice(&buffer[..keep]);
                }
            }
        }
        String::from_utf8_lossy(&retained).into_owned()
    });
    let started = Instant::now();
    let status = loop {
        if context.check_cancelled().is_err() || started.elapsed() > Duration::from_secs(6 * 3600) {
            let _ = child.kill();
            let _ = child.wait();
            let _ = progress.join();
            let _ = diagnostics.join();
            context.check_cancelled()?;
            return Err("Audio conversion exceeded six hours.".into());
        }
        match child.try_wait() {
            Ok(Some(status)) => break status,
            Ok(None) => {}
            Err(e) => {
                let _ = child.kill();
                let _ = child.wait();
                let _ = progress.join();
                let _ = diagnostics.join();
                return Err(e.to_string());
            }
        }
        let _ = receiver.recv_timeout(Duration::from_millis(100));
    };
    let _ = progress.join();
    let diagnostic = diagnostics.join().unwrap_or_default();
    if !status.success() {
        return Err(format!("Audio encoder failed: {}", diagnostic.trim()));
    }
    if fs::metadata(&output.temporary)
        .map_err(|e| e.to_string())?
        .len()
        == 0
    {
        return Err("Encoder produced an empty file.".into());
    }
    let destination = output.publish(context)?;
    context.record_completed(&job.source, &destination);
    Ok(destination.to_string_lossy().into_owned())
}

pub fn execute(request: &ToolRequest, context: &ToolContext) -> Result<Value, String> {
    if request.operation != "run" {
        return Err("Unsupported conversion operation.".into());
    }
    if request.paths.is_empty() {
        return Err("Choose an audio file or CUE sheet.".into());
    }
    let program = encoder()?;
    let format = request.options["format"].as_str().unwrap_or("flac");
    let bitrate = request.options["bitrateKbps"].as_u64().unwrap_or(192);
    codec_args(format, bitrate)?;
    let directory = local_path(
        request
            .output_path
            .as_deref()
            .ok_or("Choose an output folder.")?,
    )?;
    if !directory.is_dir() {
        return Err("Output folder does not exist.".into());
    }
    let mut warnings = Vec::new();
    let jobs: Vec<TrackJob> = if request.tool == "cue-splitter" {
        if request.paths.len() != 1 {
            return Err("Choose one CUE sheet.".into());
        }
        let sheet = cue::parse_cue(
            &read_text(request)?,
            &local_path(&request.paths[0])?,
            context,
        )?;
        warnings.extend(sheet.warnings);
        sheet
            .tracks
            .into_iter()
            .map(|track| {
                let title = track
                    .title
                    .unwrap_or_else(|| format!("Track {:02}", track.number));
                TrackJob {
                    source: track.source_path,
                    destination: directory.join(format!(
                        "{:02} - {}.{format}",
                        track.number,
                        output_name(&title)
                    )),
                    start: Some(track.start_frames),
                    end: track.end_frames,
                    title: Some(title),
                    artist: track.performer.or_else(|| sheet.performer.clone()),
                    number: Some(track.number),
                }
            })
            .collect()
    } else {
        request
            .paths
            .iter()
            .map(|path| {
                let source = local_path(path)?;
                let stem = source
                    .file_stem()
                    .and_then(|s| s.to_str())
                    .ok_or("Invalid input filename.")?;
                let destination = directory.join(format!("{}.{format}", output_name(stem)));
                Ok(TrackJob {
                    source,
                    destination,
                    start: None,
                    end: None,
                    title: None,
                    artist: None,
                    number: None,
                })
            })
            .collect::<Result<Vec<_>, String>>()?
    };
    let mut results = Vec::new();
    let mut outputs = Vec::new();
    for (index, job) in jobs.iter().enumerate() {
        context.check_cancelled()?;
        context.progress(
            Some(index as f64 / jobs.len().max(1) as f64),
            "Converting audio",
        );
        match transcode(&program, job, format, bitrate, context) {
            Ok(path) => {
                outputs.push(path.clone());
                results.push(
                    json!({"source":job.source,"target":path,"status":"succeeded","error":null}),
                );
            }
            Err(error) => {
                context.check_cancelled()?;
                results.push(json!({"source":job.source,"target":job.destination,"status":"failed","error":error}));
            }
        }
    }
    context.progress(Some(1.0), "Finished");
    let failed = results.len() - outputs.len();
    if failed > 0 {
        warnings.push(format!(
            "{failed} file(s) could not be exported; inspect each result."
        ));
    }
    Ok(
        json!({"summary":format!("{} exported, {failed} failed",outputs.len()),"data":{"entries":results,"successCount":outputs.len(),"failureCount":failed,"format":format},"outputs":outputs,"warnings":warnings}),
    )
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn codec_and_output_arguments_are_not_arbitrary() {
        assert!(codec_args("-y https://example.com", 192).is_err());
        assert!(codec_args("mp3", 1).is_err());
        assert_eq!(output_name("CON"), "_CON");
        assert_eq!(output_name("a/../../b:*"), "a_.._.._b__");
        assert!(!output_name("../bad").contains('/'));
    }
}
