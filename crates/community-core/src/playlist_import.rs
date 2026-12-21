//! Manual local M3U import. Network/HLS entries are reported, never fetched.
use serde_json::{json, Value};
use std::{
    fs::File,
    io::Read,
    path::{Path, PathBuf},
};

pub struct PlaylistImport {
    pub name: String,
    pub paths: Vec<String>,
    pub skipped: Vec<Value>,
}

pub fn read(path: &Path) -> Result<PlaylistImport, String> {
    let extension = path
        .extension()
        .and_then(|value| value.to_str())
        .unwrap_or("");
    if !extension.eq_ignore_ascii_case("m3u") && !extension.eq_ignore_ascii_case("m3u8") {
        return Err("Choose an M3U or M3U8 playlist.".into());
    }
    let mut bytes = Vec::new();
    File::open(path)
        .map_err(|e| format!("Cannot open playlist '{}': {e}", path.display()))?
        .take(16 * 1024 * 1024 + 1)
        .read_to_end(&mut bytes)
        .map_err(|e| format!("Cannot read playlist: {e}"))?;
    if bytes.len() > 16 * 1024 * 1024 {
        return Err("Playlist exceeds the 16 MiB limit.".into());
    }
    let text = std::str::from_utf8(&bytes).map_err(|_| {
        "The playlist is not UTF-8. Save it as UTF-8 M3U/M3U8 and try again.".to_string()
    })?;
    parse(path, text)
}

fn parse(path: &Path, text: &str) -> Result<PlaylistImport, String> {
    let mut result = PlaylistImport {
        name: path
            .file_stem()
            .and_then(|value| value.to_str())
            .unwrap_or("Playlist")
            .to_string(),
        paths: Vec::new(),
        skipped: Vec::new(),
    };
    let base = path
        .parent()
        .ok_or("The playlist has no parent directory.")?;
    let mut seen = std::collections::HashSet::new();
    for line in text.trim_start_matches('\u{feff}').lines().map(str::trim) {
        if line.starts_with("#EXT-X-") {
            return Err(
                "HLS streaming playlists cannot be imported as local music playlists.".into(),
            );
        }
        if line.is_empty() || line.starts_with('#') {
            continue;
        }
        if result.paths.len() + result.skipped.len() >= 100_000 {
            return Err("Playlist exceeds the 100,000 entry limit.".into());
        }
        let line = line
            .strip_prefix('"')
            .and_then(|value| value.strip_suffix('"'))
            .unwrap_or(line);
        let resolved = if line.to_ascii_lowercase().starts_with("file:") {
            url::Url::parse(line)
                .ok()
                .and_then(|url| url.to_file_path().ok())
        } else if line.contains("://") || line.contains('\0') {
            None
        } else {
            let entry = PathBuf::from(line);
            Some(if entry.is_absolute() {
                entry
            } else {
                base.join(entry)
            })
        };
        let Some(resolved) = resolved else {
            result.skipped.push(json!({"fileName":line,"reason":"Unsupported URI; only local audio files can be imported."}));
            continue;
        };
        if !resolved.is_file() {
            result
                .skipped
                .push(json!({"fileName":line,"reason":"File not found or inaccessible."}));
            continue;
        }
        let resolved = resolved
            .canonicalize()
            .map_err(|e| format!("Cannot resolve playlist entry '{line}': {e}"))?;
        let source = resolved.to_string_lossy().to_string();
        let key = crate::desktop_state::normalize_playlist_import_path(&source);
        if !seen.insert(key) {
            result
                .skipped
                .push(json!({"fileName":line,"reason":"Duplicate entry."}));
            continue;
        }
        result.paths.push(source);
    }
    Ok(result)
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn playlist_preserves_order_unicode_relative_paths_and_reports_missing_urls_duplicates() {
        let root = std::env::temp_dir().join(format!("ofplayer-m3u-{}", uuid::Uuid::new_v4()));
        std::fs::create_dir(&root).unwrap();
        std::fs::write(root.join("第一首.wav"), b"test").unwrap();
        std::fs::write(root.join("second.wav"), b"test").unwrap();
        let uri = url::Url::from_file_path(root.join("second.wav")).unwrap();
        let parsed = parse(&root.join("Music.m3u8"), &format!("\u{feff}#EXTM3U\r\n#EXTINF:5,Title\r\n第一首.wav\r\n{uri}\nmissing.wav\nhttps://example.com/song.mp3\n第一首.wav")).unwrap();
        assert_eq!(parsed.name, "Music");
        assert_eq!(parsed.paths.len(), 2);
        assert!(parsed.paths[0].ends_with("第一首.wav"));
        assert!(parsed.paths[1].ends_with("second.wav"));
        assert_eq!(parsed.skipped.len(), 3);
        assert!(parse(&root.join("live.m3u8"), "#EXTM3U\n#EXT-X-TARGETDURATION:6").is_err());
        std::fs::remove_dir_all(root).unwrap();
    }
}
