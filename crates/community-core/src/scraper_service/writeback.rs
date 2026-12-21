use lofty::{
    config::WriteOptions,
    file::TaggedFileExt,
    picture::{MimeType, Picture, PictureType},
    probe::Probe,
    tag::{Accessor, ItemKey, Tag, TagExt},
};
use music_scraper::{ImageFormat, ScraperImage, TrackCandidate};
use serde_json::Value;
use std::{
    fs,
    io::{ErrorKind, Write},
    path::{Path, PathBuf},
    time::SystemTime,
};
use tempfile::{Builder, NamedTempFile, TempDir};

pub(super) fn local_audio_path(track: &Value) -> Result<PathBuf, String> {
    let source = &track["source"];
    let kind = source["kind"].as_str().unwrap_or_default();
    if !matches!(kind, "" | "native-file" | "local" | "local-file" | "file")
        || source["transient"] == true
        || source["deleteOnRelease"] == true
    {
        return Err("Writeback requires an indexed local audio file".into());
    }
    let path = PathBuf::from(
        source["path"]
            .as_str()
            .ok_or("Track has no indexed local path")?,
    );
    if !path.is_absolute()
        || path.extension().is_none()
        || !fs::symlink_metadata(&path).is_ok_and(|metadata| metadata.is_file())
    {
        return Err("Writeback requires an existing local audio file".into());
    }
    Ok(path)
}

pub(super) fn stage_tags(
    path: &Path,
    candidate: &TrackCandidate,
    cover: Option<&ScraperImage>,
) -> Result<PendingWrite, String> {
    let mut pending = PendingWrite::new(path)?;
    fs::copy(path, pending.staged.path())
        .map_err(|_| "Could not copy the audio file for tag writeback")?;
    let tagged = Probe::open(pending.staged.path())
        .and_then(Probe::read)
        .map_err(|_| "Could not read existing audio tags")?;
    let tag_type = tagged.primary_tag_type();
    let mut tag = tagged
        .primary_tag()
        .cloned()
        .unwrap_or_else(|| Tag::new(tag_type));
    if !candidate.title.trim().is_empty() {
        tag.set_title(candidate.title.clone());
    }
    if !candidate.artist.trim().is_empty() {
        tag.set_artist(candidate.artist.clone());
    }
    if !candidate.album.trim().is_empty() {
        tag.set_album(candidate.album.clone());
    }
    if !candidate.album_artist.trim().is_empty() {
        set_tag_text(&mut tag, ItemKey::AlbumArtist, &candidate.album_artist)?;
    }
    if !candidate.isrc.trim().is_empty() {
        set_tag_text(&mut tag, ItemKey::Isrc, &candidate.isrc)?;
    }
    if let Some(track) = candidate.track_number.filter(|number| *number > 0) {
        tag.set_track(track);
    }
    if let Some(disc) = candidate.disc_number.filter(|number| *number > 0) {
        tag.set_disk(disc);
    }
    if let Some(year) = candidate.year.filter(|year| *year > 0) {
        set_tag_text(&mut tag, ItemKey::RecordingDate, &year.to_string())?;
    }
    if !candidate.genres.is_empty() {
        tag.set_genre(candidate.genres.join("; "));
    }
    if let Some(cover) = cover {
        let mime = match cover.format {
            ImageFormat::Jpeg => MimeType::Jpeg,
            ImageFormat::Png => MimeType::Png,
            ImageFormat::WebP => MimeType::Unknown("image/webp".into()),
        };
        let cover = Picture::unchecked(cover.bytes.clone())
            .mime_type(mime)
            .pic_type(PictureType::CoverFront)
            .build();
        tag.remove_picture_type(PictureType::CoverFront);
        tag.push_picture(cover);
    }
    tag.save_to_path(pending.staged.path(), WriteOptions::default())
        .map_err(|_| "Could not write tags for this audio format")?;
    pending.sync()?;
    Ok(pending)
}

fn set_tag_text(tag: &mut Tag, key: ItemKey, value: &str) -> Result<(), String> {
    if tag.insert_text(key, value.into()) {
        Ok(())
    } else {
        Err("Audio tag format does not support a selected field".into())
    }
}

pub(super) fn stage_lyrics(path: &Path, lyrics: &str) -> Result<PendingWrite, String> {
    if lyrics.trim().is_empty() || lyrics.len() > 2 * 1024 * 1024 || lyrics.contains('\0') {
        return Err("Invalid lyrics text".into());
    }
    let mut pending = PendingWrite::new(path)?;
    pending
        .staged
        .write_all(lyrics.as_bytes())
        .map_err(|_| "Could not write staged lyrics")?;
    pending.sync()?;
    Ok(pending)
}

#[derive(PartialEq)]
struct FileState {
    size: u64,
    modified: SystemTime,
}

fn file_state(path: &Path) -> Result<Option<FileState>, String> {
    match fs::symlink_metadata(path) {
        Ok(metadata) if metadata.is_file() && !metadata.permissions().readonly() => {
            let modified = metadata
                .modified()
                .map_err(|_| "Could not inspect existing file")?;
            Ok(Some(FileState {
                size: metadata.len(),
                modified,
            }))
        }
        Err(error) if error.kind() == ErrorKind::NotFound => Ok(None),
        _ => Err("Writeback destination must be a writable regular file".into()),
    }
}

pub(super) struct PendingWrite {
    staged: NamedTempFile,
    path: PathBuf,
    original: Option<FileState>,
}

impl PendingWrite {
    fn new(path: &Path) -> Result<Self, String> {
        let original = file_state(path)?;
        let directory = path.parent().ok_or("Invalid writeback path")?;
        let ext = path
            .extension()
            .and_then(|ext| ext.to_str())
            .ok_or("Invalid writeback file extension")?;
        let staged = Builder::new()
            .prefix(".ofplayer-")
            .suffix(&format!(".{ext}"))
            .tempfile_in(directory)
            .map_err(|_| "Could not stage file beside the original")?;
        Ok(Self {
            staged,
            path: path.into(),
            original,
        })
    }

    fn sync(&mut self) -> Result<(), String> {
        self.staged
            .as_file()
            .sync_all()
            .map_err(|_| "Could not flush staged file".into())
    }

    pub(super) fn commit<T>(self, apply: impl FnOnce() -> Result<T, String>) -> Result<T, String> {
        if file_state(&self.path)? != self.original {
            return Err("Writeback destination changed while editing".into());
        }
        let backup = self
            .original
            .as_ref()
            .map(|_| backup(&self.path))
            .transpose()?;
        match self.original {
            Some(_) => self.staged.persist(&self.path),
            None => self.staged.persist_noclobber(&self.path),
        }
        .map_err(|_| "Could not atomically replace the file")?;
        match apply() {
            Ok(value) => Ok(value),
            Err(error) => {
                let restored = match &backup {
                    Some(directory) => fs::rename(directory.path().join("original"), &self.path),
                    None => fs::remove_file(&self.path),
                };
                if restored.is_err() {
                    if let Some(directory) = backup {
                        let _ = directory.keep();
                    }
                    return Err(
                        "Catalog update failed and the original file could not be restored".into(),
                    );
                }
                Err(error)
            }
        }
    }
}

fn backup(path: &Path) -> Result<TempDir, String> {
    let directory = Builder::new()
        .prefix(".ofplayer-backup-")
        .tempdir_in(path.parent().ok_or("Invalid backup path")?)
        .map_err(|_| "Could not stage writeback backup")?;
    let original = directory.path().join("original");
    if fs::hard_link(path, &original).is_err() {
        fs::copy(path, &original).map_err(|_| "Could not back up the original file")?;
    }
    Ok(directory)
}
