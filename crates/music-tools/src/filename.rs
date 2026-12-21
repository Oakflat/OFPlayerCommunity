//! Preview-first filename normalization. Apply treats preview data as untrusted
//! and repeats path, extension, selection and collision validation before writing.
use crate::{
    metadata::{self, NamingMetadata},
    ToolContext, ToolRequest,
};
use serde::{Deserialize, Serialize};
use serde_json::{json, Value};
use std::{
    collections::{HashMap, HashSet},
    fs, io,
    path::{Component, Path, PathBuf},
};

const PLACEHOLDERS: &[&str] = &[
    "title",
    "artist",
    "albumartist",
    "album",
    "year",
    "track",
    "disc",
    "genre",
    "ext",
];

#[derive(Debug, Clone, Deserialize, Serialize)]
#[serde(rename_all = "camelCase")]
struct Entry {
    source: String,
    #[serde(default)]
    target: Option<String>,
    #[serde(default)]
    error: Option<String>,
    #[serde(default)]
    status: String,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    sidecar_source: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    sidecar_target: Option<String>,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    sidecar_renamed: Option<bool>,
}

fn path_key(path: &Path) -> String {
    path.to_string_lossy().to_lowercase()
}

fn validate_template(template: &str) -> Result<(), String> {
    if template.trim().is_empty() || template.len() > 2048 {
        return Err("Choose a filename template of 1–2048 bytes.".into());
    }
    let mut rest = template;
    while !rest.is_empty() {
        let Some(open) = rest.find(['{', '}']) else {
            break;
        };
        if rest.as_bytes()[open] == b'}' {
            return Err("Filename template contains an unmatched closing brace.".into());
        }
        let after = &rest[open + 1..];
        let end = after
            .find('}')
            .ok_or("Filename template contains an unclosed placeholder.")?;
        if !PLACEHOLDERS.contains(&&after[..end]) {
            return Err(format!(
                "Unknown filename placeholder {{{}}}.",
                &after[..end]
            ));
        }
        rest = &after[end + 1..];
    }
    Ok(())
}

fn reserved_name(stem: &str) -> bool {
    let key = stem
        .split('.')
        .next()
        .unwrap_or(stem)
        .trim_end_matches(' ')
        .to_uppercase();
    matches!(
        key.as_str(),
        "CON" | "PRN" | "AUX" | "NUL" | "CONIN$" | "CONOUT$"
    ) || ["COM", "LPT"].iter().any(|prefix| {
        key.strip_prefix(prefix).is_some_and(|number| {
            matches!(
                number,
                "1" | "2" | "3" | "4" | "5" | "6" | "7" | "8" | "9" | "¹" | "²" | "³"
            )
        })
    })
}

fn safe_name(rendered: &str, extension: &str) -> Result<String, String> {
    if extension.encode_utf16().count() > 240 {
        return Err("The source extension is too long to preserve safely.".into());
    }
    let rendered = if extension.is_empty() {
        rendered
    } else {
        rendered.strip_suffix(extension).unwrap_or(rendered)
    };
    let cleaned = rendered
        .chars()
        .map(|character| {
            if character < ' '
                || matches!(
                    character,
                    '<' | '>' | ':' | '"' | '/' | '\\' | '|' | '?' | '*'
                )
            {
                '_'
            } else {
                character
            }
        })
        .collect::<String>();
    let mut stem = cleaned.trim().trim_end_matches([' ', '.']).to_string();
    if stem.is_empty() {
        stem = "Unknown".into();
    }
    if reserved_name(&stem) {
        stem.insert(0, '_');
    }
    let limit = 255 - extension.encode_utf16().count();
    let mut units = 0;
    let mut truncated = String::new();
    for character in stem.chars() {
        if units + character.len_utf16() > limit {
            break;
        }
        units += character.len_utf16();
        truncated.push(character);
    }
    stem = truncated.trim_end_matches([' ', '.']).to_string();
    if stem.is_empty() {
        return Err("The resulting filename has no usable basename.".into());
    }
    // Truncation can turn a longer name into a reserved short name.
    if reserved_name(&stem) {
        stem.insert(0, '_');
    }
    if stem.encode_utf16().count() + extension.encode_utf16().count() > 255 {
        stem.pop();
    }
    Ok(format!("{stem}{extension}"))
}

fn extension(path: &Path) -> Result<String, String> {
    match path.extension() {
        Some(value) => value
            .to_str()
            .map(|value| format!(".{value}"))
            .ok_or_else(|| "The source extension is not valid Unicode.".into()),
        None => Ok(String::new()),
    }
}

fn render_template(
    template: &str,
    meta: &NamingMetadata,
    source: &Path,
    pad_track: bool,
) -> Result<String, String> {
    validate_template(template)?;
    let ext = extension(source)?;
    let mut rendered = String::new();
    let mut rest = template;
    while let Some(open) = rest.find('{') {
        rendered.push_str(&rest[..open]);
        let after = &rest[open + 1..];
        let end = after.find('}').ok_or("Unclosed filename placeholder.")?;
        let value = match &after[..end] {
            "title" => meta.title.clone().unwrap_or_else(|| "Unknown".into()),
            "artist" => meta.artist.clone().unwrap_or_else(|| "Unknown".into()),
            "albumartist" => meta
                .album_artist
                .clone()
                .or_else(|| meta.artist.clone())
                .unwrap_or_else(|| "Unknown".into()),
            "album" => meta.album.clone().unwrap_or_else(|| "Unknown Album".into()),
            "year" => meta
                .year
                .map(|value| value.to_string())
                .unwrap_or_else(|| "Unknown".into()),
            "track" => meta
                .track
                .filter(|value| *value > 0)
                .map(|value| {
                    if pad_track {
                        format!("{value:02}")
                    } else {
                        value.to_string()
                    }
                })
                .unwrap_or_default(),
            "disc" => meta
                .disc
                .filter(|value| *value > 0)
                .map(|value| value.to_string())
                .unwrap_or_default(),
            "genre" => meta.genre.clone().unwrap_or_default(),
            "ext" => ext.clone(),
            _ => return Err("Unknown filename placeholder.".into()),
        };
        rendered.push_str(&value);
        rest = &after[end + 1..];
    }
    rendered.push_str(rest);
    safe_name(&rendered, &ext)
}

fn source_path(raw: &str) -> Result<PathBuf, String> {
    let original = crate::local_path(raw)?;
    if fs::symlink_metadata(&original)
        .map_err(|error| error.to_string())?
        .file_type()
        .is_symlink()
    {
        return Err("Rename the actual audio file rather than a symbolic link.".into());
    }
    metadata::checked_audio_path(raw)
}

fn validate_pair(
    entry: &mut Entry,
    allowed: &HashSet<String>,
) -> Result<(PathBuf, PathBuf), String> {
    let source = source_path(&entry.source)?;
    if !allowed.contains(&path_key(&source)) {
        return Err("The source was not in the selected file list.".into());
    }
    let target = crate::local_path(
        entry
            .target
            .as_deref()
            .ok_or("Preview entry has no target path.")?,
    )?;
    if target
        .components()
        .any(|component| matches!(component, Component::ParentDir | Component::CurDir))
    {
        return Err("Rename targets cannot contain path traversal.".into());
    }
    let source_parent = source.parent().ok_or("Source has no parent directory.")?;
    let parent = fs::canonicalize(target.parent().ok_or("Target has no parent directory.")?)
        .map_err(|error| error.to_string())?;
    // checked_audio_path normalizes Windows's verbatim prefix for public paths.
    let parent = metadata::normal_path(parent);
    if path_key(&parent) != path_key(source_parent) {
        return Err("Rename must stay in the original file's directory.".into());
    }
    if source.extension() != target.extension() {
        return Err("Rename must preserve the exact source extension, including case.".into());
    }
    let name = target
        .file_name()
        .and_then(|value| value.to_str())
        .ok_or("Target filename must be valid Unicode.")?;
    if safe_name(name, &extension(&source)?)? != name {
        return Err("Target is not a safe Windows filename.".into());
    }
    let target = parent.join(name);
    entry.source = source.to_string_lossy().into_owned();
    entry.target = Some(target.to_string_lossy().into_owned());
    Ok((source, target))
}

fn mark_failed(entry: &mut Entry, message: impl Into<String>) {
    entry.error = Some(message.into());
    entry.status = "failed".into();
}

fn check_rename_cancel(context: &ToolContext, completed: usize) -> Result<(), String> {
    context.check_cancelled().map_err(|error|if completed==0 {error} else {
        format!("cancelled: {completed} files were already renamed. Completed renames remain in place; review the folder before retrying.")
    })
}

fn preflight(
    entries: &mut [Entry],
    allowed: &HashSet<String>,
    context: &ToolContext,
) -> Result<(), String> {
    let mut pairs: Vec<Option<(PathBuf, PathBuf)>> = Vec::with_capacity(entries.len());
    for entry in entries.iter_mut() {
        context.check_cancelled()?;
        // Preview fields are untrusted. Discover the paired file again from the directory.
        entry.sidecar_source = None;
        entry.sidecar_target = None;
        entry.sidecar_renamed = None;
        if entry.error.is_some() {
            entry.status = "failed".into();
            pairs.push(None);
            continue;
        }
        match validate_pair(entry, allowed) {
            Ok(pair) => pairs.push(Some(pair)),
            Err(error) => {
                mark_failed(entry, error);
                pairs.push(None);
            }
        }
    }
    let mut sources: HashMap<String, Vec<usize>> = HashMap::new();
    let mut targets: HashMap<String, Vec<usize>> = HashMap::new();
    for (index, pair) in pairs.iter().enumerate() {
        context.check_cancelled()?;
        if let Some((source, target)) = pair {
            sources.entry(path_key(source)).or_default().push(index);
            targets.entry(path_key(target)).or_default().push(index);
        }
    }
    for indices in sources.values().filter(|indices| indices.len() > 1) {
        for &index in indices {
            mark_failed(
                &mut entries[index],
                "The source occurs more than once in this batch.",
            );
        }
    }
    for indices in targets.values().filter(|indices| indices.len() > 1) {
        for &index in indices {
            mark_failed(
                &mut entries[index],
                "Multiple files would have the same target name (case insensitive).",
            );
        }
    }
    let mut directories: HashMap<PathBuf, HashMap<String, Vec<String>>> = HashMap::new();
    for (index, pair) in pairs.iter().enumerate() {
        context.check_cancelled()?;
        if entries[index].error.is_some() {
            continue;
        }
        let (source, target) = pair.as_ref().ok_or("Missing validated rename pair.")?;
        let parent = target
            .parent()
            .ok_or("Rename target has no parent.")?
            .to_path_buf();
        if !directories.contains_key(&parent) {
            let mut names: HashMap<String, Vec<String>> = HashMap::new();
            let directory = match fs::read_dir(&parent) {
                Ok(directory) => directory,
                Err(error) => {
                    mark_failed(&mut entries[index], error.to_string());
                    continue;
                }
            };
            for item in directory {
                context.check_cancelled()?;
                let item =
                    item.map_err(|error| format!("Cannot inspect rename directory: {error}"))?;
                let name = item.file_name().to_string_lossy().into_owned();
                names.entry(name.to_lowercase()).or_default().push(name);
            }
            directories.insert(parent.clone(), names);
        }
        let target_name = target
            .file_name()
            .ok_or("Missing target filename.")?
            .to_string_lossy();
        let source_name = source
            .file_name()
            .ok_or("Missing source filename.")?
            .to_string_lossy();
        if directories[&parent]
            .get(&target_name.to_lowercase())
            .is_some_and(|names| names.iter().any(|name| name != source_name.as_ref()))
        {
            mark_failed(&mut entries[index],"The target name is already occupied (case insensitive); nothing will be overwritten.");
        } else {
            entries[index].status = if source == target {
                "unchanged"
            } else {
                "ready"
            }
            .into();
        }
        if entries[index].error.is_some() {
            continue;
        }
        let lrc_name = format!(
            "{}.lrc",
            source.file_stem().unwrap_or_default().to_string_lossy()
        )
        .to_lowercase();
        let candidates: Vec<_> = directories[&parent]
            .get(&lrc_name)
            .into_iter()
            .flatten()
            .filter(|name| {
                fs::symlink_metadata(parent.join(name))
                    .is_ok_and(|meta| meta.is_file() && !meta.file_type().is_symlink())
            })
            .collect();
        if candidates.len() > 1 {
            mark_failed(
                &mut entries[index],
                "Multiple case-insensitive LRC sidecars match this audio file.",
            );
            continue;
        }
        if let Some(name) = candidates.first() {
            let sidecar_source = parent.join(name);
            let ext = extension(&sidecar_source)?;
            let target_name = safe_name(
                &format!(
                    "{}{ext}",
                    target.file_stem().unwrap_or_default().to_string_lossy()
                ),
                &ext,
            )?;
            let sidecar_target = parent.join(&target_name);
            entries[index].sidecar_source = Some(sidecar_source.to_string_lossy().into_owned());
            entries[index].sidecar_target = Some(sidecar_target.to_string_lossy().into_owned());
            if directories[&parent]
                .get(&target_name.to_lowercase())
                .is_some_and(|names| names.iter().any(|existing| existing != *name))
            {
                mark_failed(
                    &mut entries[index],
                    "Target LRC file already exists; nothing will be overwritten.",
                );
            }
        }
    }
    let mut sidecar_targets: HashMap<String, Vec<usize>> = HashMap::new();
    let mut sidecar_sources: HashMap<String, Vec<usize>> = HashMap::new();
    for (index, entry) in entries.iter().enumerate() {
        if let (Some(source), Some(target)) = (&entry.sidecar_source, &entry.sidecar_target) {
            sidecar_sources
                .entry(path_key(Path::new(source)))
                .or_default()
                .push(index);
            sidecar_targets
                .entry(path_key(Path::new(target)))
                .or_default()
                .push(index);
        }
    }
    for indices in sidecar_targets
        .values()
        .chain(sidecar_sources.values())
        .filter(|indices| indices.len() > 1)
    {
        for &index in indices {
            mark_failed(
                &mut entries[index],
                "Multiple files would rename the same LRC sidecar or target (case insensitive).",
            );
        }
    }
    Ok(())
}

/// MoveFileExW with flags=0 explicitly refuses an existing destination. Rust's
/// fs::rename has replacement semantics and cannot enforce this contract.
#[cfg(windows)]
fn rename_without_overwrite(source: &Path, target: &Path) -> io::Result<()> {
    use std::os::windows::ffi::OsStrExt;
    #[link(name = "kernel32")]
    extern "system" {
        fn MoveFileExW(existing: *const u16, new: *const u16, flags: u32) -> i32;
    }
    let source: Vec<u16> = source.as_os_str().encode_wide().chain(Some(0)).collect();
    let target: Vec<u16> = target.as_os_str().encode_wide().chain(Some(0)).collect();
    let success = unsafe { MoveFileExW(source.as_ptr(), target.as_ptr(), 0) };
    if success == 0 {
        Err(io::Error::last_os_error())
    } else {
        Ok(())
    }
}

#[cfg(not(windows))]
fn rename_without_overwrite(source: &Path, target: &Path) -> io::Result<()> {
    // Same-directory regular files share a filesystem. Creating the hard link
    // atomically refuses overwrite; if unlinking fails both names are retained.
    fs::hard_link(source, target)?;
    fs::remove_file(source)
}

pub fn execute(request: &ToolRequest, context: &ToolContext) -> Result<Value, String> {
    if !matches!(request.operation.as_str(), "preview" | "apply") {
        return Err("Filename normalization requires preview or explicit apply.".into());
    }
    if request.paths.is_empty() || request.paths.len() > 1000 || request.text.is_some() {
        return Err("Choose between 1 and 1000 local audio files.".into());
    }
    let template = match request.options.get("template") {
        Some(value) => value.as_str().ok_or("Filename template must be text.")?,
        None => "{artist} - {title}",
    };
    validate_template(template)?;
    let pad_track = match request.options.get("padTrack") {
        Some(value) => value.as_bool().ok_or("padTrack must be a boolean.")?,
        None => true,
    };
    let mut allowed = HashSet::new();
    for raw in &request.paths {
        context.check_cancelled()?;
        if let Ok(path) = source_path(raw) {
            allowed.insert(path_key(&path));
        }
    }
    let mut entries = if request.operation == "preview" {
        let mut entries = Vec::with_capacity(request.paths.len());
        for (index, raw) in request.paths.iter().enumerate() {
            context.check_cancelled()?;
            context.progress(
                Some(index as f64 / request.paths.len() as f64),
                "Reading filename tags",
            );
            let mut entry = Entry {
                source: raw.clone(),
                target: None,
                error: None,
                status: "ready".into(),
                sidecar_source: None,
                sidecar_target: None,
                sidecar_renamed: None,
            };
            let result = (|| {
                let source = source_path(raw)?;
                let metadata = metadata::read_naming(&source, context)?;
                let name = render_template(template, &metadata, &source, pad_track)?;
                let target = source
                    .parent()
                    .ok_or("Audio file has no parent directory.")?
                    .join(name);
                Ok::<_, String>((source, target))
            })();
            match result {
                Ok((source, target)) => {
                    entry.source = source.to_string_lossy().into_owned();
                    entry.target = Some(target.to_string_lossy().into_owned());
                }
                Err(error) => {
                    context.check_cancelled()?;
                    mark_failed(&mut entry, error);
                }
            }
            entries.push(entry);
        }
        entries
    } else {
        let entries = request
            .options
            .get("entries")
            .ok_or("Apply requires entries from a completed preview.")?;
        let entries: Vec<Entry> = serde_json::from_value(entries.clone()).map_err(|_| {
            "Apply entries must contain source, target and error from the shown preview."
        })?;
        if entries.is_empty() || entries.len() > 1000 {
            return Err("Apply requires between 1 and 1000 preview entries.".into());
        }
        entries
    };
    preflight(&mut entries, &allowed, context)?;
    let mut completed = 0;
    if request.operation == "apply" {
        let total = entries.len();
        for (index, entry) in entries.iter_mut().enumerate() {
            check_rename_cancel(context, completed)?;
            context.progress(Some(index as f64 / total as f64), "Renaming files");
            if entry.error.is_some() || entry.status == "unchanged" {
                continue;
            }
            // Recheck immediately before the no-replace move; directory occupancy
            // can change after preview and after the batch's initial preflight.
            let pair = validate_pair(entry, &allowed);
            let (source, target) = match pair {
                Ok(pair) => pair,
                Err(error) => {
                    mark_failed(entry, error);
                    continue;
                }
            };
            match rename_without_overwrite(&source, &target) {
                Ok(()) => {
                    if let (Some(from), Some(to)) = (&entry.sidecar_source, &entry.sidecar_target) {
                        let from = PathBuf::from(from);
                        let to = PathBuf::from(to);
                        if from != to {
                            let renamed = (|| {
                                let meta = fs::symlink_metadata(&from)?;
                                if !meta.is_file()
                                    || meta.file_type().is_symlink()
                                    || from.parent() != source.parent()
                                    || to.parent() != source.parent()
                                {
                                    return Err(io::Error::new(
                                        io::ErrorKind::InvalidInput,
                                        "LRC sidecar changed after preflight",
                                    ));
                                }
                                rename_without_overwrite(&from, &to)
                            })();
                            if let Err(error) = renamed {
                                entry.sidecar_renamed = Some(false);
                                let rollback = rename_without_overwrite(&target, &source);
                                let message = match rollback {
                                    Ok(()) => format!("LRC rename failed; the audio rename was rolled back: {error}"),
                                    Err(rollback) => {
                                        // Never hide an OS-level rollback failure from the recovery receipt.
                                        completed += 1;
                                        context.record_completed(&source, &target);
                                        format!("LRC rename failed ({error}); audio rollback also failed ({rollback}). Audio remains at {} and lyrics at {}.", target.display(), from.display())
                                    }
                                };
                                mark_failed(entry, message);
                                continue;
                            }
                            entry.sidecar_renamed = Some(true);
                            context.record_completed(&from, &to);
                        }
                    }
                    entry.status = "renamed".into();
                    completed += 1;
                    context.record_completed(&source, &target);
                    context.progress(
                        Some((index + 1) as f64 / total as f64),
                        &format!(
                            "Renamed {} ({completed} completed)",
                            target.file_name().unwrap_or_default().to_string_lossy()
                        ),
                    );
                }
                Err(error) => mark_failed(
                    entry,
                    format!("Rename failed without overwriting a target: {error}"),
                ),
            }
        }
    }
    check_rename_cancel(context, completed)?;
    let failures = entries.iter().filter(|entry| entry.error.is_some()).count();
    let renamed = entries
        .iter()
        .filter(|entry| entry.status == "renamed")
        .count();
    let unchanged = entries
        .iter()
        .filter(|entry| entry.status == "unchanged")
        .count();
    let warnings = if failures > 0 {
        vec![format!(
            "{failures} files could not be {}. Review each entry's error.",
            if request.operation == "apply" {
                "renamed"
            } else {
                "prepared"
            }
        )]
    } else {
        Vec::new()
    };
    let summary = if request.operation == "apply" {
        format!("Renamed {renamed} files; {unchanged} unchanged; {failures} failed")
    } else {
        format!(
            "Previewed {} files; {failures} require attention",
            entries.len()
        )
    };
    Ok(
        json!({"summary":summary,"data":{"entries":entries,"renamedCount":renamed,"unchangedCount":unchanged,"failureCount":failures,"successCount":if request.operation=="apply" {renamed+unchanged} else {entries.len()-failures}},"outputs":[],"warnings":warnings}),
    )
}

#[cfg(test)]
mod tests {
    use super::*;

    fn request(operation: &str, paths: &[PathBuf], options: Value) -> ToolRequest {
        serde_json::from_value(json!({"id":"filename","tool":"filename-normalizer","operation":operation,"paths":paths,"options":options})).unwrap()
    }
    fn audio(directory: &Path, name: &str) -> PathBuf {
        let path = directory.join(name);
        fs::write(&path, crate::metadata::tests::wav_fixture()).unwrap();
        path
    }

    #[test]
    fn template_padding_reserved_names_and_extension_case() {
        let metadata = NamingMetadata {
            title: Some("CON".into()),
            track: Some(3),
            ..Default::default()
        };
        assert_eq!(
            render_template("{title}", &metadata, Path::new("old.FLAC"), true).unwrap(),
            "_CON.FLAC"
        );
        assert_eq!(
            render_template(
                "{track} {title}{ext}",
                &metadata,
                Path::new("old.FLAC"),
                true
            )
            .unwrap(),
            "03 CON.FLAC"
        );
        assert_eq!(safe_name("LPT¹.", ".mp3").unwrap(), "_LPT¹.mp3");
        assert_eq!(safe_name("a/b: c. ", ".wav").unwrap(), "a_b_ c.wav");
        assert!(render_template("{unknown}", &metadata, Path::new("old.wav"), true).is_err());
        let long = safe_name(&"🎵".repeat(200), ".FLAC").unwrap();
        assert!(long.encode_utf16().count() <= 255);
        assert!(long.ends_with(".FLAC"));
    }

    #[test]
    fn preview_detects_case_insensitive_batch_and_directory_collisions() {
        let directory = tempfile::tempdir().unwrap();
        let a = audio(directory.path(), "a.wav");
        let b = audio(directory.path(), "b.wav");
        let result = execute(
            &request("preview", &[a.clone(), b], json!({"template":"Same"})),
            &ToolContext::default(),
        )
        .unwrap();
        assert_eq!(result["data"]["failureCount"], 2);
        fs::write(directory.path().join("SAME.wav"), b"existing").unwrap();
        let result = execute(
            &request("preview", &[a], json!({"template":"Same"})),
            &ToolContext::default(),
        )
        .unwrap();
        assert_eq!(result["data"]["failureCount"], 1);
        assert_eq!(
            fs::read(directory.path().join("SAME.wav")).unwrap(),
            b"existing"
        );
    }

    #[test]
    fn apply_revalidates_changed_extension_parent_and_unselected_sources() {
        let directory = tempfile::tempdir().unwrap();
        let other = tempfile::tempdir().unwrap();
        let a = audio(directory.path(), "a.wav");
        let b = audio(directory.path(), "b.wav");
        for (source, target) in [
            (a.clone(), directory.path().join("target.WAV")),
            (a.clone(), other.path().join("target.wav")),
            (b.clone(), directory.path().join("target.wav")),
        ] {
            let result = execute(
                &request(
                    "apply",
                    std::slice::from_ref(&a),
                    json!({"entries":[{"source":source,"target":target}]}),
                ),
                &ToolContext::default(),
            )
            .unwrap();
            assert_eq!(result["data"]["failureCount"], 1);
            assert!(a.exists());
            assert!(b.exists());
        }
    }

    #[test]
    fn apply_reports_each_item_and_never_overwrites_new_collision() {
        let directory = tempfile::tempdir().unwrap();
        let a = audio(directory.path(), "a.wav");
        let b = audio(directory.path(), "b.wav");
        let paths = [a.clone(), b.clone()];
        let preview = execute(
            &request(
                "preview",
                std::slice::from_ref(&a),
                json!({"template":"new-a"}),
            ),
            &ToolContext::default(),
        )
        .unwrap();
        let mut entries = preview["data"]["entries"].as_array().unwrap().clone();
        entries.push(json!({"source":b,"target":directory.path().join("new-b.wav"),"error":null}));
        fs::write(
            directory.path().join("new-a.wav"),
            b"occupied after preview",
        )
        .unwrap();
        let result = execute(
            &request("apply", &paths, json!({"entries":entries})),
            &ToolContext::default(),
        )
        .unwrap();
        assert_eq!(result["data"]["renamedCount"], 1);
        assert_eq!(result["data"]["failureCount"], 1);
        assert!(a.exists());
        assert!(!b.exists());
        assert!(directory.path().join("new-b.wav").exists());
        assert_eq!(
            fs::read(directory.path().join("new-a.wav")).unwrap(),
            b"occupied after preview"
        );
    }

    #[test]
    fn native_no_replace_primitive_keeps_both_files_on_collision() {
        let directory = tempfile::tempdir().unwrap();
        let source = directory.path().join("source.wav");
        let target = directory.path().join("target.wav");
        fs::write(&source, b"original").unwrap();
        fs::write(&target, b"existing").unwrap();
        assert!(rename_without_overwrite(&source, &target).is_err());
        assert_eq!(fs::read(source).unwrap(), b"original");
        assert_eq!(fs::read(target).unwrap(), b"existing");
    }

    #[test]
    fn paired_lrc_is_previewed_and_renamed_with_original_extension_case() {
        let directory = tempfile::tempdir().unwrap();
        let source = audio(directory.path(), "old.wav");
        let sidecar = directory.path().join("OLD.LRC");
        fs::write(&sidecar, "[00:01]Lyrics").unwrap();
        let preview = execute(
            &request(
                "preview",
                std::slice::from_ref(&source),
                json!({"template":"new"}),
            ),
            &ToolContext::default(),
        )
        .unwrap();
        assert_eq!(
            Path::new(
                preview["data"]["entries"][0]["sidecarTarget"]
                    .as_str()
                    .unwrap()
            )
            .file_name()
            .unwrap(),
            "new.LRC"
        );
        let result = execute(
            &request(
                "apply",
                std::slice::from_ref(&source),
                json!({"entries":preview["data"]["entries"]}),
            ),
            &ToolContext::default(),
        )
        .unwrap();
        assert_eq!(result["data"]["renamedCount"], 1);
        assert_eq!(result["data"]["entries"][0]["sidecarRenamed"], true);
        assert!(!source.exists() && !sidecar.exists());
        assert_eq!(
            fs::read_to_string(directory.path().join("new.LRC")).unwrap(),
            "[00:01]Lyrics"
        );
    }

    #[test]
    fn lrc_target_collision_rejects_audio_rename_during_preflight() {
        let directory = tempfile::tempdir().unwrap();
        let source = audio(directory.path(), "old.wav");
        fs::write(directory.path().join("old.lrc"), b"original").unwrap();
        fs::write(directory.path().join("new.LRC"), b"existing").unwrap();
        let preview = execute(
            &request(
                "preview",
                std::slice::from_ref(&source),
                json!({"template":"new"}),
            ),
            &ToolContext::default(),
        )
        .unwrap();
        assert_eq!(preview["data"]["failureCount"], 1);
        assert!(source.exists());
        assert_eq!(
            fs::read(directory.path().join("new.LRC")).unwrap(),
            b"existing"
        );
    }

    #[test]
    fn late_lrc_collision_rolls_back_audio_without_overwriting_either_file() {
        use std::sync::{atomic::AtomicBool, Arc};
        let directory = tempfile::tempdir().unwrap();
        let source = audio(directory.path(), "old.wav");
        let old_lrc = directory.path().join("old.lrc");
        let new_lrc = directory.path().join("new.lrc");
        fs::write(&old_lrc, b"original").unwrap();
        let preview = execute(
            &request(
                "preview",
                std::slice::from_ref(&source),
                json!({"template":"new"}),
            ),
            &ToolContext::default(),
        )
        .unwrap();
        let collision = new_lrc.clone();
        let context = ToolContext::new(Arc::new(AtomicBool::new(false)), move |_, phase| {
            if phase == "Renaming files" {
                fs::write(&collision, b"concurrent").unwrap();
            }
        });
        let result = execute(
            &request(
                "apply",
                std::slice::from_ref(&source),
                json!({"entries":preview["data"]["entries"]}),
            ),
            &context,
        )
        .unwrap();
        assert_eq!(result["data"]["failureCount"], 1);
        assert!(source.exists() && !directory.path().join("new.wav").exists());
        assert_eq!(fs::read(old_lrc).unwrap(), b"original");
        assert_eq!(fs::read(new_lrc).unwrap(), b"concurrent");
        assert!(context.completed_items().is_empty());
    }

    #[test]
    fn cancellation_reports_completed_renames_and_leaves_pending_sources() {
        use std::sync::{
            atomic::{AtomicBool, Ordering},
            Arc,
        };
        let directory = tempfile::tempdir().unwrap();
        let a = audio(directory.path(), "a.wav");
        let b = audio(directory.path(), "b.wav");
        let new_a = directory.path().join("new-a.wav");
        let new_b = directory.path().join("new-b.wav");
        let cancelled = Arc::new(AtomicBool::new(false));
        let cancel_on_progress = cancelled.clone();
        let context = ToolContext::new(cancelled, move |_, phase| {
            if phase.starts_with("Renamed ") {
                cancel_on_progress.store(true, Ordering::Release);
            }
        });
        let error = execute(
            &request(
                "apply",
                &[a.clone(), b.clone()],
                json!({"entries":[{"source":a,"target":new_a},{"source":b,"target":new_b}]}),
            ),
            &context,
        )
        .unwrap_err();
        assert!(error.contains("1 files were already renamed"));
        assert!(!a.exists());
        assert!(new_a.exists());
        assert!(b.exists());
        assert!(!new_b.exists());
        let completed = context.completed_items();
        assert_eq!(completed.len(), 1);
        assert_eq!(
            Path::new(completed[0]["target"].as_str().unwrap()).file_name(),
            new_a.file_name()
        );
    }
}
