//! CUE preview and exact 75 Hz track boundaries shared with the export worker.
use crate::{ToolContext, ToolRequest};
use serde::Serialize;
use serde_json::{json, Value};
use std::{
    collections::HashSet,
    fs,
    path::{Path, PathBuf},
};

#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct CueFile {
    pub path: PathBuf,
    pub file_type: String,
}

#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct CueTrack {
    pub number: u32,
    pub title: Option<String>,
    pub performer: Option<String>,
    pub source_path: PathBuf,
    pub start_frames: u64,
    pub end_frames: Option<u64>,
}

#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct CueSheet {
    pub title: Option<String>,
    pub performer: Option<String>,
    pub files: Vec<CueFile>,
    pub tracks: Vec<CueTrack>,
    pub warnings: Vec<String>,
}

struct DraftTrack {
    number: u32,
    file_index: usize,
    title: Option<String>,
    performer: Option<String>,
    index00: Option<u64>,
    index01: Option<u64>,
    last_index: Option<(u32, u64)>,
}

fn tokens(line: &str) -> Result<Vec<String>, String> {
    let mut rest = line.trim();
    let mut result = Vec::new();
    while !rest.is_empty() {
        if result.len() >= 8 {
            return Err("Too many fields in a CUE directive.".into());
        }
        if let Some(after) = rest.strip_prefix('"') {
            let end = after.find('"').ok_or("Unclosed quoted CUE value.")?;
            result.push(after[..end].to_string());
            rest = &after[end + 1..];
            if !rest.is_empty() && !rest.starts_with(char::is_whitespace) {
                return Err("Quoted CUE values must be separated by whitespace.".into());
            }
        } else {
            let end = rest.find(char::is_whitespace).unwrap_or(rest.len());
            if rest[..end].contains('"') {
                return Err("Malformed quoted CUE value.".into());
            }
            result.push(rest[..end].to_string());
            rest = &rest[end..];
        }
        rest = rest.trim_start();
    }
    Ok(result)
}

fn cue_time(value: &str) -> Result<u64, String> {
    let parts = value.split(':').collect::<Vec<_>>();
    if parts.len() != 3
        || !(2..=9).contains(&parts[0].len())
        || parts[1].len() != 2
        || parts[2].len() != 2
        || parts
            .iter()
            .any(|part| !part.bytes().all(|b| b.is_ascii_digit()))
    {
        return Err("CUE timestamps must use MM:SS:FF with 75 frames per second.".into());
    }
    let minute: u64 = parts[0].parse().map_err(|_| "Invalid CUE minutes.")?;
    let second: u64 = parts[1].parse().map_err(|_| "Invalid CUE seconds.")?;
    let frame: u64 = parts[2].parse().map_err(|_| "Invalid CUE frames.")?;
    if second >= 60 || frame >= 75 {
        return Err("CUE seconds must be 00–59 and frames must be 00–74.".into());
    }
    minute
        .checked_mul(60 * 75)
        .and_then(|time| time.checked_add(second * 75 + frame))
        .ok_or_else(|| "CUE timestamp overflow.".into())
}

fn resolve_reference(root: &Path, reference: &str) -> Result<PathBuf, String> {
    if reference.is_empty()
        || reference.len() > 4096
        || reference.contains([':', '\0', '<', '>', '|', '?', '*', '"'])
        || reference.starts_with(['/', '\\'])
    {
        return Err("CUE FILE must be a relative local file under the CUE directory.".into());
    }
    let mut relative = PathBuf::new();
    for component in reference.split(['/', '\\']) {
        if component.is_empty() || component == "." || component == ".." {
            return Err("CUE FILE traversal and empty path components are not permitted.".into());
        }
        if component.trim_end_matches([' ', '.']) != component {
            return Err("CUE FILE contains an ambiguous Windows path component.".into());
        }
        relative.push(component);
    }
    let path = fs::canonicalize(root.join(relative))
        .map_err(|error| format!("Referenced audio file is unavailable: {error}"))?;
    if !path.starts_with(root) {
        return Err("Referenced audio resolves outside the CUE directory tree.".into());
    }
    if !fs::metadata(&path)
        .map_err(|error| error.to_string())?
        .is_file()
    {
        return Err("CUE FILE must reference a regular local file.".into());
    }
    Ok(path)
}

fn finish_track(
    draft: DraftTrack,
    sheet: &mut CueSheet,
    file_tracks: &mut [usize],
    file_positions: &mut [Option<u64>],
) -> Result<(), String> {
    let start = draft.index01.ok_or_else(|| {
        format!(
            "Track {} has no INDEX 01; its start cannot be inferred.",
            draft.number
        )
    })?;
    if draft.index00.is_some_and(|gap| gap > start) {
        return Err(format!(
            "Track {} INDEX 00 is after INDEX 01.",
            draft.number
        ));
    }
    if file_positions[draft.file_index]
        .is_some_and(|last| start <= last || draft.index00.is_some_and(|gap| gap < last))
    {
        return Err(
            "CUE indexes overlap or run backwards between tracks in one FILE block.".into(),
        );
    }
    let source = sheet.files[draft.file_index].path.clone();
    if let Some(previous) = sheet
        .tracks
        .last_mut()
        .filter(|track| track.source_path == source)
    {
        if start <= previous.start_frames {
            return Err("Track INDEX 01 times must increase within each FILE block.".into());
        }
        previous.end_frames = Some(start);
    }
    file_tracks[draft.file_index] += 1;
    file_positions[draft.file_index] = draft.last_index.map(|(_, time)| time);
    sheet.tracks.push(CueTrack {
        number: draft.number,
        title: draft.title,
        performer: draft.performer,
        source_path: source,
        start_frames: start,
        end_frames: None,
    });
    Ok(())
}

/// Parses multiple FILE sections without allowing their timelines to bleed into
/// each other. Every reference is canonicalized inside the actual CUE directory;
/// lexical traversal and symlink/junction escapes are rejected.
pub fn parse_cue(text: &str, cue_path: &Path, context: &ToolContext) -> Result<CueSheet, String> {
    context.check_cancelled()?;
    if text.len() as u64 > crate::MAX_TEXT_BYTES {
        return Err("CUE text exceeds 8 MiB.".into());
    }
    let cue_path = crate::local_path(&cue_path.to_string_lossy())?;
    if !cue_path
        .extension()
        .is_some_and(|value| value.eq_ignore_ascii_case("cue"))
    {
        return Err("Choose a local .cue file.".into());
    }
    let cue_path =
        fs::canonicalize(cue_path).map_err(|error| format!("Cannot resolve CUE file: {error}"))?;
    if !cue_path.is_file() {
        return Err("Choose a regular CUE file.".into());
    }
    let root = cue_path.parent().ok_or("CUE file has no directory.")?;
    let mut sheet = CueSheet {
        title: None,
        performer: None,
        files: Vec::new(),
        tracks: Vec::new(),
        warnings: Vec::new(),
    };
    let mut draft: Option<DraftTrack> = None;
    let mut file_index: Option<usize> = None;
    let mut file_tracks = Vec::new();
    let mut file_positions = Vec::new();
    let mut referenced = HashSet::new();
    let mut last_number = 0;
    for (line_number, raw) in text.trim_start_matches('\u{feff}').split('\n').enumerate() {
        context.check_cancelled()?;
        if line_number >= 50_000 {
            return Err("CUE exceeds the 50,000-line processing limit.".into());
        }
        let raw = raw.trim();
        if raw.is_empty() {
            continue;
        }
        // REM is uninterpreted text and may contain arbitrary quoted prose.
        if raw
            .split_whitespace()
            .next()
            .is_some_and(|word| word.eq_ignore_ascii_case("REM"))
        {
            continue;
        }
        let fields =
            tokens(raw).map_err(|error| format!("CUE line {}: {error}", line_number + 1))?;
        let directive = fields[0].to_ascii_uppercase();
        let fail = |message: &str| -> String { format!("CUE line {}: {message}", line_number + 1) };
        match directive.as_str() {
            "FILE" => {
                if fields.len() != 3 {
                    return Err(fail("FILE requires a filename and file type."));
                }
                if let Some(track) = draft.take() {
                    finish_track(track, &mut sheet, &mut file_tracks, &mut file_positions)?;
                }
                if file_index.is_some_and(|index| file_tracks[index] == 0) {
                    return Err(fail("The preceding FILE section contains no audio tracks."));
                }
                if sheet.files.len() >= 99 {
                    return Err(fail("CUE supports at most 99 FILE sections."));
                }
                let kind = fields[2].to_ascii_uppercase();
                if !matches!(
                    kind.as_str(),
                    "WAVE" | "MP3" | "AIFF" | "FLAC" | "BINARY" | "MOTOROLA"
                ) {
                    return Err(fail("Unsupported CUE FILE type."));
                }
                let path = resolve_reference(root, &fields[1]).map_err(|error| fail(&error))?;
                if !referenced.insert(path.clone()) {
                    return Err(fail("A FILE reference occurs more than once; split it into one ordered section."));
                }
                file_index = Some(sheet.files.len());
                sheet.files.push(CueFile {
                    path,
                    file_type: kind,
                });
                file_tracks.push(0);
                file_positions.push(None);
            }
            "TRACK" => {
                if fields.len() != 3 || !fields[2].eq_ignore_ascii_case("AUDIO") {
                    return Err(fail("Only TRACK nn AUDIO is supported."));
                }
                let number: u32 = fields[1]
                    .parse()
                    .map_err(|_| fail("Invalid track number."))?;
                if !fields[1].bytes().all(|byte| byte.is_ascii_digit())
                    || number == 0
                    || number > 99
                    || number <= last_number
                {
                    return Err(fail(
                        "Track numbers must increase uniquely from 01 through 99.",
                    ));
                }
                let file_index =
                    file_index.ok_or_else(|| fail("TRACK must follow a FILE directive."))?;
                if let Some(track) = draft.take() {
                    finish_track(track, &mut sheet, &mut file_tracks, &mut file_positions)?;
                }
                draft = Some(DraftTrack {
                    number,
                    file_index,
                    title: None,
                    performer: None,
                    index00: None,
                    index01: None,
                    last_index: None,
                });
                last_number = number;
            }
            "INDEX" => {
                if fields.len() != 3 {
                    return Err(fail("INDEX requires a number and MM:SS:FF timestamp."));
                }
                let index: u32 = fields[1]
                    .parse()
                    .map_err(|_| fail("Invalid INDEX number."))?;
                if index > 99
                    || fields[1].len() != 2
                    || !fields[1].bytes().all(|byte| byte.is_ascii_digit())
                {
                    return Err(fail("INDEX number must be 00 through 99."));
                }
                let time = cue_time(&fields[2]).map_err(|error| fail(&error))?;
                let track = draft
                    .as_mut()
                    .ok_or_else(|| fail("INDEX must belong to a TRACK."))?;
                if track.last_index.is_some_and(|(previous, previous_time)| {
                    index <= previous || time < previous_time
                }) {
                    return Err(fail(
                        "INDEX numbers and times must be ordered within a track.",
                    ));
                }
                track.last_index = Some((index, time));
                match index {
                    0 => track.index00 = Some(time),
                    1 => track.index01 = Some(time),
                    _ => {
                        if track.index01.is_none() {
                            return Err(fail("INDEX 01 must precede later indexes."));
                        }
                        if !sheet.warnings.iter().any(|warning| {
                            warning == "Indexes after INDEX 01 are not exported as separate tracks."
                        }) {
                            sheet.warnings.push(
                                "Indexes after INDEX 01 are not exported as separate tracks."
                                    .into(),
                            );
                        }
                    }
                }
            }
            "TITLE" | "PERFORMER" => {
                if fields.len() != 2 {
                    return Err(fail(
                        "TITLE and PERFORMER require one value; quote values containing spaces.",
                    ));
                }
                let value = Some(crate::metadata::bounded(&fields[1], 8192));
                match (draft.as_mut(), directive.as_str()) {
                    (Some(track), "TITLE") => track.title = value,
                    (Some(track), _) => track.performer = value,
                    (None, "TITLE") => sheet.title = value,
                    (None, _) => sheet.performer = value,
                }
            }
            "PREGAP" | "POSTGAP" => {
                if fields.len() != 2 || draft.is_none() {
                    return Err(fail(
                        "Gap directives require a track and MM:SS:FF duration.",
                    ));
                }
                cue_time(&fields[1]).map_err(|error| fail(&error))?;
                let warning = "Synthetic PREGAP/POSTGAP silence is not added; exports use INDEX 01 audio boundaries.";
                if !sheet.warnings.iter().any(|existing| existing == warning) {
                    sheet.warnings.push(warning.into());
                }
            }
            "CATALOG" | "ISRC" | "SONGWRITER" | "FLAGS" | "CDTEXTFILE" => {
                if fields.len() < 2 {
                    return Err(fail("CUE directive is missing its value."));
                }
                if directive == "CDTEXTFILE"
                    && !sheet
                        .warnings
                        .iter()
                        .any(|warning| warning == "External CD-TEXT data is not loaded.")
                {
                    sheet
                        .warnings
                        .push("External CD-TEXT data is not loaded.".into());
                }
            }
            _ => return Err(fail("Unknown or unsupported CUE directive.")),
        }
    }
    if let Some(track) = draft {
        finish_track(track, &mut sheet, &mut file_tracks, &mut file_positions)?;
    }
    if sheet.tracks.is_empty() {
        return Err("No audio tracks with INDEX 01 were found in this CUE file.".into());
    }
    if file_tracks.contains(&0) {
        return Err("Each CUE FILE section must contain at least one audio track.".into());
    }
    context.check_cancelled()?;
    Ok(sheet)
}

pub fn execute(request: &ToolRequest, context: &ToolContext) -> Result<Value, String> {
    if request.operation != "preview" {
        return Err(
            "CUE parsing supports preview; track export is handled by the encoder worker.".into(),
        );
    }
    if request.paths.len() != 1 || request.text.is_some() {
        return Err("Choose one local .cue file for preview.".into());
    }
    context.progress(None, "Reading CUE sheet");
    let text = crate::read_text(request)?;
    let path = crate::local_path(&request.paths[0])?;
    let sheet = parse_cue(&text, &path, context)?;
    let mut data = serde_json::to_value(&sheet).map_err(|error| error.to_string())?;
    for track in data["tracks"]
        .as_array_mut()
        .ok_or("Cannot serialize CUE tracks.")?
    {
        context.check_cancelled()?;
        track["startSec"] = json!(track["startFrames"].as_u64().unwrap_or(0) as f64 / 75.0);
        track["endSec"] = track["endFrames"]
            .as_u64()
            .map_or(Value::Null, |frames| json!(frames as f64 / 75.0));
    }
    data["cuePath"] = json!(path);
    Ok(
        json!({"summary":format!("{} CUE tracks ready for review",sheet.tracks.len()),"data":data,"outputs":[],"warnings":sheet.warnings}),
    )
}

#[cfg(test)]
mod tests {
    use super::*;

    fn fixture() -> (tempfile::TempDir, PathBuf) {
        let directory = tempfile::tempdir().unwrap();
        let cue = directory.path().join("album.cue");
        fs::write(&cue, b"").unwrap();
        fs::write(directory.path().join("one.wav"), b"audio").unwrap();
        fs::write(directory.path().join("two.wav"), b"audio").unwrap();
        (directory, cue)
    }

    #[test]
    fn multiple_files_keep_independent_timelines_and_exact_frames() {
        let (_directory, cue) = fixture();
        let text="TITLE \"Album\"\nPERFORMER \"Artist\"\nFILE \"one.wav\" WAVE\n TRACK 01 AUDIO\n TITLE \"One\"\n INDEX 01 00:00:01\n TRACK 02 AUDIO\n INDEX 00 00:01:00\n INDEX 01 00:02:01\nFILE \"two.wav\" WAVE\n TRACK 03 AUDIO\n INDEX 01 00:00:00\n";
        let sheet = parse_cue(text, &cue, &ToolContext::default()).unwrap();
        assert_eq!(sheet.tracks.len(), 3);
        assert_eq!(sheet.tracks[0].start_frames, 1);
        assert_eq!(sheet.tracks[0].end_frames, Some(151));
        assert_eq!(sheet.tracks[1].end_frames, None);
        assert_eq!(sheet.tracks[2].start_frames, 0);
        assert_ne!(sheet.tracks[1].source_path, sheet.tracks[2].source_path);
    }

    #[test]
    fn rejects_unsafe_references_missing_indexes_and_bad_ranges() {
        let (_directory, cue) = fixture();
        for reference in [
            "../one.wav",
            "sub/../one.wav",
            "https://example.org/a.wav",
            "C:\\one.wav",
            "\\\\server\\one.wav",
            "/one.wav",
            "one.wav:stream",
        ] {
            let text = format!("FILE \"{reference}\" WAVE\nTRACK 01 AUDIO\nINDEX 01 00:00:00");
            assert!(
                parse_cue(&text, &cue, &ToolContext::default()).is_err(),
                "{reference}"
            );
        }
        for body in ["TRACK 01 AUDIO", "TRACK 01 AUDIO\nINDEX 01 00:60:00", "TRACK 01 AUDIO\nINDEX 01 00:00:75", "TRACK 01 AUDIO\nINDEX 01 00:01:00\nTRACK 02 AUDIO\nINDEX 01 00:00:00", "TRACK 01 AUDIO\nINDEX 01 00:00:00\nINDEX 01 00:00:01", "TRACK 01 AUDIO\nINDEX 01 00:00:00\nFILE \"one.wav\" WAVE\nTRACK 02 AUDIO\nINDEX 01 00:00:00"] {
            let text=format!("FILE \"one.wav\" WAVE\n{body}");
            assert!(parse_cue(&text,&cue,&ToolContext::default()).is_err(),"{body}");
        }
    }

    #[test]
    fn subdirectory_references_are_allowed_and_empty_file_sections_rejected() {
        let (directory, cue) = fixture();
        fs::create_dir(directory.path().join("disc")).unwrap();
        fs::write(directory.path().join("disc").join("track.wav"), b"audio").unwrap();
        let text="REM an unclosed quote is a comment \"\nFILE \"disc\\track.wav\" WAVE\nTRACK 01 AUDIO\nINDEX 01 00:00:00";
        assert!(parse_cue(text, &cue, &ToolContext::default()).is_ok());
        assert!(parse_cue(
            "FILE \"one.wav\" WAVE\nFILE \"two.wav\" WAVE\nTRACK 01 AUDIO\nINDEX 01 00:00:00",
            &cue,
            &ToolContext::default()
        )
        .is_err());
    }

    #[test]
    fn later_indexes_cannot_extend_past_the_next_tracks_start() {
        let (_directory, cue) = fixture();
        let text="FILE \"one.wav\" WAVE\nTRACK 01 AUDIO\nINDEX 01 00:00:00\nINDEX 02 00:03:00\nTRACK 02 AUDIO\nINDEX 01 00:02:00";
        assert!(parse_cue(text, &cue, &ToolContext::default()).is_err());
    }

    #[cfg(unix)]
    #[test]
    fn rejects_symlink_escape_from_cue_tree() {
        let (directory, cue) = fixture();
        let outside = tempfile::tempdir().unwrap();
        fs::write(outside.path().join("outside.wav"), b"audio").unwrap();
        std::os::unix::fs::symlink(
            outside.path().join("outside.wav"),
            directory.path().join("link.wav"),
        )
        .unwrap();
        assert!(parse_cue(
            "FILE \"link.wav\" WAVE\nTRACK 01 AUDIO\nINDEX 01 00:00:00",
            &cue,
            &ToolContext::default()
        )
        .is_err());
    }
}
