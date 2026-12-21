//! Stateless local music tools. No player, account or network ownership.
use serde::Deserialize;
use serde_json::{json, Value};
use std::{
    fs::{self, File, OpenOptions},
    io::{Read, Write},
    path::{Path, PathBuf},
    sync::{
        atomic::{AtomicBool, Ordering},
        Arc, Mutex,
    },
};

pub mod audio;
pub mod converter;
pub mod cue;
pub mod filename;
pub mod lyrics;
pub mod metadata;

pub const MAX_REQUEST_BYTES: usize = 8 * 1024 * 1024;
pub const MAX_TEXT_BYTES: u64 = 8 * 1024 * 1024;
fn default_version() -> u32 {
    1
}
fn default_operation() -> String {
    "run".into()
}
fn default_options() -> Value {
    json!({})
}

#[derive(Debug, Deserialize)]
#[serde(rename_all = "camelCase", deny_unknown_fields)]
pub struct ToolRequest {
    #[serde(default = "default_version")]
    pub version: u32,
    pub id: String,
    pub tool: String,
    #[serde(default = "default_operation")]
    pub operation: String,
    #[serde(default)]
    pub paths: Vec<String>,
    #[serde(default)]
    pub text: Option<String>,
    #[serde(default = "default_options")]
    pub options: Value,
    #[serde(default)]
    pub output_path: Option<String>,
}

type ProgressReporter = dyn Fn(Option<f64>, &str) + Send + Sync;

pub struct ToolContext {
    pub cancelled: Arc<AtomicBool>,
    reporter: Arc<ProgressReporter>,
    completed: Mutex<Vec<Value>>,
}
impl Default for ToolContext {
    fn default() -> Self {
        Self::new(Arc::new(AtomicBool::new(false)), |_, _| {})
    }
}
impl ToolContext {
    pub fn new(
        cancelled: Arc<AtomicBool>,
        reporter: impl Fn(Option<f64>, &str) + Send + Sync + 'static,
    ) -> Self {
        Self {
            cancelled,
            reporter: Arc::new(reporter),
            completed: Mutex::new(Vec::new()),
        }
    }
    pub fn check_cancelled(&self) -> Result<(), String> {
        if self.cancelled.load(Ordering::Acquire) {
            Err("cancelled".into())
        } else {
            Ok(())
        }
    }
    pub fn progress(&self, fraction: Option<f64>, phase: &str) {
        (self.reporter)(
            fraction
                .filter(|x| x.is_finite())
                .map(|x| x.clamp(0.0, 1.0)),
            phase,
        );
    }
    pub fn record_completed(&self, source: &Path, destination: &Path) {
        if let Ok(mut items) = self.completed.lock() {
            items.push(json!({"source":source,"target":destination}));
        }
    }
    pub fn completed_items(&self) -> Vec<Value> {
        self.completed.lock().map(|v| v.clone()).unwrap_or_default()
    }
}

pub fn local_path(raw: &str) -> Result<PathBuf, String> {
    #[cfg(windows)]
    let raw = if raw.starts_with("\\\\?\\")
        && raw.as_bytes().get(4).is_some_and(u8::is_ascii_alphabetic)
        && raw.as_bytes().get(5) == Some(&b':')
        && raw.as_bytes().get(6) == Some(&b'\\')
    {
        &raw[4..]
    } else {
        raw
    };
    let path = Path::new(raw);
    if !path.is_absolute()
        || raw.contains('\0')
        || raw.starts_with("\\\\")
        || raw.starts_with("//")
        || raw.contains("://")
    {
        return Err("Choose an absolute local file path.".into());
    }
    #[cfg(windows)]
    if raw.get(2..).is_some_and(|s| s.contains(':')) {
        return Err("Alternate data streams are not supported.".into());
    }
    Ok(path.to_path_buf())
}
pub fn read_text(request: &ToolRequest) -> Result<String, String> {
    let bytes = if let Some(text) = &request.text {
        if text.len() as u64 > MAX_TEXT_BYTES {
            return Err("Lyrics text exceeds 8 MiB.".into());
        }
        return Ok(text.trim_start_matches('\u{feff}').to_string());
    } else {
        if request.paths.len() != 1 {
            return Err("Choose one text file.".into());
        }
        let path = local_path(&request.paths[0])?;
        let file = File::open(path).map_err(|e| e.to_string())?;
        if !file.metadata().map_err(|e| e.to_string())?.is_file() {
            return Err("Input must be a regular file.".into());
        }
        let mut bytes = Vec::new();
        file.take(MAX_TEXT_BYTES + 1)
            .read_to_end(&mut bytes)
            .map_err(|e| e.to_string())?;
        if bytes.len() as u64 > MAX_TEXT_BYTES {
            return Err("Text file exceeds 8 MiB.".into());
        }
        bytes
    };
    if bytes.starts_with(&[0xff, 0xfe]) || bytes.starts_with(&[0xfe, 0xff]) {
        let encoding = if bytes[0] == 0xff {
            encoding_rs::UTF_16LE
        } else {
            encoding_rs::UTF_16BE
        };
        let (decoded, errors) = encoding.decode_without_bom_handling(&bytes[2..]);
        if errors {
            return Err("Invalid UTF-16 text.".into());
        }
        Ok(decoded.into_owned())
    } else {
        let offset = if bytes.starts_with(&[0xef, 0xbb, 0xbf]) {
            3
        } else {
            0
        };
        String::from_utf8(bytes[offset..].to_vec())
            .map_err(|_| "Use UTF-8 or UTF-16 with a BOM.".into())
    }
}

/// A same-directory temporary export. Publication atomically refuses overwrite.
pub struct NewOutput {
    pub temporary: PathBuf,
    pub destination: PathBuf,
}
impl NewOutput {
    pub fn new(destination: &Path) -> Result<Self, String> {
        let destination = local_path(&destination.to_string_lossy())?;
        let parent = destination
            .parent()
            .ok_or("Output has no parent directory.")?;
        if !parent.is_dir() || destination.exists() {
            return Err("Choose a new output file in an existing folder.".into());
        }
        let temporary = parent.join(format!(".ofplayer-{}.partial", uuid::Uuid::new_v4()));
        OpenOptions::new()
            .write(true)
            .create_new(true)
            .open(&temporary)
            .map_err(|e| e.to_string())?;
        Ok(Self {
            temporary,
            destination,
        })
    }
    pub fn publish(self, context: &ToolContext) -> Result<PathBuf, String> {
        context.check_cancelled()?;
        OpenOptions::new()
            .write(true)
            .open(&self.temporary)
            .and_then(|f| f.sync_all())
            .map_err(|e| e.to_string())?;
        #[cfg(windows)]
        {
            use std::os::windows::ffi::OsStrExt;
            #[link(name = "kernel32")]
            extern "system" {
                fn MoveFileExW(existing: *const u16, new: *const u16, flags: u32) -> i32;
            }
            let source: Vec<u16> = self
                .temporary
                .as_os_str()
                .encode_wide()
                .chain(Some(0))
                .collect();
            let target: Vec<u16> = self
                .destination
                .as_os_str()
                .encode_wide()
                .chain(Some(0))
                .collect();
            // MOVEFILE_WRITE_THROUGH, deliberately without MOVEFILE_REPLACE_EXISTING.
            if unsafe { MoveFileExW(source.as_ptr(), target.as_ptr(), 8) } == 0 {
                return Err(format!(
                    "Cannot publish output without overwriting: {}",
                    std::io::Error::last_os_error()
                ));
            }
        }
        #[cfg(not(windows))]
        fs::hard_link(&self.temporary, &self.destination)
            .map_err(|e| format!("Cannot publish output without overwriting: {e}"))?;
        Ok(self.destination.clone())
    }
}
impl Drop for NewOutput {
    fn drop(&mut self) {
        let _ = fs::remove_file(&self.temporary);
    }
}
pub fn write_new_output(path: &Path, bytes: &[u8], context: &ToolContext) -> Result<(), String> {
    context.check_cancelled()?;
    let output = NewOutput::new(path)?;
    let mut file = OpenOptions::new()
        .write(true)
        .truncate(true)
        .open(&output.temporary)
        .map_err(|e| e.to_string())?;
    file.write_all(bytes)
        .and_then(|_| file.sync_all())
        .map_err(|e| e.to_string())?;
    drop(file);
    output
        .publish(context)
        .map(|saved| context.record_completed(path, &saved))
}

pub fn validate_request(request: &ToolRequest) -> Result<(), String> {
    if request.version != 1
        || request.id.is_empty()
        || request.id.len() > 128
        || !request.options.is_object()
        || request.paths.len() > 1000
    {
        return Err("Invalid music tools request.".into());
    }
    for path in &request.paths {
        local_path(path)?;
    }
    if let Some(path) = &request.output_path {
        local_path(path)?;
    }
    Ok(())
}
pub fn execute(request: &ToolRequest, context: &ToolContext) -> Result<Value, String> {
    validate_request(request)?;
    context.check_cancelled()?;
    match request.tool.as_str() {
        "capabilities" => Ok(converter::capabilities()),
        "lrc-offset" | "lrc-validator" | "lrc-to-srt" | "srt-to-lrc" => {
            lyrics::execute(request, context)
        }
        "audio-metadata-viewer" => metadata::execute(request, context),
        "filename-normalizer" => filename::execute(request, context),
        "spectrum-viewer" | "lossless-detector" | "loudness-scanner" => {
            audio::execute(request, context)
        }
        "cue-splitter" if request.operation == "preview" => cue::execute(request, context),
        "cue-splitter" | "audio-converter" => converter::execute(request, context),
        _ => Err("Unknown music tool.".into()),
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn output_never_overwrites_and_cancellation_cleans_temporary() {
        let directory = tempfile::tempdir().unwrap();
        let file = directory.path().join("result.txt");
        write_new_output(&file, b"original", &ToolContext::default()).unwrap();
        assert!(write_new_output(&file, b"overwrite", &ToolContext::default()).is_err());
        assert_eq!(fs::read(&file).unwrap(), b"original");
        let output = NewOutput::new(&directory.path().join("cancel.txt")).unwrap();
        let temporary = output.temporary.clone();
        let ctx = ToolContext::default();
        ctx.cancelled.store(true, Ordering::Release);
        assert!(output.publish(&ctx).is_err());
        assert!(!temporary.exists());
    }
    #[test]
    fn rejects_network_and_relative_paths() {
        for p in [
            "https://example.org/a.wav",
            "../music.wav",
            "\\\\server\\music.wav",
        ] {
            assert!(local_path(p).is_err());
        }
    }
}
