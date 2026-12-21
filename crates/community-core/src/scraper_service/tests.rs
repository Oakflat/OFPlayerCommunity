use super::artwork::{cache_artwork_in, validate_image};
use super::*;
use lofty::{
    config::WriteOptions,
    file::TaggedFileExt,
    picture::{Picture, PictureType},
    probe::Probe,
    tag::{Accessor, Tag, TagExt, TagType},
};
use std::fs;
use std::io::Cursor;

fn wav(path: &Path) {
    let mut data = b"RIFF".to_vec();
    data.extend(40u32.to_le_bytes());
    data.extend(b"WAVEfmt ");
    data.extend(16u32.to_le_bytes());
    data.extend(1u16.to_le_bytes()); // PCM
    data.extend(1u16.to_le_bytes());
    data.extend(8_000u32.to_le_bytes());
    data.extend(16_000u32.to_le_bytes());
    data.extend(2u16.to_le_bytes());
    data.extend(16u16.to_le_bytes());
    data.extend(b"data");
    data.extend(4u32.to_le_bytes());
    data.extend([0u8; 4]);
    fs::write(path, data).unwrap();
}

fn png() -> ScraperImage {
    let mut buffer = Cursor::new(Vec::new());
    image::DynamicImage::new_rgb8(3, 3)
        .write_to(&mut buffer, image::ImageFormat::Png)
        .unwrap();
    ScraperImage {
        bytes: buffer.into_inner(),
        format: ImageFormat::Png,
    }
}

#[test]
fn scraper_lofty_updates_requested_tags_and_preserves_others() {
    let directory = tempfile::tempdir().unwrap();
    let path = directory.path().join("fixture.wav");
    wav(&path);
    let cover = png();
    let mut tag = Tag::new(TagType::Id3v2);
    tag.set_title("Old title".into());
    tag.set_comment("Keep this comment".into());
    let back = Picture::unchecked(cover.bytes.clone())
        .pic_type(PictureType::CoverBack)
        .mime_type(lofty::picture::MimeType::Png)
        .build();
    tag.push_picture(back);
    tag.save_to_path(&path, WriteOptions::default()).unwrap();
    let candidate = TrackCandidate {
        title: "New title".into(),
        artist: "Artist".into(),
        ..Default::default()
    };
    writeback::stage_tags(&path, &candidate, Some(&cover))
        .unwrap()
        .commit(|| Ok(()))
        .unwrap();
    let tagged = Probe::open(&path).unwrap().read().unwrap();
    let tag = tagged.primary_tag().unwrap();
    assert_eq!(tag.title().as_deref(), Some("New title"));
    assert_eq!(tag.comment().as_deref(), Some("Keep this comment"));
    assert!(tag
        .pictures()
        .iter()
        .any(|p| p.pic_type() == PictureType::CoverBack));
    assert!(tag
        .pictures()
        .iter()
        .any(|p| p.pic_type() == PictureType::CoverFront && p.data() == cover.bytes));
}

#[test]
fn scraper_sidecar_binds_and_restores_after_catalog_failure() {
    let directory = tempfile::tempdir().unwrap();
    let audio = directory.path().join("fixture.wav");
    let sidecar = audio.with_extension("lrc");
    wav(&audio);
    fs::write(&sidecar, "original lyrics").unwrap();
    let track = json!({"source":{"kind":"native-file","indexed":true,"path":audio}});
    let candidate = LyricsCandidate {
        synced_lyrics: "[00:01.00] Fixture line".into(),
        plain_lyrics: "Fallback".into(),
        ..Default::default()
    };
    assert!(save_track_lyrics(&track, candidate.clone(), |_| Err("Fixture error".into())).is_err());
    assert_eq!(fs::read_to_string(&sidecar).unwrap(), "original lyrics");
    let result = save_track_lyrics(&track, candidate, |patch| {
        assert_eq!(patch["lyricsPath"], sidecar.to_str().unwrap());
        Ok(json!({}))
    })
    .unwrap();
    assert_eq!(result["bound"], true);
    assert_eq!(
        fs::read_to_string(&sidecar).unwrap(),
        "[00:01.00] Fixture line"
    );
}

#[test]
fn scraper_cache_deduplicates_and_rejects_corrupt_artwork() {
    let directory = tempfile::tempdir().unwrap();
    let image = validate_image(png()).unwrap();
    let first = cache_artwork_in(directory.path(), &image).unwrap();
    let second = cache_artwork_in(directory.path(), &image).unwrap();
    assert_eq!(first, second);
    assert_eq!(fs::read_dir(directory.path()).unwrap().count(), 1);
    assert!(validate_image(ScraperImage {
        bytes: b"\x89PNG\r\n\x1a\n".to_vec(),
        format: ImageFormat::Png
    })
    .is_err());
}

#[test]
fn scraper_merge_preserves_multi_provider_fields_and_attributions() {
    let mb = TrackCandidate {
        title: "Fixture".into(),
        source: CandidateSource {
            provider: ProviderId::MusicBrainz,
            confidence: 95,
            ..Default::default()
        },
        ..Default::default()
    };
    let spotify = TrackCandidate {
        album: "Merged Album".into(),
        source: CandidateSource {
            provider: ProviderId::Spotify,
            confidence: 90,
            ..Default::default()
        },
        ..Default::default()
    };
    let merged = music_scraper::scoring::merge_track(&[mb, spotify]).unwrap();
    assert_eq!(merged.title, "Fixture");
    assert_eq!(merged.album, "Merged Album");
    assert_eq!(
        merged.source.attribution("album").provider,
        ProviderId::Spotify
    );
}
