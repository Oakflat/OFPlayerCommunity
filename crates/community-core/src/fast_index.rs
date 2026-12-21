//! Parallel preparation of native-file imports, before the SQLite write transaction.
use crate::artwork_store::{self, StoredTrackArtwork};
use crate::file_tracking::{self, Fingerprint};
use crate::metadata::{self, ParsedAudioMetadata};
use crate::storage::{
    self, PrepareTrackImportsDiagnostics, PrepareTrackImportsProgress, PrepareTrackImportsRequest,
    PreparedTrackImport, SkippedTrackImport,
};
use ring::digest::{self, Context, SHA256};
use serde_json::Value;
use std::collections::{HashMap, HashSet};
use std::fs::{self, File, Metadata};
use std::io::{self, BufReader, Cursor, Read, Seek};
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicBool, AtomicUsize, Ordering};
use std::sync::{mpsc, Arc, Mutex};
use std::time::{Duration, Instant, SystemTime, UNIX_EPOCH};

const MAX_BUFFERED_BYTES: u64 = 32 * 1024 * 1024;
const PROGRESS_INTERVAL: Duration = Duration::from_millis(30);
pub type ScanStats = HashMap<String, ScannedStat>;

#[derive(Clone, Debug)]
pub struct ScannedStat {
    pub(crate) canonical_path: Option<String>,
    pub(crate) stamp: Option<(i64, String)>,
}

pub(crate) fn scan_key(path: &str) -> String {
    crate::desktop_state::normalize_playlist_import_path(path)
}

pub(crate) struct FileIndex {
    pub(crate) fingerprint: Option<Fingerprint>,
}

pub struct PreparedBatch {
    pub tracks: Vec<Value>,
    pub(crate) files: HashMap<String, FileIndex>,
    pub(crate) artwork: HashMap<String, Arc<RawTrackArtwork>>,
    pub(crate) artwork_directory: Option<PathBuf>,
    pub skipped_files: Vec<SkippedTrackImport>,
    pub diagnostics: PrepareTrackImportsDiagnostics,
}

impl PreparedBatch {
    pub(crate) fn describe_artwork(
        &self,
        tracks: &mut [Value],
    ) -> Result<HashMap<String, StoredTrackArtwork>, String> {
        let mut directory = self.artwork_directory.clone();
        let mut stored = HashMap::new();
        for track in tracks {
            let Some(id) = track["id"].as_str() else {
                continue;
            };
            let Some(raw) = self.artwork.get(id) else {
                continue;
            };
            if directory.is_none() {
                directory = Some(artwork_store::track_artwork_asset_path()?);
            }
            let descriptor = artwork_store::describe_raw_artwork(
                directory.as_deref().expect("artwork directory resolved"),
                &raw.mime_type,
                &raw.content_hash,
                raw.bytes.len(),
            );
            stored.insert(id.to_owned(), descriptor.clone());
            track["artwork"] = Value::String(descriptor.artwork_path);
        }
        Ok(stored)
    }

    pub(crate) fn write_artwork(
        &self,
        stored: &HashMap<String, StoredTrackArtwork>,
    ) -> Result<(), String> {
        let mut written = HashSet::new();
        for (id, descriptor) in stored {
            if written.insert(&descriptor.artwork_path) {
                artwork_store::write_raw_artwork(
                    &descriptor.artwork_path,
                    &self.artwork[id].bytes,
                )?;
            }
        }
        Ok(())
    }
}

pub(crate) struct RawTrackArtwork {
    mime_type: String,
    pub(crate) content_hash: String,
    pub(crate) bytes: Vec<u8>,
}

#[derive(Default)]
pub struct ArtworkBatch {
    directory: Option<PathBuf>,
    by_content: Mutex<HashMap<(String, usize), Arc<RawTrackArtwork>>>,
}

impl ArtworkBatch {
    pub(crate) fn stage(&self, mime_type: &str, bytes: &[u8]) -> Arc<RawTrackArtwork> {
        let content_hash = artwork_store::fnv1a64_hex(bytes);
        let mut covers = self.by_content.lock().expect("artwork batch lock poisoned");
        Arc::clone(
            covers
                .entry((content_hash.clone(), bytes.len()))
                .or_insert_with(|| {
                    Arc::new(RawTrackArtwork {
                        mime_type: mime_type.to_owned(),
                        content_hash,
                        bytes: bytes.to_vec(),
                    })
                }),
        )
    }
}

pub(crate) fn parallel_map<T: Sync, S: Default, R: Send>(
    input: &[T],
    cancel: &AtomicBool,
    work: impl Fn(&mut S, usize, &T) -> R + Sync,
    mut progress: impl FnMut(usize, usize, &R),
) -> Vec<R> {
    if input.is_empty() || cancel.load(Ordering::Relaxed) {
        return Vec::new();
    }
    let workers = std::thread::available_parallelism()
        .map(|n| n.get())
        .unwrap_or(4)
        .clamp(4, 16);
    let next = AtomicUsize::new(0);
    let (sender, receiver) = mpsc::channel();
    let total = input.len();
    let mut ordered: Vec<Option<R>> = std::iter::repeat_with(|| None).take(total).collect();
    std::thread::scope(|scope| {
        for _ in 0..workers.min(total) {
            let sender = sender.clone();
            let (next, work) = (&next, &work);
            scope.spawn(move || {
                let mut scratch = S::default();
                while !cancel.load(Ordering::Relaxed) {
                    let index = next.fetch_add(1, Ordering::Relaxed);
                    let Some(item) = input.get(index) else { break };
                    if sender
                        .send((index, work(&mut scratch, index, item)))
                        .is_err()
                    {
                        break;
                    }
                }
            });
        }
        drop(sender);
        let mut last = Instant::now();
        let mut final_index = 0;
        let mut processed = 0;
        let mut emitted = 0;
        for (index, result) in receiver {
            processed += 1;
            final_index = index;
            if total > 32 && (last.elapsed() >= PROGRESS_INTERVAL || processed == total) {
                progress(processed, total, &result);
                last = Instant::now();
                emitted = processed;
            }
            ordered[index] = Some(result);
        }
        if total <= 32 {
            for (index, item) in ordered.iter().flatten().enumerate() {
                progress(index + 1, total, item);
            }
        } else if emitted != processed {
            if let Some(item) = &ordered[final_index] {
                progress(processed, total, item);
            }
        }
    });
    ordered.into_iter().flatten().collect()
}

struct PreparedFile {
    track: PreparedTrackImport,
    index: FileIndex,
    artwork: Option<Arc<RawTrackArtwork>>,
    fallback: bool,
}

pub fn prepare(
    request: PrepareTrackImportsRequest,
    artwork: &ArtworkBatch,
    cancel: &AtomicBool,
    mut progress: impl FnMut(PrepareTrackImportsProgress),
) -> Result<PreparedBatch, String> {
    let files = parallel_map(
        &request.files,
        cancel,
        |buffer: &mut Vec<u8>, index, input| {
            let source = &input.source_path;
            let original = input
                .original_path
                .as_deref()
                .filter(|v| !v.trim().is_empty())
                .unwrap_or(source);
            let resolved = storage::resolve_indexed_file(source, input.file_name.clone());
            let indexed = match resolved {
                Ok(indexed) => indexed,
                Err(_) => {
                    let name = input
                        .file_name
                        .clone()
                        .or_else(|| {
                            Path::new(source)
                                .file_name()
                                .map(|name| name.to_string_lossy().into_owned())
                        })
                        .unwrap_or_else(|| "音频文件".into());
                    return (name, Ok(Err("文件不可读取")));
                }
            };
            let name = indexed.file_name.clone();
            let result = prepare_file(
                buffer,
                &request.library_id,
                index,
                original,
                indexed,
                artwork,
                cancel,
            );
            (name, result)
        },
        |processed, total, (name, _)| {
            progress(PrepareTrackImportsProgress {
                processed,
                total,
                current_file: name.clone(),
            })
        },
    );
    let mut batch = PreparedBatch {
        tracks: Vec::with_capacity(files.len()),
        files: HashMap::new(),
        artwork: HashMap::new(),
        artwork_directory: artwork.directory.clone(),
        skipped_files: Vec::new(),
        diagnostics: PrepareTrackImportsDiagnostics::default(),
    };
    for (file_name, result) in files {
        match result? {
            Ok(file) => {
                batch.diagnostics.metadata_fallback_count += usize::from(file.fallback);
                batch
                    .files
                    .insert(file.track.source.path.clone(), file.index);
                if let Some(artwork) = file.artwork {
                    batch.artwork.insert(file.track.id.clone(), artwork);
                }
                batch
                    .tracks
                    .push(serde_json::to_value(file.track).map_err(|e| e.to_string())?);
            }
            Err(reason) => {
                batch.diagnostics.skipped_count += 1;
                if batch.skipped_files.len() < 20 {
                    batch.skipped_files.push(SkippedTrackImport {
                        file_name,
                        reason: reason.into(),
                    });
                }
            }
        }
    }
    Ok(batch)
}

const UNREADABLE: &str = "文件不可读取";
const UNPLAYABLE: &str = "格式或音频编码无法播放";
const BAD_METADATA: &str = "音频文件损坏或格式不受支持";

fn prepare_file(
    buffer: &mut Vec<u8>,
    library: &str,
    index: usize,
    original: &str,
    indexed: storage::IndexedFileResult,
    artwork: &ArtworkBatch,
    cancel: &AtomicBool,
) -> Result<Result<PreparedFile, &'static str>, String> {
    let path = Path::new(&indexed.indexed_path);
    let Ok(mut file) = file_tracking::open_read_locked(path) else {
        return Ok(Err(UNPLAYABLE));
    };
    let Ok(stat) = file.metadata() else {
        return Ok(Err(UNREADABLE));
    };
    if !stat.is_file() {
        return Ok(Err(UNREADABLE));
    }
    let size = stat.len();
    let mut cover = None;
    let mut stage_artwork = |mime: &str, bytes: &[u8]| {
        if !bytes.is_empty() {
            let mime = mime
                .split(';')
                .next()
                .map(str::trim)
                .filter(|mime| !mime.is_empty())
                .unwrap_or("image/jpeg");
            cover = Some(artwork.stage(mime, bytes));
        }
        String::new()
    };
    let parsed = if size <= MAX_BUFFERED_BYTES {
        if read_small(&mut file, size, buffer, cancel).is_err() {
            return Ok(Err(UNPLAYABLE));
        }
        let bytes = SharedBytes(Arc::new(std::mem::take(buffer)));
        let parsed = parse_buffer(path, &indexed.file_name, &bytes, cancel, &mut stage_artwork);
        *buffer = Arc::try_unwrap(bytes.0).expect("decoder and probe released the import buffer");
        parsed
    } else {
        parse_large(
            path,
            &indexed.file_name,
            file,
            size,
            cancel,
            &mut stage_artwork,
        )
    };
    let (metadata, fallback, sha) = match parsed {
        Ok(parsed) => parsed,
        Err(reason) => return Ok(Err(reason)),
    };
    let fingerprint = file_tracking::stamp(&stat).map(|(bytes, modified)| Fingerprint {
        bytes,
        modified,
        sha,
    });
    let dates = (
        unix_ms(stat.modified()),
        original_creation_date(original, path, &stat),
    );
    Ok(Ok(PreparedFile {
        track: storage::create_prepared_track_import(
            library,
            index as u32,
            original,
            indexed,
            metadata,
            Some(dates),
        ),
        index: FileIndex { fingerprint },
        artwork: cover,
        fallback,
    }))
}

fn unix_ms(time: io::Result<SystemTime>) -> Option<i64> {
    time.ok()?
        .duration_since(UNIX_EPOCH)
        .ok()?
        .as_millis()
        .try_into()
        .ok()
}

fn original_creation_date(original: &str, path: &Path, stat: &Metadata) -> Option<i64> {
    // Playlist/managed imports may carry a genuinely different original file.
    let original_stat = (scan_key(original) != scan_key(&path.to_string_lossy()))
        .then(|| fs::metadata(original).ok())
        .flatten();
    original_stat
        .as_ref()
        .and_then(|s| unix_ms(s.created().or_else(|_| s.modified())))
        .or_else(|| unix_ms(stat.created().or_else(|_| stat.modified())))
}

#[derive(Clone, Debug)]
struct SharedBytes(Arc<Vec<u8>>);
impl AsRef<[u8]> for SharedBytes {
    fn as_ref(&self) -> &[u8] {
        self.0.as_slice()
    }
}

struct SizedSource<R> {
    reader: R,
    size: u64,
}

impl<R: Read> Read for SizedSource<R> {
    fn read(&mut self, buffer: &mut [u8]) -> io::Result<usize> {
        self.reader.read(buffer)
    }
}

impl<R: Seek> Seek for SizedSource<R> {
    fn seek(&mut self, position: io::SeekFrom) -> io::Result<u64> {
        self.reader.seek(position)
    }
}

impl<R: Read + Seek + Send + Sync> symphonia::core::io::MediaSource for SizedSource<R> {
    fn is_seekable(&self) -> bool {
        true
    }
    fn byte_len(&self) -> Option<u64> {
        Some(self.size)
    }
}

type ParsedFile = (ParsedAudioMetadata, bool, String);

fn parse_buffer(
    path: &Path,
    name: &str,
    bytes: &SharedBytes,
    cancel: &AtomicBool,
    artwork: &mut impl FnMut(&str, &[u8]) -> String,
) -> Result<ParsedFile, &'static str> {
    let size = bytes.as_ref().len() as u64;
    let mut source = Cursor::new(bytes.as_ref());
    let (metadata, fallback) = if crate::audio_formats::is_dsd_audio_path(path) {
        (
            metadata::parse_dsd_reader(path, name, size, &mut source, artwork)
                .map_err(|_| BAD_METADATA)?,
            false,
        )
    } else {
        verify_playable(Cursor::new(bytes.clone()), size)?;
        parse_tags(
            path,
            name,
            size,
            source,
            || Ok(Cursor::new(bytes.clone())),
            artwork,
        )?
    };
    if cancel.load(Ordering::Relaxed) {
        return Err(UNREADABLE);
    }
    let sha = hex(digest::digest(&SHA256, bytes.as_ref()).as_ref());
    Ok((metadata, fallback, sha))
}

fn parse_large(
    path: &Path,
    name: &str,
    file: File,
    size: u64,
    cancel: &AtomicBool,
    artwork: &mut impl FnMut(&str, &[u8]) -> String,
) -> Result<ParsedFile, &'static str> {
    let (metadata, fallback) = if crate::audio_formats::is_dsd_audio_path(path) {
        let mut reader = BufReader::new(&file);
        (
            metadata::parse_dsd_reader(path, name, size, &mut reader, artwork)
                .map_err(|_| BAD_METADATA)?,
            false,
        )
    } else {
        verify_playable(
            BufReader::new(file.try_clone().map_err(|_| UNPLAYABLE)?),
            size,
        )?;
        let mut reader = BufReader::new(&file);
        reader.rewind().map_err(|_| UNREADABLE)?;
        parse_tags(
            path,
            name,
            size,
            reader,
            || {
                let mut source = file.try_clone()?;
                source.rewind()?;
                Ok(SizedSource {
                    reader: BufReader::new(source),
                    size,
                })
            },
            artwork,
        )?
    };
    let mut reader = BufReader::new(&file);
    reader.rewind().map_err(|_| UNREADABLE)?;
    let sha = stream_sha256(reader, size, cancel).map_err(|_| UNREADABLE)?;
    Ok((metadata, fallback, sha))
}

fn verify_playable(
    source: impl Read + Seek + Send + Sync + 'static,
    size: u64,
) -> Result<(), &'static str> {
    // Use the same seekable/byte-length options as Decoder::try_from(File).
    rodio::Decoder::builder()
        .with_data(source)
        .with_byte_len(size)
        .with_seekable(true)
        .build()
        .map_err(|_| UNPLAYABLE)?
        .next()
        .map(|_| ())
        .ok_or(UNPLAYABLE)
}

fn parse_tags<M: symphonia::core::io::MediaSource + 'static>(
    path: &Path,
    name: &str,
    size: u64,
    source: impl Read + Seek,
    fallback_source: impl FnOnce() -> io::Result<M>,
    artwork: &mut impl FnMut(&str, &[u8]) -> String,
) -> Result<(ParsedAudioMetadata, bool), &'static str> {
    if let Ok(metadata) = metadata::parse_lofty_reader(path, name, size, source, artwork) {
        return Ok((metadata, false));
    }
    let extension = path
        .extension()
        .and_then(|ext| ext.to_str())
        .map(str::to_ascii_lowercase);
    if matches!(extension.as_deref(), Some("caf" | "mka")) {
        let source = fallback_source().map_err(|_| BAD_METADATA)?;
        return crate::metadata_container::parse_symphonia_source(
            path, name, size, source, artwork,
        )
        .map(|metadata| (metadata, false))
        .map_err(|_| BAD_METADATA);
    }
    Ok((metadata::fallback_with_size(path, Some(name), size), true))
}

pub(crate) fn read_small(
    reader: &mut impl Read,
    size: u64,
    buffer: &mut Vec<u8>,
    cancel: &AtomicBool,
) -> io::Result<()> {
    buffer.resize(size as usize, 0);
    for chunk in buffer.chunks_mut(256 * 1024) {
        if cancel.load(Ordering::Relaxed) {
            return Err(io::ErrorKind::Interrupted.into());
        }
        reader.read_exact(chunk)?;
    }
    Ok(())
}

pub(crate) fn stream_sha256(
    mut reader: impl Read,
    size: u64,
    cancel: &AtomicBool,
) -> io::Result<String> {
    let mut hash = Context::new(&SHA256);
    let mut buffer = [0; 256 * 1024];
    let mut length = 0;
    loop {
        if cancel.load(Ordering::Relaxed) {
            return Err(io::ErrorKind::Interrupted.into());
        }
        let count = reader.read(&mut buffer)?;
        if count == 0 {
            break;
        }
        length += count as u64;
        hash.update(&buffer[..count]);
    }
    if length != size {
        return Err(io::ErrorKind::UnexpectedEof.into());
    }
    Ok(hex(hash.finish().as_ref()))
}

pub(crate) fn hex(bytes: &[u8]) -> String {
    const DIGITS: &[u8; 16] = b"0123456789abcdef";
    let mut text = String::with_capacity(bytes.len() * 2);
    for &byte in bytes {
        text.push(DIGITS[(byte >> 4) as usize] as char);
        text.push(DIGITS[(byte & 15) as usize] as char);
    }
    text
}
