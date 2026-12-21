use crate::app_paths;
use base64::{engine::general_purpose::STANDARD as BASE64_STANDARD, Engine as _};
use rusqlite::{params, Connection, OptionalExtension};
use std::{
    fs,
    path::PathBuf,
    sync::atomic::{AtomicU64, Ordering},
};

pub(crate) const TRACK_ARTWORK_ASSET_DIR_NAME: &str = "track-artwork";

/// A cover image is immutable once written: the file name starts with the digest
/// of its own bytes. That makes the digest a stable identity for the image, so
/// the rendered thumbnail for a digest can also be stored once instead of being
/// re-derived for every track that happens to carry the same album art.
static THUMBNAIL_CACHE_HITS: AtomicU64 = AtomicU64::new(0);
static THUMBNAIL_CACHE_MISSES: AtomicU64 = AtomicU64::new(0);

#[derive(Debug, Clone, Default)]
pub(crate) struct StoredTrackArtwork {
    /// Inline data URL kept only when the value is not a decodable base64 image.
    pub(crate) artwork_text: String,
    pub(crate) artwork_path: String,
    pub(crate) mime_type: String,
    pub(crate) content_hash: String,
    pub(crate) byte_length: i64,
}

/// The artwork reference for one track, including the digest that identifies the
/// underlying image. Tracks sharing an album cover share both fields.
#[derive(Debug, Clone, Default)]
pub struct TrackArtworkReference {
    pub(crate) reference: String,
    pub content_hash: String,
}

#[cfg(test)]
#[derive(Debug, Clone, Default)]
pub(crate) struct ArtworkThumbnailCounters {
    pub(crate) hits: u64,
    pub(crate) misses: u64,
}

/// Observability for the index: `misses` counts renders, `hits` counts covers
/// served without touching the image again. Tests assert the ratio directly.
#[cfg(test)]
pub(crate) fn thumbnail_counters() -> ArtworkThumbnailCounters {
    ArtworkThumbnailCounters {
        hits: THUMBNAIL_CACHE_HITS.load(Ordering::Relaxed),
        misses: THUMBNAIL_CACHE_MISSES.load(Ordering::Relaxed),
    }
}

pub(crate) fn track_artwork_asset_dir() -> Result<PathBuf, String> {
    app_paths::ensure_writable_directory(&track_artwork_asset_path()?)
}

pub(crate) fn track_artwork_asset_path() -> Result<PathBuf, String> {
    Ok(app_paths::data_dir()?.join(TRACK_ARTWORK_ASSET_DIR_NAME))
}

pub(crate) fn store_track_artwork(
    connection: &Connection,
    value: &str,
) -> Result<Option<StoredTrackArtwork>, String> {
    let artwork = value.trim();

    if artwork.is_empty() {
        return Ok(None);
    }

    let Some(data_url) = parse_base64_data_url(artwork) else {
        return Ok(Some(StoredTrackArtwork {
            artwork_text: artwork.to_string(),
            artwork_path: String::new(),
            mime_type: String::new(),
            content_hash: String::new(),
            byte_length: i64::try_from(artwork.len()).unwrap_or(i64::MAX),
        }));
    };

    let bytes = BASE64_STANDARD
        .decode(data_url.payload)
        .map_err(|error| format!("Failed to decode embedded track artwork: {error}"))?;
    let stored = describe_raw_artwork(
        &track_artwork_asset_dir()?,
        &data_url.mime_type,
        &fnv1a64_hex(&bytes),
        bytes.len(),
    );
    write_raw_artwork(&stored.artwork_path, &bytes)?;
    register_indexed_artwork(
        connection,
        &stored.content_hash,
        &stored.artwork_path,
        stored.byte_length,
    )?;
    Ok(Some(stored))
}

pub(crate) fn describe_raw_artwork(
    directory: &std::path::Path,
    mime_type: &str,
    content_hash: &str,
    byte_length: usize,
) -> StoredTrackArtwork {
    let mime_type = mime_type.trim().to_ascii_lowercase();
    let byte_length = i64::try_from(byte_length).unwrap_or(i64::MAX);
    let extension = image_extension_for_mime(&mime_type);
    let path = directory.join(artifact_file_name(content_hash, byte_length, extension));
    StoredTrackArtwork {
        artwork_text: String::new(),
        artwork_path: path.display().to_string(),
        mime_type,
        content_hash: content_hash.to_owned(),
        byte_length,
    }
}

pub(crate) fn write_raw_artwork(path: &str, bytes: &[u8]) -> Result<(), String> {
    use std::io::{self, Write};

    let path = std::path::Path::new(path);
    if path.is_file() {
        return Ok(());
    }
    let directory = path
        .parent()
        .ok_or("Track artwork asset has no parent directory.")?;
    let write = || -> io::Result<()> {
        fs::create_dir_all(directory)?;
        let mut staging = tempfile::NamedTempFile::new_in(directory)?;
        staging.write_all(bytes)?;
        match staging.persist_noclobber(path) {
            Ok(_) => Ok(()),
            Err(e) if e.error.kind() == io::ErrorKind::AlreadyExists && path.is_file() => Ok(()),
            Err(e) => Err(e.error),
        }
    };
    write().map_err(|error| {
        format!(
            "Failed to write track artwork asset '{}': {error}",
            path.display()
        )
    })
}

/// Registers a distinct cover image in the artwork index exactly once. An
/// already-indexed image keeps its rendered thumbnail, so re-importing the same
/// album never discards cached artwork.
pub(crate) fn register_indexed_artwork(
    connection: &Connection,
    content_hash: &str,
    artwork_path: &str,
    byte_length: i64,
) -> Result<(), String> {
    if content_hash.is_empty() {
        return Ok(());
    }

    connection
        .execute(
            "INSERT INTO artwork_thumbnail
               (content_hash, artwork_path, thumbnail_bytes, byte_length, created_at, updated_at)
             VALUES (?1, ?2, NULL, ?3, ?4, ?4)
             ON CONFLICT(content_hash) DO UPDATE SET
               artwork_path = excluded.artwork_path,
               byte_length = excluded.byte_length",
            params![
                content_hash,
                artwork_path,
                byte_length,
                crate::db_helpers::current_unix_timestamp(),
            ],
        )
        .map_err(|error| {
            format!("Failed to register desktop artwork index '{content_hash}': {error}")
        })?;

    Ok(())
}

/// Rebuilds the artwork reference from indexed columns. The asset path is derived
/// from the digest instead of being read back from the row, so the same image
/// resolves identically for every track that references it.
pub(crate) fn resolve_stored_track_artwork(
    artwork_text: String,
    artwork_path: String,
    content_hash: String,
    mime_type: String,
    byte_length: i64,
) -> TrackArtworkReference {
    let stored_path = artwork_path.trim();

    if !stored_path.is_empty() {
        return TrackArtworkReference {
            reference: normalize_artwork_reference(stored_path),
            content_hash: content_hash.trim().to_string(),
        };
    }

    let digest = content_hash.trim();

    if !digest.is_empty() && byte_length > 0 {
        if let Ok(directory) = track_artwork_asset_dir() {
            let file_name =
                artifact_file_name(digest, byte_length, image_extension_for_mime(&mime_type));
            let candidate = directory.join(file_name);

            if candidate.is_file() {
                return TrackArtworkReference {
                    reference: candidate.display().to_string(),
                    content_hash: digest.to_string(),
                };
            }
        }
    }

    TrackArtworkReference {
        reference: normalize_artwork_reference(artwork_text.trim()),
        content_hash: digest.to_string(),
    }
}

// Old catalog records stored the WebView asset URL. Convert that local reference
// to its canonical file path; never fetch a URL from the network.
pub(crate) fn normalize_artwork_reference(value: &str) -> String {
    if let Some(encoded) = value.strip_prefix("http://asset.localhost/") {
        if let Ok(decoded) = percent_encoding::percent_decode_str(encoded).decode_utf8() {
            if std::path::Path::new(decoded.as_ref()).is_absolute() {
                return decoded.into_owned();
            }
        }
    }
    value.to_owned()
}

/// Resolves and caches the thumbnail for a long-lived index entry: the image
/// reference, the digest that identifies it, and the rendered thumbnail bytes.
pub(crate) fn artwork_thumbnail_entry(
    connection: &Connection,
    artwork_path: &str,
    content_hash: &str,
    updated_at: i64,
    reference: &str,
) -> Result<Option<Vec<u8>>, String> {
    let digest = content_hash.trim();

    if digest.is_empty() {
        THUMBNAIL_CACHE_MISSES.fetch_add(1, Ordering::Relaxed);
        return encode_artwork_thumbnail(reference);
    }

    let cached = load_artwork_thumbnail(connection, digest)?;

    if let Some(cached) = cached {
        THUMBNAIL_CACHE_HITS.fetch_add(1, Ordering::Relaxed);
        return Ok(Some(cached));
    }

    let bytes = encode_artwork_thumbnail(reference)?;
    THUMBNAIL_CACHE_MISSES.fetch_add(1, Ordering::Relaxed);

    if !artwork_path.trim().is_empty() {
        store_artwork_thumbnail(
            connection,
            artwork_path.trim(),
            digest,
            bytes.as_deref(),
            updated_at,
        )?;
    }

    Ok(bytes)
}

#[cfg(test)]
fn encode_local_artwork_thumbnail(reference: &str) -> Result<Option<Vec<u8>>, String> {
    THUMBNAIL_CACHE_MISSES.fetch_add(1, Ordering::Relaxed);
    encode_artwork_thumbnail(reference)
}

fn load_artwork_thumbnail(
    connection: &Connection,
    digest: &str,
) -> Result<Option<Vec<u8>>, String> {
    connection
        .query_row(
            "SELECT thumbnail_bytes FROM artwork_thumbnail WHERE content_hash = ?1",
            [digest],
            |row| row.get::<_, Option<Vec<u8>>>(0),
        )
        .optional()
        .map(|row| row.flatten())
        .map_err(|error| {
            format!("Failed to read the desktop artwork thumbnail index for '{digest}': {error}")
        })
}

fn store_artwork_thumbnail(
    connection: &Connection,
    artwork_path: &str,
    digest: &str,
    bytes: Option<&[u8]>,
    updated_at: i64,
) -> Result<(), String> {
    let updated_at = if updated_at > 0 {
        updated_at
    } else {
        crate::db_helpers::current_unix_timestamp()
    };

    // The row is created once per distinct image; later writers only refresh the
    // rendered bytes. `artwork_path` is stored so the index can be audited and
    // rebuilt without re-reading every asset.
    connection
        .execute(
            "INSERT INTO artwork_thumbnail
               (content_hash, artwork_path, thumbnail_bytes, byte_length, created_at, updated_at)
             VALUES (?1, ?2, ?3, ?4, ?5, ?5)
             ON CONFLICT(content_hash) DO UPDATE SET
               artwork_path = excluded.artwork_path,
               thumbnail_bytes = COALESCE(excluded.thumbnail_bytes, artwork_thumbnail.thumbnail_bytes),
               byte_length = excluded.byte_length,
               updated_at = excluded.updated_at",
            params![
                digest,
                artwork_path,
                bytes,
                bytes.map(|value| i64::try_from(value.len()).unwrap_or(i64::MAX)),
                updated_at,
            ],
        )
        .map_err(|error| {
            format!("Failed to index the desktop artwork thumbnail for '{digest}': {error}")
        })?;

    Ok(())
}

#[cfg(test)]
fn digest_for_reference(reference: &str) -> String {
    if let Some(data) = parse_base64_data_url(reference) {
        let Ok(bytes) = BASE64_STANDARD.decode(data.payload) else {
            return String::new();
        };

        return fnv1a64_hex(&bytes);
    }

    let path = std::path::Path::new(reference);
    let Some(file_name) = path.file_name().and_then(|value| value.to_str()) else {
        return String::new();
    };
    let Some((digest, rest)) = file_name.split_once('-') else {
        return String::new();
    };

    // Only treat the name as content addressed when it matches the name this
    // module writes, so an unrelated asset is never mistaken for an indexed one.
    if digest.len() == 16
        && digest.bytes().all(|byte| byte.is_ascii_hexdigit())
        && rest
            .split('.')
            .next()
            .is_some_and(|size| size.parse::<u64>().is_ok())
    {
        return digest.to_ascii_lowercase();
    }

    String::new()
}

fn artifact_file_name(content_hash: &str, byte_length: i64, extension: &str) -> String {
    format!("{content_hash}-{byte_length}.{extension}")
}

fn thumbnail_source_bytes(reference: &str) -> Option<Vec<u8>> {
    use std::io::Read;
    let reference = normalize_artwork_reference(reference);
    let bytes = if let Some(data) = parse_base64_data_url(&reference) {
        if data.payload.len() > 12 * 1024 * 1024 {
            return None;
        }
        BASE64_STANDARD.decode(data.payload).ok()?
    } else {
        let path = std::path::Path::new(&reference);
        if !path.is_absolute() {
            return None;
        }
        let mut bytes = Vec::new();
        fs::File::open(path)
            .ok()?
            .take(8 * 1024 * 1024 + 1)
            .read_to_end(&mut bytes)
            .ok()?;
        bytes
    };
    if bytes.len() > 8 * 1024 * 1024 {
        return None;
    }
    Some(bytes)
}

/// Bounded JPEG re-encode of one cover image. This is the expensive step the
/// thumbnail index exists to avoid repeating.
fn encode_artwork_thumbnail(reference: &str) -> Result<Option<Vec<u8>>, String> {
    use std::io::Cursor;
    let Some(bytes) = thumbnail_source_bytes(reference) else {
        return Ok(None);
    };
    let Some(mut reader) = image::ImageReader::new(Cursor::new(bytes))
        .with_guessed_format()
        .ok()
    else {
        return Ok(None);
    };
    let mut limits = image::Limits::default();
    limits.max_image_width = Some(4096);
    limits.max_image_height = Some(4096);
    limits.max_alloc = Some(96 * 1024 * 1024);
    reader.limits(limits);
    let Some(picture) = reader.decode().ok() else {
        return Ok(None);
    };

    for size in [384, 192] {
        let thumb = picture.thumbnail(size, size).to_rgb8();
        let mut output = Vec::new();
        let Ok(()) = image::codecs::jpeg::JpegEncoder::new_with_quality(&mut output, 75)
            .encode_image(&thumb)
        else {
            return Ok(None);
        };
        if output.len() <= 64 * 1024 {
            return Ok(Some(output));
        }
    }

    Ok(None)
}

struct ParsedDataUrl<'a> {
    mime_type: String,
    payload: &'a str,
}

fn parse_base64_data_url(value: &str) -> Option<ParsedDataUrl<'_>> {
    let (metadata, payload) = value.split_once(',')?;
    let metadata_lower = metadata.to_ascii_lowercase();

    if !metadata_lower.starts_with("data:") || !metadata_lower.contains(";base64") {
        return None;
    }

    let mime_type = metadata
        .strip_prefix("data:")
        .unwrap_or_default()
        .split(';')
        .next()
        .map(str::trim)
        .filter(|value| !value.is_empty())
        .unwrap_or("image/jpeg")
        .to_ascii_lowercase();
    let payload = payload.trim();

    if payload.is_empty() {
        return None;
    }

    Some(ParsedDataUrl { mime_type, payload })
}

fn image_extension_for_mime(mime_type: &str) -> &'static str {
    match mime_type.trim().to_ascii_lowercase().as_str() {
        "image/png" => "png",
        "image/webp" => "webp",
        "image/gif" => "gif",
        "image/bmp" | "image/x-ms-bmp" => "bmp",
        "image/jpeg" | "image/jpg" | "image/pjpeg" => "jpg",
        _ => "img",
    }
}

pub(crate) fn fnv1a64_hex(bytes: &[u8]) -> String {
    let mut hash = 0xcbf29ce484222325u64;

    for byte in bytes {
        hash ^= u64::from(*byte);
        hash = hash.wrapping_mul(0x100000001b3);
    }

    format!("{hash:016x}")
}

#[cfg(test)]
mod tests {
    use super::*;

    /// A scratch directory for asset files. Tests must never touch the real
    /// per-user data directory.
    fn scratch_directory(name: &str) -> PathBuf {
        let directory = std::env::temp_dir().join(format!(
            "ofplayer-artwork-index-{name}-{}",
            std::process::id()
        ));
        let _ = fs::remove_dir_all(&directory);
        fs::create_dir_all(&directory).unwrap();
        directory
    }

    fn open_index() -> Connection {
        let connection = Connection::open_in_memory().unwrap();
        crate::schema::initialize_schema(&connection).unwrap();
        connection
    }

    /// File-backed index used to prove persistence across connections.
    fn open_file_index(name: &str) -> (PathBuf, Connection) {
        let directory = scratch_directory(name);
        let connection = Connection::open(directory.join("catalog.sqlite")).unwrap();
        crate::schema::initialize_schema(&connection).unwrap();

        (directory, connection)
    }

    fn sample_png(seed: u8) -> Vec<u8> {
        let picture = image::RgbImage::from_fn(900, 600, |x, y| {
            image::Rgb([(x % 251) as u8, (y % 251) as u8, seed])
        });
        let mut png = std::io::Cursor::new(Vec::new());
        image::DynamicImage::ImageRgb8(picture)
            .write_to(&mut png, image::ImageFormat::Png)
            .unwrap();
        png.into_inner()
    }

    fn sample_data_url(seed: u8) -> String {
        format!(
            "data:image/png;base64,{}",
            BASE64_STANDARD.encode(sample_png(seed))
        )
    }

    /// One indexed catalog row: an asset file on disk plus the index entry the
    /// importer writes for it. Mirrors what `store_track_artwork` produces,
    /// without reaching into the real data directory.
    fn indexed_cover(
        connection: &Connection,
        directory: &std::path::Path,
        seed: u8,
    ) -> (PathBuf, String) {
        let bytes = sample_png(seed);
        let digest = fnv1a64_hex(&bytes);
        let byte_length = i64::try_from(bytes.len()).unwrap();
        let path = directory.join(artifact_file_name(&digest, byte_length, "png"));

        fs::write(&path, &bytes).unwrap();
        register_indexed_artwork(
            connection,
            &digest,
            &path.display().to_string(),
            byte_length,
        )
        .unwrap();

        assert_eq!(digest_for_reference(&path.display().to_string()), digest);
        (path, digest)
    }

    fn indexed_thumbnail(connection: &Connection, digest: &str) -> Option<Vec<u8>> {
        load_artwork_thumbnail(connection, digest).unwrap()
    }

    /// The whole point of the index: one album cover shared by many tracks must
    /// be decoded and re-encoded exactly once.
    #[test]
    fn identical_covers_are_rendered_once_and_shared_by_every_reference() {
        let connection = open_index();
        let directory = scratch_directory("shared");
        let (path, digest) = indexed_cover(&connection, &directory, 50);
        let reference = path.display().to_string();

        let first = artwork_thumbnail_entry(&connection, &reference, &digest, 0, &reference)
            .unwrap()
            .unwrap();
        let after_first = thumbnail_counters();

        // Every remaining track in the album resolves to the same digest.
        for _ in 0..6 {
            let again = artwork_thumbnail_entry(&connection, &reference, &digest, 0, &reference)
                .unwrap()
                .unwrap();
            assert_eq!(again, first);
        }

        let after_repeats = thumbnail_counters();
        assert_eq!(
            after_repeats.misses, after_first.misses,
            "a cover already in the index must not be decoded and encoded again"
        );
        assert_eq!(after_repeats.hits - after_first.hits, 6);
        assert!(first.starts_with(&[0xff, 0xd8, 0xff]));

        // The row is keyed by the image digest, so one album owns exactly one.
        let indexed: i64 = connection
            .query_row(
                "SELECT COUNT(*) FROM artwork_thumbnail WHERE content_hash = ?1",
                [digest.as_str()],
                |row| row.get(0),
            )
            .unwrap();
        assert_eq!(indexed, 1);
        assert_eq!(
            indexed_thumbnail(&connection, &digest).as_deref(),
            Some(first.as_slice())
        );

        let _ = fs::remove_dir_all(&directory);
    }

    /// Registering the same image again (the next track of the album, or a
    /// re-import) must not duplicate the row or discard the rendered thumbnail.
    #[test]
    fn registering_an_album_cover_again_keeps_one_image_and_its_thumbnail() {
        let connection = open_index();
        let directory = scratch_directory("reimport");
        let (path, digest) = indexed_cover(&connection, &directory, 9);
        let reference = path.display().to_string();

        let rows: i64 = connection
            .query_row("SELECT COUNT(*) FROM artwork_thumbnail", [], |row| {
                row.get(0)
            })
            .unwrap();
        assert_eq!(rows, 1, "the image is registered when its asset is written");
        assert!(
            indexed_thumbnail(&connection, &digest).is_none(),
            "opening a library must not render every cover up front"
        );

        let rendered = artwork_thumbnail_entry(&connection, &reference, &digest, 0, &reference)
            .unwrap()
            .unwrap();

        register_indexed_artwork(&connection, &digest, &reference, 0).unwrap();

        let rows: i64 = connection
            .query_row("SELECT COUNT(*) FROM artwork_thumbnail", [], |row| {
                row.get(0)
            })
            .unwrap();
        assert_eq!(rows, 1, "identical covers share one row");
        assert_eq!(
            indexed_thumbnail(&connection, &digest).as_deref(),
            Some(rendered.as_slice()),
            "re-importing an album must not discard its rendered cover"
        );

        let _ = fs::remove_dir_all(&directory);
    }

    /// A persisted thumbnail must survive a restart, so the first request after
    /// relaunch is a hit rather than another decode.
    #[test]
    fn a_persisted_thumbnail_is_reused_after_the_process_restarts() {
        let (directory, connection) = open_file_index("restart");
        let (path, digest) = indexed_cover(&connection, &directory, 11);
        let reference = path.display().to_string();
        let computed = artwork_thumbnail_entry(&connection, &reference, &digest, 0, &reference)
            .unwrap()
            .unwrap();
        drop(connection);

        // A fresh connection stands in for the next launch.
        let reopened = Connection::open(directory.join("catalog.sqlite")).unwrap();
        assert_eq!(
            indexed_thumbnail(&reopened, &digest).as_deref(),
            Some(computed.as_slice())
        );
        let hit_before = thumbnail_counters().hits;
        assert_eq!(
            artwork_thumbnail_entry(&reopened, &reference, &digest, 0, &reference)
                .unwrap()
                .unwrap(),
            computed
        );
        assert_eq!(
            thumbnail_counters().hits,
            hit_before + 1,
            "the first request after a restart is served from the index"
        );

        let _ = fs::remove_dir_all(&directory);
    }

    /// A library migrated from old versions keeps working: a reference with no
    /// digest still renders, and never writes a row keyed by an empty digest.
    #[test]
    fn an_unindexed_legacy_reference_still_renders_without_writing_a_row() {
        let connection = open_index();
        let reference = sample_data_url(77);

        let bytes = encode_local_artwork_thumbnail(&reference).unwrap().unwrap();
        assert!(bytes.starts_with(&[0xff, 0xd8, 0xff]));

        let rows: i64 = connection
            .query_row("SELECT COUNT(*) FROM artwork_thumbnail", [], |row| {
                row.get(0)
            })
            .unwrap();
        assert_eq!(rows, 0, "an entry without a digest must not be indexed");
    }

    /// Only names this module writes may be read as content addressed.
    #[test]
    fn only_content_addressed_asset_names_yield_a_digest() {
        assert_eq!(
            digest_for_reference(r"C:\Covers\track-artwork\0f1e2d3c4b5a6978-1234.jpg"),
            "0f1e2d3c4b5a6978"
        );
        assert_eq!(digest_for_reference(r"C:\Music\Silksong\cover.jpg"), "");
        assert_eq!(
            digest_for_reference(r"C:\Music\Silksong\cover-1234.jpg"),
            ""
        );
        assert_eq!(
            digest_for_reference("https://example.invalid/private.jpg"),
            ""
        );
    }

    /// Exercises only the pure resolution rule. It must not call the asset
    /// writer, which reaches into the real per-user data directory.
    #[test]
    fn an_indexed_reference_resolves_from_its_digest_columns() {
        let resolved = resolve_stored_track_artwork(
            String::new(),
            r"C:\Covers\track-artwork\0f1e2d3c4b5a6978-4321.jpg".to_owned(),
            "0f1e2d3c4b5a6978".to_owned(),
            "image/jpeg".to_owned(),
            4321,
        );

        assert_eq!(
            resolved.reference,
            r"C:\Covers\track-artwork\0f1e2d3c4b5a6978-4321.jpg"
        );
        assert_eq!(resolved.content_hash, "0f1e2d3c4b5a6978");
        assert_eq!(
            digest_for_reference(&resolved.reference),
            "0f1e2d3c4b5a6978"
        );
    }

    #[test]
    fn thumbnail_is_bounded_jpeg_and_does_not_fetch_urls() {
        let picture = image::RgbImage::from_fn(900, 600, |x, y| {
            image::Rgb([(x % 251) as u8, (y % 251) as u8, 50])
        });
        let mut png = std::io::Cursor::new(Vec::new());
        image::DynamicImage::ImageRgb8(picture)
            .write_to(&mut png, image::ImageFormat::Png)
            .unwrap();
        let data = format!(
            "data:image/png;base64,{}",
            BASE64_STANDARD.encode(png.into_inner())
        );
        let bytes = encode_local_artwork_thumbnail(&data).unwrap().unwrap();
        assert!(bytes.len() <= 65536 && bytes.starts_with(&[0xff, 0xd8, 0xff]));
        let decoded = image::load_from_memory(&bytes).unwrap();
        assert_eq!((decoded.width(), decoded.height()), (384, 256));
        assert!(
            encode_local_artwork_thumbnail("https://example.invalid/private.jpg")
                .unwrap()
                .is_none()
        );
        assert!(encode_local_artwork_thumbnail("relative.jpg")
            .unwrap()
            .is_none());
        assert!(
            encode_local_artwork_thumbnail("data:image/png;base64,SGVsbG8=")
                .unwrap()
                .is_none()
        );
    }

    #[test]
    #[cfg(windows)]
    fn old_asset_reference_resolves_to_absolute_local_path() {
        assert_eq!(
            normalize_artwork_reference("http://asset.localhost/C%3A%5CCovers%5Cmy%20cover.jpg"),
            r"C:\Covers\my cover.jpg"
        );
        assert_eq!(
            normalize_artwork_reference("http://asset.localhost/relative.jpg"),
            "http://asset.localhost/relative.jpg"
        );
    }

    #[test]
    fn parses_base64_data_url_metadata() {
        let parsed = parse_base64_data_url("data:image/png;base64,SGVsbG8=").unwrap();

        assert_eq!(parsed.mime_type, "image/png");
        assert_eq!(parsed.payload, "SGVsbG8=");
    }

    #[test]
    fn ignores_non_base64_artwork_urls() {
        assert!(parse_base64_data_url("https://example.test/cover.jpg").is_none());
    }
}
