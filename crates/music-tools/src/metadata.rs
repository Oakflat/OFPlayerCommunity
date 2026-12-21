//! Bounded metadata reporting. Pictures and binary tag values are summarized,
//! never embedded in the worker's JSON or decoded into images.
use crate::{ToolContext, ToolRequest};
use lofty::{
    config::ParseOptions,
    file::TaggedFile,
    prelude::{Accessor, AudioFile, ItemKey, TaggedFileExt},
    probe::Probe,
    tag::{ItemValue, Tag},
};
use serde_json::{json, Value};
use std::{
    fs,
    path::{Path, PathBuf},
};

const MAX_TAG_ITEMS: usize = 256;
const MAX_ARTWORK: usize = 16;
const MAX_VALUE_BYTES: usize = 8 * 1024;

pub(crate) fn bounded(value: &str, limit: usize) -> String {
    if value.len() <= limit {
        return value.to_string();
    }
    let mut end = limit.saturating_sub(3);
    while !value.is_char_boundary(end) {
        end -= 1;
    }
    format!("{}…", &value[..end])
}

pub(crate) fn checked_audio_path(raw: &str) -> Result<PathBuf, String> {
    let path = crate::local_path(raw)?;
    let metadata =
        fs::metadata(&path).map_err(|error| format!("Cannot access audio file: {error}"))?;
    if !metadata.is_file() {
        return Err("Choose a regular audio file.".into());
    }
    fs::canonicalize(&path)
        .map(normal_path)
        .map_err(|error| format!("Cannot resolve audio path: {error}"))
}

pub(crate) fn normal_path(path: PathBuf) -> PathBuf {
    #[cfg(windows)]
    if let Some(raw) = path.to_str().and_then(|value| value.strip_prefix(r"\\?\")) {
        if raw.as_bytes().get(1) == Some(&b':') {
            return PathBuf::from(raw);
        }
    }
    path
}

fn read_file(
    path: &Path,
    artwork: bool,
    properties: bool,
    context: &ToolContext,
) -> Result<TaggedFile, String> {
    context.check_cancelled()?;
    // Lofty's allocation limit also bounds individual embedded tag/picture buffers.
    let options = ParseOptions::new()
        .read_cover_art(artwork)
        .read_properties(properties);
    let tagged = Probe::open(path)
        .map_err(|error| format!("Cannot open audio metadata: {error}"))?
        .guess_file_type()
        .map_err(|error| format!("Cannot detect the audio container: {error}"))?
        .options(options)
        .read()
        .map_err(|error| format!("Cannot read audio metadata: {error}"))?;
    context.check_cancelled()?;
    Ok(tagged)
}

fn tag_value(tag: Option<&Tag>, key: ItemKey) -> Option<String> {
    tag.and_then(|tag| tag.get_string(key))
        .filter(|value| !value.trim().is_empty())
        .map(|value| bounded(value, MAX_VALUE_BYTES))
}

#[derive(Debug, Default)]
pub(crate) struct NamingMetadata {
    pub title: Option<String>,
    pub artist: Option<String>,
    pub album_artist: Option<String>,
    pub album: Option<String>,
    pub genre: Option<String>,
    pub year: Option<u32>,
    pub track: Option<u32>,
    pub disc: Option<u32>,
}

fn naming_metadata(tag: Option<&Tag>) -> NamingMetadata {
    NamingMetadata {
        title: tag
            .and_then(|t| t.title())
            .filter(|v| !v.trim().is_empty())
            .map(|v| bounded(&v, MAX_VALUE_BYTES)),
        artist: tag
            .and_then(|t| t.artist())
            .filter(|v| !v.trim().is_empty())
            .map(|v| bounded(&v, MAX_VALUE_BYTES)),
        album_artist: tag_value(tag, ItemKey::AlbumArtist),
        album: tag
            .and_then(|t| t.album())
            .filter(|v| !v.trim().is_empty())
            .map(|v| bounded(&v, MAX_VALUE_BYTES)),
        genre: tag
            .and_then(|t| t.genre())
            .filter(|v| !v.trim().is_empty())
            .map(|v| bounded(&v, MAX_VALUE_BYTES)),
        year: tag.and_then(|t| t.date()).map(|date| u32::from(date.year)),
        track: tag.and_then(|t| t.track()),
        disc: tag.and_then(|t| t.disk()),
    }
}

pub(crate) fn read_naming(path: &Path, context: &ToolContext) -> Result<NamingMetadata, String> {
    let tagged = read_file(path, false, false, context)?;
    Ok(naming_metadata(
        tagged.primary_tag().or_else(|| tagged.first_tag()),
    ))
}

type TagReport = (Vec<Value>, Vec<Value>, Vec<String>);

fn tag_report(file: &TaggedFile, context: &ToolContext) -> Result<TagReport, String> {
    let mut tags = Vec::new();
    let mut artwork = Vec::new();
    let mut warnings = Vec::new();
    let mut truncated_tags = false;
    let mut truncated_artwork = false;
    let mut truncated_values = false;
    for tag in file.tags() {
        context.check_cancelled()?;
        let kind = format!("{:?}", tag.tag_type());
        for item in tag.items() {
            context.check_cancelled()?;
            if tags.len() >= MAX_TAG_ITEMS {
                truncated_tags = true;
                break;
            }
            let value = match item.value() {
                ItemValue::Text(value) | ItemValue::Locator(value) => {
                    truncated_values |= value.len() > MAX_VALUE_BYTES;
                    Value::String(bounded(value, MAX_VALUE_BYTES))
                }
                ItemValue::Binary(bytes) => json!({"binary":true,"sizeBytes":bytes.len()}),
            };
            tags.push(json!({"key":bounded(&format!("{:?}",item.key()),256),"value":value,"tagType":kind}));
        }
        for picture in tag.pictures() {
            context.check_cancelled()?;
            if artwork.len() >= MAX_ARTWORK {
                truncated_artwork = true;
                break;
            }
            artwork.push(json!({
                "mimeType":picture.mime_type().map(|mime| mime.to_string()),
                "pictureType":format!("{:?}",picture.pic_type()),
                "description":picture.description().map(|value| bounded(value,1024)),
                "sizeBytes":picture.data().len(),
            }));
        }
    }
    if truncated_tags {
        warnings.push("Tag output is limited to 256 values.".into());
    }
    if truncated_values {
        warnings.push("Long tag values were truncated to 8 KiB.".into());
    }
    if truncated_artwork {
        warnings.push("Artwork metadata is limited to 16 entries.".into());
    }
    Ok((tags, artwork, warnings))
}

pub fn execute(request: &ToolRequest, context: &ToolContext) -> Result<Value, String> {
    if request.operation != "run" {
        return Err("Audio metadata is read only; use the run operation.".into());
    }
    if request.paths.len() != 1 || request.text.is_some() {
        return Err("Choose one local audio file.".into());
    }
    let path = checked_audio_path(&request.paths[0])?;
    context.progress(None, "Reading audio metadata");
    let file = read_file(&path, true, true, context)?;
    let tag = file.primary_tag().or_else(|| file.first_tag());
    let naming = naming_metadata(tag);
    let properties = file.properties();
    let (tags, artwork, warnings) = tag_report(&file, context)?;
    let common = json!({
        "title":naming.title,"artist":naming.artist,"albumArtist":naming.album_artist,
        "album":naming.album,"genre":naming.genre,"year":naming.year,
        "track":naming.track,"trackTotal":tag.and_then(|tag| tag.track_total()),
        "disc":naming.disc,"discTotal":tag.and_then(|tag| tag.disk_total()),
        "composer":tag_value(tag,ItemKey::Composer),"lyricist":tag_value(tag,ItemKey::Lyricist),
        "comment":tag.and_then(|tag| tag.comment()).map(|value| bounded(&value,MAX_VALUE_BYTES)),
    });
    context.check_cancelled()?;
    Ok(json!({"summary":"Audio metadata read","data":{
        "path":path,"fileName":path.file_name().map(|value|value.to_string_lossy()),
        "fileSize":fs::metadata(&path).map_err(|error|error.to_string())?.len(),
        "format":format!("{:?}",file.file_type()),"common":common,"tags":tags,"artwork":artwork,
        "properties":{"durationSeconds":properties.duration().as_secs_f64(),
            "sampleRate":properties.sample_rate(),"channels":properties.channels(),"bitDepth":properties.bit_depth(),
            "audioBitrateKbps":properties.audio_bitrate(),"overallBitrateKbps":properties.overall_bitrate()}
    },"outputs":[],"warnings":warnings}))
}

#[cfg(test)]
pub(crate) mod tests {
    use super::*;

    pub(crate) fn wav_fixture() -> Vec<u8> {
        let data_size = 160u32;
        let mut bytes = Vec::new();
        bytes.extend(b"RIFF");
        bytes.extend((36 + data_size).to_le_bytes());
        bytes.extend(b"WAVEfmt ");
        bytes.extend(16u32.to_le_bytes());
        bytes.extend(1u16.to_le_bytes());
        bytes.extend(1u16.to_le_bytes());
        bytes.extend(8000u32.to_le_bytes());
        bytes.extend(16000u32.to_le_bytes());
        bytes.extend(2u16.to_le_bytes());
        bytes.extend(16u16.to_le_bytes());
        bytes.extend(b"data");
        bytes.extend(data_size.to_le_bytes());
        bytes.resize(44 + data_size as usize, 0);
        bytes
    }

    #[test]
    fn wav_properties_are_read_only_and_missing_tags_are_null() {
        let directory = tempfile::tempdir().unwrap();
        let path = directory.path().join("fixture.wav");
        let bytes = wav_fixture();
        fs::write(&path, &bytes).unwrap();
        let request = serde_json::from_value(
            json!({"id":"metadata","tool":"audio-metadata-viewer","paths":[path]}),
        )
        .unwrap();
        let result = execute(&request, &ToolContext::default()).unwrap();
        assert_eq!(result["data"]["properties"]["sampleRate"], 8000);
        assert_eq!(result["data"]["properties"]["channels"], 1);
        assert_eq!(result["data"]["properties"]["bitDepth"], 16);
        assert!(result["data"]["common"]["title"].is_null());
        assert_eq!(fs::read(&path).unwrap(), bytes);
        assert!(result["data"]["artwork"].as_array().unwrap().is_empty());
    }

    #[test]
    fn truncation_keeps_utf8_and_within_limit() {
        let value = "歌词".repeat(10_000);
        let bounded = bounded(&value, MAX_VALUE_BYTES);
        assert!(bounded.len() <= MAX_VALUE_BYTES);
        assert!(bounded.ends_with('…'));
    }

    #[test]
    fn refuses_directory_and_unknown_container() {
        let directory = tempfile::tempdir().unwrap();
        assert!(checked_audio_path(&directory.path().to_string_lossy()).is_err());
        let path = directory.path().join("fake.mp3");
        fs::write(&path, b"not audio").unwrap();
        let request = serde_json::from_value(
            json!({"id":"fake","tool":"audio-metadata-viewer","paths":[path]}),
        )
        .unwrap();
        assert!(execute(&request, &ToolContext::default()).is_err());
    }

    #[test]
    fn artwork_and_binary_values_are_bounded_summaries() {
        use lofty::{
            file::FileType,
            picture::{MimeType, Picture, PictureType},
            properties::FileProperties,
            tag::{TagItem, TagType},
        };
        let mut tag = Tag::new(TagType::Id3v2);
        tag.insert_unchecked(TagItem::new(
            ItemKey::Comment,
            ItemValue::Binary(vec![0xab; 128 * 1024]),
        ));
        for _ in 0..300 {
            tag.push_unchecked(TagItem::new(
                ItemKey::TrackTitle,
                ItemValue::Text("value".into()),
            ));
        }
        for _ in 0..17 {
            tag.push_picture(
                Picture::unchecked(vec![0xab; 128 * 1024])
                    .mime_type(MimeType::Png)
                    .pic_type(PictureType::CoverFront)
                    .description("Cover")
                    .build(),
            );
        }
        let file = TaggedFile::new(FileType::Wav, FileProperties::default(), vec![tag]);
        let (tags, artwork, warnings) = tag_report(&file, &ToolContext::default()).unwrap();
        assert_eq!(tags.len(), 256);
        assert_eq!(artwork.len(), 16);
        assert_eq!(tags[0]["value"]["sizeBytes"], 128 * 1024);
        assert_eq!(artwork[0]["sizeBytes"], 128 * 1024);
        assert!(artwork[0].get("data").is_none());
        assert!(
            serde_json::to_vec(&json!({"tags":tags,"artwork":artwork}))
                .unwrap()
                .len()
                < 40_000
        );
        assert!(warnings.iter().any(|warning| warning.contains("256")));
        assert!(warnings.iter().any(|warning| warning.contains("16")));
    }
}
