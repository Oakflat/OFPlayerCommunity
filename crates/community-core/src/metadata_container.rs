//! Metadata fallback for CAF and Matroska audio when Lofty cannot read the container.
//! Symphonia is already the playback decoder; use its container and codec registries
//! so a readable tag alone cannot make an unsupported codec look playable.

use crate::metadata::ParsedAudioMetadata;
use std::{
    fs,
    io::{Read, Seek, SeekFrom},
    path::Path,
    time::{Duration, Instant},
};
use symphonia::{
    core::{
        codecs::DecoderOptions,
        errors::Error as SymphoniaError,
        formats::FormatOptions,
        io::MediaSourceStream,
        meta::{
            MetadataBuilder, MetadataOptions, MetadataRevision, StandardTagKey, StandardVisualKey,
            Tag, Value, Visual,
        },
        probe::Hint,
    },
    default::{get_codecs, get_probe},
};

const METADATA_VERSION: u32 = 5;
const MAX_ARTWORK_BYTES: usize = 8 * 1024 * 1024;
const MAX_DURATION_SCAN_PACKETS: usize = 16_000;
const MAX_DURATION_SCAN_BYTES: usize = 32 * 1024 * 1024;
const MAX_DURATION_SCAN_TIME: Duration = Duration::from_millis(250);
const MAX_CAF_INFO_BYTES: u64 = 64 * 1024;
const MAX_EBML_ELEMENTS: usize = 4096;
const MAX_EBML_METADATA_BYTES: usize = MAX_ARTWORK_BYTES + 64 * 1024;

pub(crate) fn parse_symphonia_container(
    path: &Path,
    file_name: &str,
) -> Result<ParsedAudioMetadata, String> {
    let file =
        fs::File::open(path).map_err(|error| format!("Cannot open audio container: {error}"))?;
    let size = file
        .metadata()
        .map_err(|error| format!("Cannot read audio file size: {error}"))?
        .len();
    parse_symphonia_source(
        path,
        file_name,
        size,
        file,
        &mut crate::metadata::encode_artwork,
    )
}

pub(crate) fn parse_symphonia_source(
    path: &Path,
    file_name: &str,
    file_size: u64,
    mut file: impl symphonia::core::io::MediaSource + 'static,
    artwork: &mut impl FnMut(&str, &[u8]) -> String,
) -> Result<ParsedAudioMetadata, String> {
    let extension = path
        .extension()
        .and_then(|value| value.to_str())
        .unwrap_or_default()
        .to_ascii_lowercase();
    if !matches!(extension.as_str(), "caf" | "mka") {
        return Err(String::from(
            "Only CAF and Matroska audio use this metadata fallback.",
        ));
    }

    let supplemental = if extension == "caf" {
        read_caf_info(&mut file, file_size)
    } else {
        read_mka_metadata(&mut file, file_size)
    };
    file.seek(SeekFrom::Start(0)).map_err(|e| e.to_string())?;
    let mut hint = Hint::new();
    hint.with_extension(&extension);
    let source = MediaSourceStream::new(Box::new(file), Default::default());
    let mut probed = get_probe()
        .format(
            &hint,
            source,
            &FormatOptions::default(),
            &MetadataOptions::default(),
        )
        .map_err(|error| format!("Cannot read audio container: {error}"))?;

    let track = probed
        .format
        .default_track()
        .ok_or("Audio container has no default track.")?;
    get_codecs()
        .make(&track.codec_params, &DecoderOptions::default())
        .map_err(|_| String::from("Default audio track uses an unsupported codec."))?;
    let (track_id, params) = (track.id, track.codec_params.clone());

    let mut revisions = Vec::new();
    if let Some(mut metadata) = probed.metadata.get() {
        if let Some(revision) = metadata.skip_to_latest() {
            revisions.push(revision.clone());
        }
    }
    if let Some(revision) = probed.format.metadata().skip_to_latest().cloned() {
        revisions.push(revision);
    }

    let mut duration = params
        .n_frames
        .zip(params.time_base)
        .map(|(frames, base)| time_seconds(base.calc_time(frames)))
        .unwrap_or_default();
    if duration <= 0.0 {
        let mut last_end = 0u64;
        let mut packets = 0usize;
        let mut scanned_bytes = 0usize;
        let started = Instant::now();
        let mut reached_eof = false;
        loop {
            match probed.format.next_packet() {
                Ok(packet) => {
                    if packet.track_id() == track_id {
                        last_end = last_end.max(packet.ts.saturating_add(packet.dur));
                    }
                    packets += 1;
                    scanned_bytes = scanned_bytes.saturating_add(packet.data.len());
                    if packets >= MAX_DURATION_SCAN_PACKETS
                        || scanned_bytes >= MAX_DURATION_SCAN_BYTES
                        || started.elapsed() >= MAX_DURATION_SCAN_TIME
                    {
                        break;
                    }
                }
                Err(SymphoniaError::IoError(error))
                    if error.kind() == std::io::ErrorKind::UnexpectedEof =>
                {
                    reached_eof = true;
                    break;
                }
                Err(error) => {
                    return Err(format!("Cannot finish reading audio container: {error}"))
                }
            }
        }
        if duration <= 0.0 {
            duration = scanned_duration_seconds(
                last_end,
                reached_eof,
                params.time_base,
                params.sample_rate,
            );
        }
        if let Some(revision) = probed.format.metadata().skip_to_latest().cloned() {
            revisions.push(revision);
        }
    }
    revisions.extend(supplemental);

    let tags = revisions
        .iter()
        .flat_map(|revision| revision.tags())
        .collect::<Vec<_>>();
    let file_stem = Path::new(file_name)
        .file_stem()
        .map(|value| value.to_string_lossy().trim().to_string())
        .filter(|value| !value.is_empty())
        .unwrap_or_else(|| String::from("Untitled"));
    let title = tag_text(&tags, StandardTagKey::TrackTitle, &["TITLE"]).unwrap_or(file_stem);
    let track_number_text = tag_text(
        &tags,
        StandardTagKey::TrackNumber,
        &["TRACKNUMBER", "PART_NUMBER"],
    );
    let disc_number_text = tag_text(&tags, StandardTagKey::DiscNumber, &["DISCNUMBER"]);
    let track_number = track_number_text
        .as_deref()
        .map(parse_first_number)
        .unwrap_or_default();
    let disc_number = disc_number_text
        .as_deref()
        .map(parse_first_number)
        .unwrap_or_default();
    let track_total = tag_text(
        &tags,
        StandardTagKey::TrackTotal,
        &["TRACKTOTAL", "TOTALTRACKS"],
    )
    .as_deref()
    .map(parse_first_number)
    .unwrap_or_else(|| {
        track_number_text
            .as_deref()
            .map(parse_second_number)
            .unwrap_or_default()
    });
    let disc_total = tag_text(
        &tags,
        StandardTagKey::DiscTotal,
        &["DISCTOTAL", "TOTALDISCS"],
    )
    .as_deref()
    .map(parse_first_number)
    .unwrap_or_else(|| {
        disc_number_text
            .as_deref()
            .map(parse_second_number)
            .unwrap_or_default()
    });
    let date = tag_text(&tags, StandardTagKey::Date, &["DATE", "YEAR"])
        .or_else(|| tag_text(&tags, StandardTagKey::ReleaseDate, &["RELEASE_DATE"]));

    Ok(ParsedAudioMetadata {
        title,
        artist: tag_text(&tags, StandardTagKey::Artist, &["ARTIST"]).unwrap_or_default(),
        legacy_artist: tag_text(&tags, StandardTagKey::Artist, &["ARTIST"]).unwrap_or_default(),
        artists: crate::catalog_browse::artist_names(
            tags.iter()
                .filter(|tag| {
                    tag.std_key == Some(StandardTagKey::Artist)
                        || tag.key.eq_ignore_ascii_case("ARTIST")
                })
                .map(|tag| tag.value.to_string())
                .collect::<Vec<_>>()
                .iter()
                .map(String::as_str),
        ),
        album_artist: tag_text(
            &tags,
            StandardTagKey::AlbumArtist,
            &["ALBUM_ARTIST", "ALBUMARTIST"],
        )
        .unwrap_or_default(),
        album: tag_text(&tags, StandardTagKey::Album, &["ALBUM"]).unwrap_or_default(),
        genre: tag_text(&tags, StandardTagKey::Genre, &["GENRE"]).unwrap_or_default(),
        year: date
            .as_deref()
            .and_then(|text| text.get(..4))
            .and_then(|year| year.parse().ok())
            .unwrap_or_default(),
        track_number,
        track_total,
        disc_number,
        disc_total,
        composer: tag_text(&tags, StandardTagKey::Composer, &["COMPOSER"]).unwrap_or_default(),
        lyricist: tag_text(&tags, StandardTagKey::Lyricist, &["LYRICIST"]).unwrap_or_default(),
        comment: tag_text(&tags, StandardTagKey::Comment, &["COMMENT", "DESCRIPTION"])
            .unwrap_or_default(),
        duration,
        file_size,
        format: extension.to_ascii_uppercase(),
        bitrate: 0,
        sample_rate: params.sample_rate.unwrap_or_default(),
        bit_depth: params.bits_per_sample.unwrap_or_default(),
        artwork: resolve_artwork(&revisions, artwork),
        metadata_version: METADATA_VERSION,
    })
}

fn time_seconds(time: symphonia::core::units::Time) -> f64 {
    time.seconds as f64 + time.frac
}

// Symphonia 0.5.5 demuxes CAF audio but does not expose its `info` chunk.
// Read only that small metadata chunk; never load the audio `data` chunk.
fn read_caf_info(file: &mut (impl Read + Seek), file_size: u64) -> Option<MetadataRevision> {
    file.seek(SeekFrom::Start(0)).ok()?;
    let mut magic = [0u8; 4];
    file.read_exact(&mut magic).ok()?;
    if &magic != b"caff" {
        return None;
    }
    let mut offset = 8u64;
    for _ in 0..4096 {
        if offset.checked_add(12)? > file_size {
            return None;
        }
        file.seek(SeekFrom::Start(offset)).ok()?;
        let mut header = [0u8; 12];
        file.read_exact(&mut header).ok()?;
        let size = u64::from_be_bytes(header[4..12].try_into().ok()?);
        let next = offset.checked_add(12)?.checked_add(size)?;
        if next > file_size {
            return None;
        }
        if &header[..4] == b"info" {
            if !(4..=MAX_CAF_INFO_BYTES).contains(&size) {
                return None;
            }
            let mut info = vec![0u8; size as usize];
            file.read_exact(&mut info).ok()?;
            let count = u32::from_be_bytes(info[..4].try_into().ok()?);
            if count > 256 {
                return None;
            }
            let mut fields = info[4..].split(|byte| *byte == 0);
            let mut metadata = MetadataBuilder::new();
            for _ in 0..count {
                let key = std::str::from_utf8(fields.next()?).ok()?.trim();
                let value = std::str::from_utf8(fields.next()?).ok()?.trim();
                if !key.is_empty() && !value.is_empty() {
                    metadata.add_tag(Tag::new(None, key, Value::String(value.to_string())));
                }
            }
            return Some(metadata.metadata());
        }
        offset = next;
    }
    None
}

#[derive(Clone, Copy)]
struct EbmlElement {
    id: u32,
    start: u64,
    end: u64,
}

fn read_ebml_element(
    file: &mut (impl Read + Seek),
    offset: u64,
    parent_end: u64,
) -> Option<EbmlElement> {
    if offset >= parent_end {
        return None;
    }
    file.seek(SeekFrom::Start(offset)).ok()?;
    let mut first = [0u8; 1];
    file.read_exact(&mut first).ok()?;
    let id_len = first[0].leading_zeros() as usize + 1;
    if id_len > 4 || offset.checked_add(id_len as u64)? >= parent_end {
        return None;
    }
    let mut id = u32::from(first[0]);
    for _ in 1..id_len {
        file.read_exact(&mut first).ok()?;
        id = (id << 8) | u32::from(first[0]);
    }
    file.read_exact(&mut first).ok()?;
    let size_len = first[0].leading_zeros() as usize + 1;
    if size_len > 8 {
        return None;
    }
    let mut size = u64::from(first[0]) & ((1u64 << (8 - size_len)) - 1);
    for _ in 1..size_len {
        file.read_exact(&mut first).ok()?;
        size = (size << 8) | u64::from(first[0]);
    }
    let start = offset.checked_add((id_len + size_len) as u64)?;
    if start > parent_end {
        return None;
    }
    let unknown_size = size == ((1u64 << (7 * size_len)) - 1);
    let end = if unknown_size {
        parent_end
    } else {
        start.checked_add(size)?
    };
    (end <= parent_end).then_some(EbmlElement { id, start, end })
}

struct EbmlBudget {
    elements: usize,
    metadata_bytes: usize,
}

fn ebml_children(
    file: &mut (impl Read + Seek),
    start: u64,
    end: u64,
    budget: &mut EbmlBudget,
) -> Vec<EbmlElement> {
    let mut children = Vec::new();
    let mut offset = start;
    while offset < end && budget.elements > 0 {
        let Some(element) = read_ebml_element(file, offset, end) else {
            break;
        };
        if element.end <= offset {
            break;
        }
        budget.elements -= 1;
        offset = element.end;
        children.push(element);
    }
    children
}

fn ebml_text(
    file: &mut (impl Read + Seek),
    element: EbmlElement,
    budget: &mut EbmlBudget,
) -> Option<String> {
    let len = usize::try_from(element.end.checked_sub(element.start)?).ok()?;
    if len == 0 || len > MAX_CAF_INFO_BYTES as usize || len > budget.metadata_bytes {
        return None;
    }
    budget.metadata_bytes -= len;
    let mut bytes = vec![0u8; len];
    file.seek(SeekFrom::Start(element.start)).ok()?;
    file.read_exact(&mut bytes).ok()?;
    let text = std::str::from_utf8(&bytes)
        .ok()?
        .trim_matches('\0')
        .trim()
        .to_string();
    (!text.is_empty()).then_some(text)
}

fn ebml_unsigned(
    file: &mut (impl Read + Seek),
    element: EbmlElement,
    budget: &mut EbmlBudget,
) -> Option<u64> {
    let len = usize::try_from(element.end.checked_sub(element.start)?).ok()?;
    if len == 0 || len > 8 || len > budget.metadata_bytes {
        return None;
    }
    budget.metadata_bytes -= len;
    let mut bytes = [0u8; 8];
    file.seek(SeekFrom::Start(element.start)).ok()?;
    file.read_exact(&mut bytes[8 - len..]).ok()?;
    Some(u64::from_be_bytes(bytes))
}

fn targets_other_item(
    file: &mut (impl Read + Seek),
    targets: EbmlElement,
    budget: &mut EbmlBudget,
) -> bool {
    ebml_children(file, targets.start, targets.end, budget)
        .into_iter()
        .any(|field| {
            // TargetType and TargetTypeValue describe a tag's scope, not a
            // particular track. Zero UIDs also mean "all" in Matroska.
            matches!(field.id, 0x63c5 | 0x63c9 | 0x63c4 | 0x63c6)
                && ebml_unsigned(file, field, budget)
                    .map(|uid| uid != 0)
                    .unwrap_or(true)
        })
}

fn read_mka_metadata(
    mut file: &mut (impl Read + Seek),
    file_size: u64,
) -> Option<MetadataRevision> {
    let mut budget = EbmlBudget {
        elements: MAX_EBML_ELEMENTS,
        metadata_bytes: MAX_EBML_METADATA_BYTES,
    };
    let root = ebml_children(&mut file, 0, file_size, &mut budget);
    let segment = root.into_iter().find(|element| element.id == 0x1853_8067)?;
    let mut metadata = MetadataBuilder::new();
    let mut kept_artwork = false;
    for element in ebml_children(&mut file, segment.start, segment.end, &mut budget) {
        match element.id {
            0x1549_a966 => {
                for field in ebml_children(&mut file, element.start, element.end, &mut budget) {
                    if field.id == 0x7ba9 {
                        if let Some(title) = ebml_text(&mut file, field, &mut budget) {
                            metadata.add_tag(Tag::new(None, "TITLE", Value::String(title)));
                        }
                    }
                }
            }
            0x1254_c367 => {
                for tag in ebml_children(&mut file, element.start, element.end, &mut budget) {
                    if tag.id != 0x7373 {
                        continue;
                    }
                    let tag_children = ebml_children(&mut file, tag.start, tag.end, &mut budget);
                    let targeted = tag_children
                        .iter()
                        .filter(|field| field.id == 0x63c0)
                        .any(|targets| targets_other_item(&mut file, *targets, &mut budget));
                    if targeted {
                        continue;
                    }
                    for simple in tag_children {
                        if simple.id != 0x67c8 {
                            continue;
                        }
                        let mut key = None;
                        let mut value = None;
                        for field in ebml_children(&mut file, simple.start, simple.end, &mut budget)
                        {
                            match field.id {
                                0x45a3 => key = ebml_text(&mut file, field, &mut budget),
                                0x4487 => value = ebml_text(&mut file, field, &mut budget),
                                _ => {}
                            }
                        }
                        if let (Some(key), Some(value)) = (key, value) {
                            metadata.add_tag(Tag::new(None, &key, Value::String(value)));
                        }
                    }
                }
            }
            0x1941_a469 => {
                for attachment in ebml_children(&mut file, element.start, element.end, &mut budget)
                {
                    if attachment.id != 0x61a7 {
                        continue;
                    }
                    if kept_artwork {
                        break;
                    }
                    let mut mime = None;
                    let mut image = None;
                    for field in
                        ebml_children(&mut file, attachment.start, attachment.end, &mut budget)
                    {
                        match field.id {
                            0x4660 => mime = ebml_text(&mut file, field, &mut budget),
                            0x465c => {
                                let len =
                                    usize::try_from(field.end.saturating_sub(field.start)).ok()?;
                                if len > 0
                                    && len <= MAX_ARTWORK_BYTES
                                    && len <= budget.metadata_bytes
                                {
                                    budget.metadata_bytes -= len;
                                    let mut data = vec![0u8; len];
                                    file.seek(SeekFrom::Start(field.start)).ok()?;
                                    file.read_exact(&mut data).ok()?;
                                    image = Some(data.into_boxed_slice());
                                }
                            }
                            _ => {}
                        }
                    }
                    if let (Some(media_type), Some(data)) = (mime, image) {
                        if media_type.starts_with("image/") {
                            metadata.add_visual(Visual {
                                media_type,
                                dimensions: None,
                                bits_per_pixel: None,
                                color_mode: None,
                                usage: Some(StandardVisualKey::FrontCover),
                                tags: Vec::new(),
                                data,
                            });
                            kept_artwork = true;
                        }
                    }
                }
            }
            _ => {}
        }
    }
    Some(metadata.metadata())
}

fn scanned_duration_seconds(
    last_end: u64,
    reached_eof: bool,
    time_base: Option<symphonia::core::units::TimeBase>,
    sample_rate: Option<u32>,
) -> f64 {
    if !reached_eof {
        return 0.0;
    }
    if let Some(base) = time_base {
        time_seconds(base.calc_time(last_end))
    } else if let Some(rate) = sample_rate.filter(|rate| *rate > 0) {
        last_end as f64 / f64::from(rate)
    } else {
        0.0
    }
}

fn tag_text(tags: &[&Tag], standard: StandardTagKey, aliases: &[&str]) -> Option<String> {
    tags.iter().find_map(|tag| {
        if tag.std_key != Some(standard)
            && !aliases.iter().any(|key| tag.key.eq_ignore_ascii_case(key))
        {
            return None;
        }
        let text = match &tag.value {
            Value::String(value) => value.trim().to_string(),
            Value::UnsignedInt(value) => value.to_string(),
            Value::SignedInt(value) => value.to_string(),
            _ => return None,
        };
        (!text.is_empty()).then_some(text)
    })
}

fn parse_first_number(value: &str) -> u32 {
    value
        .split('/')
        .next()
        .unwrap_or_default()
        .trim()
        .parse()
        .unwrap_or_default()
}

fn parse_second_number(value: &str) -> u32 {
    value
        .split_once('/')
        .map(|(_, total)| parse_first_number(total))
        .unwrap_or_default()
}

fn resolve_artwork(
    revisions: &[MetadataRevision],
    artwork: &mut impl FnMut(&str, &[u8]) -> String,
) -> String {
    let picture = revisions
        .iter()
        .flat_map(|revision| revision.visuals())
        .filter(|visual| {
            visual.media_type.starts_with("image/")
                && !visual.data.is_empty()
                && visual.data.len() <= MAX_ARTWORK_BYTES
        })
        .max_by_key(|visual| visual.usage == Some(StandardVisualKey::FrontCover));
    picture
        .map(|visual| artwork(&visual.media_type, &visual.data))
        .unwrap_or_default()
}

#[cfg(test)]
mod tests {
    use super::*;
    use base64::{engine::general_purpose::STANDARD as BASE64_STANDARD, Engine as _};
    use symphonia::core::meta::Tag;

    #[test]
    fn metadata_mapping_keeps_known_and_raw_tags_distinct() {
        let tags = [
            Tag::new(None, "TITLE", Value::String(String::from("Synthetic song"))),
            Tag::new(
                Some(StandardTagKey::TrackNumber),
                "PART_NUMBER",
                Value::String(String::from("2/9")),
            ),
        ];
        let tags = tags.iter().collect::<Vec<_>>();
        assert_eq!(
            tag_text(&tags, StandardTagKey::TrackTitle, &["TITLE"]).as_deref(),
            Some("Synthetic song")
        );
        assert_eq!(
            parse_first_number(&tag_text(&tags, StandardTagKey::TrackNumber, &[]).unwrap()),
            2
        );
        assert_eq!(parse_second_number("2/9"), 9);
    }

    #[test]
    fn scan_budget_never_turns_partial_timestamp_into_full_duration() {
        use symphonia::core::units::TimeBase;
        let base = Some(TimeBase::new(1, 44_100));
        assert_eq!(
            scanned_duration_seconds(2_000, false, base, Some(44_100)),
            0.0
        );
        assert!(scanned_duration_seconds(2_000, true, base, Some(44_100)) > 0.04);
    }

    #[test]
    fn ebml_eight_byte_sizes_are_bounded_without_shift_overflow() {
        let root =
            std::env::temp_dir().join(format!("ofplayer-ebml-size-{}", uuid::Uuid::new_v4()));
        fs::create_dir_all(&root).unwrap();
        let path = root.join("size.mka");
        for (size_bytes, expected_end) in [
            ([1, 0, 0, 0, 0, 0, 0, 5], 17),
            ([1, 255, 255, 255, 255, 255, 255, 255], 17),
        ] {
            let mut bytes = b"\x18\x53\x80\x67".to_vec();
            bytes.extend_from_slice(&size_bytes);
            bytes.extend_from_slice(&[0; 5]);
            fs::write(&path, bytes).unwrap();
            let mut file = fs::File::open(&path).unwrap();
            let element = read_ebml_element(&mut file, 0, 17).unwrap();
            assert_eq!(element.start, 12);
            assert_eq!(element.end, expected_end);
        }
        let _ = fs::remove_dir_all(root);
    }

    #[test]
    fn descriptive_tag_target_and_zero_uid_remain_global() {
        let root =
            std::env::temp_dir().join(format!("ofplayer-ebml-target-{}", uuid::Uuid::new_v4()));
        fs::create_dir_all(&root).unwrap();
        let path = root.join("targets.mka");
        for (uid, expected_specific) in [(0u8, false), (7u8, true)] {
            let bytes = [
                0x63, 0xc0, 0x88, 0x68, 0xca, 0x81, 0x32, 0x63, 0xc5, 0x81, uid,
            ];
            fs::write(&path, bytes).unwrap();
            let mut file = fs::File::open(&path).unwrap();
            let target = read_ebml_element(&mut file, 0, bytes.len() as u64).unwrap();
            let mut budget = EbmlBudget {
                elements: 8,
                metadata_bytes: 32,
            };
            assert_eq!(
                targets_other_item(&mut file, target, &mut budget),
                expected_specific
            );
        }
        let _ = fs::remove_dir_all(root);
    }

    #[test]
    fn parses_distributable_caf_and_mka_audio_fixtures() {
        for (file_name, data, expected_title) in [
            (
                "tagged.caf",
                include_bytes!("../tests/fixtures/metadata-container-tagged.caf").as_slice(),
                "Synthetic CAF",
            ),
            (
                "tagged.mka",
                include_bytes!("../tests/fixtures/metadata-container-tagged.mka").as_slice(),
                "Synthetic MKA",
            ),
        ] {
            let root = std::env::temp_dir().join(format!(
                "ofplayer-metadata-container-{}",
                uuid::Uuid::new_v4()
            ));
            fs::create_dir_all(&root).unwrap();
            let path = root.join(file_name);
            fs::write(&path, data).unwrap();
            let metadata = parse_symphonia_container(&path, file_name).unwrap();
            assert_eq!(metadata.title, expected_title);
            assert_eq!(metadata.artist, "Offline Probe");
            assert_eq!(metadata.album, "Format Test");
            assert!(
                metadata.duration > 0.01,
                "{} must have a real duration",
                file_name
            );
            assert_eq!(metadata.sample_rate, 44_100);
            assert_eq!(metadata.metadata_version, METADATA_VERSION);
            if file_name.ends_with(".mka") {
                let (_, encoded) = metadata
                    .artwork
                    .split_once(",")
                    .expect("MKA cover must have a data URI");
                assert!(metadata.artwork.starts_with("data:image/png;base64,"));
                assert_eq!(
                    BASE64_STANDARD.decode(encoded).unwrap(),
                    include_bytes!("../tests/fixtures/metadata-container-cover.png")
                );
            }
            let _ = fs::remove_dir_all(&root);
        }
    }

    #[test]
    fn refuses_corrupt_container_and_other_extension() {
        let root =
            std::env::temp_dir().join(format!("ofplayer-metadata-bad-{}", uuid::Uuid::new_v4()));
        fs::create_dir_all(&root).unwrap();
        let bad = root.join("bad.mka");
        fs::write(&bad, b"not a Matroska file").unwrap();
        assert!(parse_symphonia_container(&bad, "bad.mka").is_err());
        let other = root.join("bad.wav");
        fs::write(&other, b"not a wave file").unwrap();
        assert!(parse_symphonia_container(&other, "bad.wav").is_err());
        let _ = fs::remove_dir_all(&root);
    }
}
