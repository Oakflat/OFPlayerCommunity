use crate::{audio_formats, dsd_container};
use base64::{engine::general_purpose::STANDARD as BASE64_STANDARD, Engine as _};
use id3::{frame::PictureType as Id3PictureType, Tag as Id3Tag, TagLike};
use lofty::{
    picture::PictureType,
    prelude::{Accessor, AudioFile, ItemKey, TaggedFileExt},
    probe::Probe,
};
use serde::{Deserialize, Serialize};
use std::{
    fs,
    io::{Read, Seek, SeekFrom},
    path::{Path, PathBuf},
};

const CURRENT_TRACK_METADATA_VERSION: u32 = 5;
const MAX_DSD_ID3_BYTES: u64 = 32 * 1024 * 1024;

#[derive(Debug, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ParseAudioMetadataRequest {
    pub path: String,
    pub file_name: Option<String>,
}

#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct MetadataParseError {
    pub code: String,
    pub message: String,
    pub path: String,
    pub file_name: String,
    pub source: String,
    pub recoverable: bool,
}

pub type MetadataParseResult<T> = Result<T, Box<MetadataParseError>>;

#[derive(Debug, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct ParsedAudioMetadata {
    pub title: String,
    pub artist: String,
    pub artists: Vec<String>,
    #[serde(skip_serializing)]
    pub(crate) legacy_artist: String,
    pub album_artist: String,
    pub album: String,
    pub genre: String,
    pub year: u32,
    pub track_number: u32,
    pub track_total: u32,
    pub disc_number: u32,
    pub disc_total: u32,
    pub composer: String,
    pub lyricist: String,
    pub comment: String,
    pub duration: f64,
    pub file_size: u64,
    pub format: String,
    pub bitrate: u32,
    pub sample_rate: u32,
    pub bit_depth: u32,
    pub artwork: String,
    pub metadata_version: u32,
}

pub fn parse_audio_metadata(
    request: ParseAudioMetadataRequest,
) -> MetadataParseResult<ParsedAudioMetadata> {
    let path = PathBuf::from(request.path.trim());
    let file_name = resolve_request_file_name(&path, request.file_name);

    if !path.is_file() {
        return Err(MetadataParseError::new(
            "metadata_file_unavailable",
            "The audio file is no longer available.",
            &path,
            &file_name,
            format!(
                "The audio file '{}' is not available anymore.",
                path.display()
            ),
            false,
        ));
    }

    if audio_formats::is_dsd_audio_path(&path) {
        return parse_dsd_audio_metadata(&path, &file_name);
    }

    let lofty_result = (|| {
        Probe::open(&path)
            .map_err(|error| {
                MetadataParseError::new(
                    "metadata_open_failed",
                    "Failed to open the audio file for metadata parsing.",
                    &path,
                    &file_name,
                    error.to_string(),
                    false,
                )
            })?
            .guess_file_type()
            .map_err(|error| {
                MetadataParseError::new(
                    "metadata_format_detect_failed",
                    "Failed to detect the audio format.",
                    &path,
                    &file_name,
                    error.to_string(),
                    metadata_fallback_recoverable(&path),
                )
            })?
            .read()
            .map_err(|error| {
                MetadataParseError::new(
                    "metadata_read_failed",
                    "Failed to read audio metadata.",
                    &path,
                    &file_name,
                    error.to_string(),
                    metadata_fallback_recoverable(&path),
                )
            })
    })();
    let tagged_file = match lofty_result {
        Ok(file) => file,
        Err(error)
            if matches!(
                path.extension()
                    .and_then(|ext| ext.to_str())
                    .map(str::to_ascii_lowercase)
                    .as_deref(),
                Some("caf" | "mka")
            ) =>
        {
            return crate::metadata_container::parse_symphonia_container(&path, &file_name)
                .map_err(|reason| {
                    MetadataParseError::new(
                        "metadata_read_failed",
                        "Failed to read playable audio metadata.",
                        &path,
                        &file_name,
                        format!("Lofty: {}; Symphonia: {reason}", error.source),
                        false,
                    )
                });
        }
        Err(error) => return Err(error),
    };

    let size = fs::metadata(&path).map(|m| m.len()).unwrap_or_default();
    Ok(project_lofty(
        &path,
        &file_name,
        size,
        tagged_file,
        &mut encode_artwork,
    ))
}

pub(crate) fn parse_lofty_reader(
    path: &Path,
    file_name: &str,
    size: u64,
    source: impl Read + Seek,
    artwork: &mut impl FnMut(&str, &[u8]) -> String,
) -> Result<ParsedAudioMetadata, String> {
    let mut probe = Probe::new(source);
    // Probe::open keeps the extension as a fallback if guessing returns None.
    if let Some(kind) = lofty::file::FileType::from_path(path) {
        probe = probe.set_file_type(kind);
    }
    let tagged = probe
        .guess_file_type()
        .map_err(|e| e.to_string())?
        .read()
        .map_err(|e| e.to_string())?;
    Ok(project_lofty(path, file_name, size, tagged, artwork))
}

fn project_lofty(
    path: &Path,
    file_name: &str,
    size: u64,
    tagged_file: lofty::file::TaggedFile,
    artwork: &mut impl FnMut(&str, &[u8]) -> String,
) -> ParsedAudioMetadata {
    let properties = tagged_file.properties();
    let tag = tagged_file
        .primary_tag()
        .or_else(|| tagged_file.first_tag());
    let title = sanitize_title(resolve_title(tag, file_name));
    let artist = resolve_artist(tag);

    ParsedAudioMetadata {
        title,
        artist,
        artists: resolve_artists(tag),
        legacy_artist: resolve_joined_strings(
            tag,
            &[
                ItemKey::TrackArtist,
                ItemKey::TrackArtists,
                ItemKey::AlbumArtist,
                ItemKey::AlbumArtists,
            ],
        ),
        album_artist: resolve_album_artist(tag),
        album: resolve_album(tag),
        genre: resolve_genre(tag),
        year: resolve_year(tag),
        track_number: tag.and_then(|value| value.track()).unwrap_or_default(),
        track_total: tag
            .and_then(|value| value.track_total())
            .unwrap_or_default(),
        disc_number: tag.and_then(|value| value.disk()).unwrap_or_default(),
        disc_total: tag.and_then(|value| value.disk_total()).unwrap_or_default(),
        composer: resolve_joined_strings(tag, &[ItemKey::Composer]),
        lyricist: resolve_joined_strings(tag, &[ItemKey::Lyricist]),
        comment: resolve_comment(tag),
        duration: properties.duration().as_secs_f64(),
        file_size: size,
        format: resolve_format(path),
        bitrate: resolve_bitrate(properties),
        sample_rate: properties.sample_rate().unwrap_or_default(),
        bit_depth: properties.bit_depth().map(u32::from).unwrap_or_default(),
        artwork: resolve_artwork(tag, artwork),
        metadata_version: CURRENT_TRACK_METADATA_VERSION,
    }
}

fn parse_dsd_audio_metadata(
    path: &Path,
    file_name: &str,
) -> MetadataParseResult<ParsedAudioMetadata> {
    let mut file =
        fs::File::open(path).map_err(|e| dsd_metadata_error(path, file_name, e.to_string()))?;
    let len = file
        .metadata()
        .map_err(|e| dsd_metadata_error(path, file_name, e.to_string()))?
        .len();
    parse_dsd_reader(path, file_name, len, &mut file, &mut encode_artwork)
}

fn dsd_metadata_error(path: &Path, file_name: &str, source: String) -> Box<MetadataParseError> {
    MetadataParseError::new(
        "metadata_read_failed",
        "Failed to read DSD metadata.",
        path,
        file_name,
        source,
        false,
    )
}

pub(crate) fn parse_dsd_reader(
    path: &Path,
    file_name: &str,
    size: u64,
    reader: &mut (impl Read + Seek),
    artwork: &mut impl FnMut(&str, &[u8]) -> String,
) -> MetadataParseResult<ParsedAudioMetadata> {
    let info = dsd_container::inspect_reader(path, reader, size)
        .map_err(|source| dsd_metadata_error(path, file_name, source))?;
    let tag = read_dsd_id3(reader, info.metadata);
    let tag = tag.as_ref();
    let channels = info.channels;
    let sample_rate = info.sample_rate;
    let duration = info.duration_seconds();
    let bitrate = sample_rate.saturating_mul(u32::from(channels));

    Ok(ParsedAudioMetadata {
        title: sanitize_title(
            tag.and_then(Id3Tag::title)
                .map(str::trim)
                .filter(|v| !v.is_empty())
                .map(str::to_owned)
                .or_else(|| path_stem(file_name))
                .unwrap_or_else(|| String::from("Untitled")),
        ),
        artist: tag.and_then(Id3Tag::artist).unwrap_or_default().to_owned(),
        artists: crate::catalog_browse::artist_names(tag.and_then(Id3Tag::artist)),
        legacy_artist: tag.and_then(Id3Tag::artist).unwrap_or_default().to_owned(),
        album_artist: tag
            .and_then(Id3Tag::album_artist)
            .unwrap_or_default()
            .to_owned(),
        album: tag.and_then(Id3Tag::album).unwrap_or_default().to_owned(),
        genre: tag.and_then(Id3Tag::genre).unwrap_or_default().to_owned(),
        year: tag
            .and_then(|v| {
                v.year()
                    .and_then(|year| u32::try_from(year).ok())
                    .or_else(|| {
                        v.text_for_frame_id("TDRC")
                            .and_then(|text| text.get(..4))
                            .and_then(|year| year.parse().ok())
                    })
            })
            .unwrap_or_default(),
        track_number: tag.and_then(Id3Tag::track).unwrap_or_default(),
        track_total: tag.and_then(Id3Tag::total_tracks).unwrap_or_default(),
        disc_number: tag.and_then(Id3Tag::disc).unwrap_or_default(),
        disc_total: tag.and_then(Id3Tag::total_discs).unwrap_or_default(),
        composer: tag
            .and_then(|v| v.text_for_frame_id("TCOM"))
            .unwrap_or_default()
            .to_owned(),
        lyricist: tag
            .and_then(|v| v.text_for_frame_id("TEXT"))
            .unwrap_or_default()
            .to_owned(),
        comment: tag
            .and_then(|v| v.comments().next())
            .map(|v| v.text.clone())
            .unwrap_or_default(),
        duration,
        file_size: size,
        format: resolve_format(path),
        bitrate,
        sample_rate,
        bit_depth: 1,
        artwork: tag
            .map(|tag| resolve_dsd_artwork(tag, artwork))
            .unwrap_or_default(),
        metadata_version: CURRENT_TRACK_METADATA_VERSION,
    })
}

fn read_dsd_id3(file: &mut (impl Read + Seek), metadata: Option<(u64, u64)>) -> Option<Id3Tag> {
    let (offset, length) = metadata?;
    if length > MAX_DSD_ID3_BYTES {
        return None;
    }
    file.seek(SeekFrom::Start(offset)).ok()?;
    let mut bytes = Vec::with_capacity(length as usize);
    file.take(length).read_to_end(&mut bytes).ok()?;
    if bytes.len() != length as usize {
        return None;
    }
    Id3Tag::read_from2(std::io::Cursor::new(bytes)).ok()
}

fn metadata_fallback_recoverable(path: &Path) -> bool {
    fs::File::open(path)
        .ok()
        .and_then(|file| rodio::Decoder::try_from(file).ok())
        .is_some()
}

fn resolve_dsd_artwork(tag: &Id3Tag, artwork: &mut impl FnMut(&str, &[u8]) -> String) -> String {
    let Some(picture) = tag
        .pictures()
        .find(|picture| picture.picture_type == Id3PictureType::CoverFront)
        .or_else(|| tag.pictures().next())
    else {
        return String::new();
    };
    if picture.data.is_empty() {
        return String::new();
    }
    let mime = if picture.mime_type.starts_with("image/") {
        picture.mime_type.as_str()
    } else {
        "image/jpeg"
    };
    artwork(mime, &picture.data)
}

impl MetadataParseError {
    fn new(
        code: &str,
        message: &str,
        path: &Path,
        file_name: &str,
        source: String,
        recoverable: bool,
    ) -> Box<Self> {
        Box::new(Self {
            code: String::from(code),
            message: String::from(message),
            path: path.display().to_string(),
            file_name: String::from(file_name),
            source,
            recoverable,
        })
    }
}

fn resolve_request_file_name(path: &Path, file_name: Option<String>) -> String {
    file_name
        .filter(|value| !value.trim().is_empty())
        .or_else(|| {
            path.file_name()
                .map(|value| value.to_string_lossy().to_string())
        })
        .unwrap_or_else(|| String::from("track"))
}

#[cfg(test)]
pub fn create_fallback_audio_metadata(path: &Path, file_name: Option<&str>) -> ParsedAudioMetadata {
    let size = fs::metadata(path).map(|m| m.len()).unwrap_or_default();
    fallback_with_size(path, file_name, size)
}

pub(crate) fn fallback_with_size(
    path: &Path,
    file_name: Option<&str>,
    size: u64,
) -> ParsedAudioMetadata {
    let file_name = file_name
        .map(str::trim)
        .filter(|value| !value.is_empty())
        .map(String::from)
        .or_else(|| {
            path.file_name()
                .map(|value| value.to_string_lossy().to_string())
        })
        .unwrap_or_else(|| String::from("track"));
    let title = sanitize_title(path_stem(&file_name).unwrap_or_else(|| String::from("Untitled")));

    ParsedAudioMetadata {
        title,
        artist: String::new(),
        artists: Vec::new(),
        legacy_artist: String::new(),
        album_artist: String::new(),
        album: String::new(),
        genre: String::new(),
        year: 0,
        track_number: 0,
        track_total: 0,
        disc_number: 0,
        disc_total: 0,
        composer: String::new(),
        lyricist: String::new(),
        comment: String::new(),
        duration: 0.0,
        file_size: size,
        format: resolve_format(path),
        bitrate: 0,
        sample_rate: 0,
        bit_depth: 0,
        artwork: String::new(),
        metadata_version: 0,
    }
}

fn resolve_title(tag: Option<&lofty::tag::Tag>, file_name: &str) -> String {
    let title = tag
        .and_then(|value| value.title())
        .map(|value| value.trim().to_string())
        .filter(|value| !value.is_empty())
        .or_else(|| path_stem(file_name));

    title.unwrap_or_else(|| String::from("Untitled"))
}

fn resolve_artist(tag: Option<&lofty::tag::Tag>) -> String {
    resolve_artists(tag).join(", ")
}

fn resolve_artists(tag: Option<&lofty::tag::Tag>) -> Vec<String> {
    let Some(tag) = tag else {
        return Vec::new();
    };
    // Prefer the structured ARTISTS tag over the display credit in ARTIST.
    for keys in [
        &[ItemKey::TrackArtists][..],
        &[ItemKey::TrackArtist][..],
        &[ItemKey::AlbumArtists][..],
        &[ItemKey::AlbumArtist][..],
    ] {
        let artists =
            crate::catalog_browse::artist_names(keys.iter().flat_map(|key| tag.get_strings(*key)));
        if !artists.is_empty() {
            return artists;
        }
    }
    Vec::new()
}

fn resolve_album_artist(tag: Option<&lofty::tag::Tag>) -> String {
    resolve_joined_strings(tag, &[ItemKey::AlbumArtist, ItemKey::AlbumArtists])
}

fn resolve_album(tag: Option<&lofty::tag::Tag>) -> String {
    tag.and_then(|value| value.album())
        .map(|value| value.trim().to_string())
        .filter(|value| !value.is_empty())
        .unwrap_or_default()
}

fn resolve_genre(tag: Option<&lofty::tag::Tag>) -> String {
    tag.and_then(|value| value.genre())
        .map(|value| value.trim().to_string())
        .filter(|value| !value.is_empty())
        .unwrap_or_default()
}

fn resolve_year(tag: Option<&lofty::tag::Tag>) -> u32 {
    tag.and_then(|value| value.date())
        .map(|value| u32::from(value.year))
        .unwrap_or_default()
}

fn resolve_comment(tag: Option<&lofty::tag::Tag>) -> String {
    resolve_joined_strings(tag, &[ItemKey::Comment])
}

fn resolve_joined_strings(tag: Option<&lofty::tag::Tag>, keys: &[ItemKey]) -> String {
    let Some(tag) = tag else {
        return String::new();
    };

    let mut values = Vec::new();

    for key in keys {
        for value in tag.get_strings(*key) {
            let trimmed = value.trim();

            if !trimmed.is_empty() && !values.iter().any(|existing| existing == trimmed) {
                values.push(trimmed.to_string());
            }
        }
    }

    values.join(", ")
}

fn resolve_bitrate(properties: &lofty::properties::FileProperties) -> u32 {
    properties
        .audio_bitrate()
        .or_else(|| properties.overall_bitrate())
        .map(|value| value.saturating_mul(1_000))
        .unwrap_or_default()
}

fn resolve_artwork(
    tag: Option<&lofty::tag::Tag>,
    artwork: &mut impl FnMut(&str, &[u8]) -> String,
) -> String {
    let Some(tag) = tag else {
        return String::new();
    };

    let picture = tag
        .pictures()
        .iter()
        .find(|picture| picture.pic_type() == PictureType::CoverFront)
        .or_else(|| tag.pictures().first());

    let Some(picture) = picture else {
        return String::new();
    };

    let mime_type = picture
        .mime_type()
        .map(|value| value.as_str())
        .unwrap_or("image/jpeg");
    artwork(mime_type, picture.data())
}

pub(crate) fn encode_artwork(mime: &str, bytes: &[u8]) -> String {
    format!("data:{mime};base64,{}", BASE64_STANDARD.encode(bytes))
}

fn resolve_format(path: &Path) -> String {
    path.extension()
        .map(|value| value.to_string_lossy().trim().to_uppercase())
        .filter(|value| !value.is_empty())
        .unwrap_or_default()
}

fn path_stem(file_name: &str) -> Option<String> {
    let stem = file_name
        .rsplit_once('.')
        .map(|(value, _)| value)
        .unwrap_or(file_name)
        .trim();

    if stem.is_empty() {
        None
    } else {
        Some(stem.to_string())
    }
}

fn sanitize_title(value: String) -> String {
    let trimmed = value.trim();

    if trimmed.is_empty() {
        String::from("Untitled")
    } else {
        trimmed.to_string()
    }
}

#[cfg(test)]
mod tests {
    #[test]
    fn community_features_structured_artists_override_display_credit_and_album_artist() {
        use lofty::prelude::ItemKey;
        use lofty::tag::{Tag, TagType};
        let mut tag = Tag::new(TagType::VorbisComments);
        tag.insert_text(ItemKey::TrackArtist, "Alice feat. Bob".into());
        tag.insert_text(ItemKey::TrackArtists, "Alice; Bob".into());
        tag.insert_text(ItemKey::AlbumArtist, "Various Artists".into());
        assert_eq!(super::resolve_artists(Some(&tag)), ["Alice", "Bob"]);
        assert_eq!(super::resolve_artist(Some(&tag)), "Alice, Bob");
    }
    use super::*;
    use crate::dsd_container::tests::{dsf_bytes, temp_path};
    use id3::{frame::Picture, Version};
    use std::env;
    use uuid::Uuid;

    #[test]
    fn parse_audio_metadata_returns_structured_errors() {
        let path = env::temp_dir().join(format!("ofplayer-missing-audio-{}.wav", Uuid::new_v4()));

        let error = parse_audio_metadata(ParseAudioMetadataRequest {
            path: path.to_string_lossy().to_string(),
            file_name: Some(String::from("Missing.wav")),
        })
        .expect_err("missing files should return a structured metadata error");

        assert_eq!(error.code, "metadata_file_unavailable");
        assert_eq!(error.file_name, "Missing.wav");
        assert_eq!(error.path, path.display().to_string());
        assert!(!error.recoverable);
        assert!(error.source.contains("not available"));
    }

    #[test]
    fn dsf_id3v24_title_year_and_front_cover_are_preserved() {
        let path = temp_path("dsf");
        let mut tag = Id3Tag::new();
        tag.set_title("Tagged DSD");
        tag.set_artist("Synthetic Artist");
        tag.set_album("Synthetic Album");
        tag.set_text("TDRC", "2025-09-25");
        tag.add_frame(Picture {
            mime_type: "image/png".into(),
            picture_type: Id3PictureType::CoverFront,
            description: String::new(),
            data: vec![137, 80, 78, 71],
        });
        let mut tag_bytes = Vec::new();
        tag.write_to(&mut tag_bytes, Version::Id3v24).unwrap();
        let mut dsf = dsf_bytes(2_822_400, 32_768, &[vec![0x69; 4096]]);
        let offset = dsf.len() as u64;
        dsf.extend(tag_bytes);
        let total = dsf.len() as u64;
        dsf[12..20].copy_from_slice(&total.to_le_bytes());
        dsf[20..28].copy_from_slice(&offset.to_le_bytes());
        fs::write(&path, dsf).unwrap();
        let value = parse_audio_metadata(ParseAudioMetadataRequest {
            path: path.display().to_string(),
            file_name: Some("fallback.dsf".into()),
        })
        .unwrap();
        assert_eq!(value.title, "Tagged DSD");
        assert_eq!(value.artist, "Synthetic Artist");
        assert_eq!(value.album, "Synthetic Album");
        assert_eq!(value.year, 2025);
        assert_eq!(value.sample_rate, 2_822_400);
        assert_eq!(value.metadata_version, CURRENT_TRACK_METADATA_VERSION);
        assert_eq!(value.artwork, "data:image/png;base64,iVBORw==");
        fs::remove_file(path).unwrap();
    }

    #[test]
    fn invalid_dsf_never_becomes_recoverable_metadata() {
        let path = temp_path("dsf");
        fs::write(&path, b"BAD CONTAINER").unwrap();
        let error = parse_audio_metadata(ParseAudioMetadataRequest {
            path: path.display().to_string(),
            file_name: None,
        })
        .unwrap_err();
        assert_eq!(error.code, "metadata_read_failed");
        assert!(!error.recoverable);
        fs::remove_file(path).unwrap();
    }
}
