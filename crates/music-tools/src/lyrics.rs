//! Local lyric transformations. Parsing is strict about time ranges and never drops
//! malformed input silently: each ignored line is returned as a diagnostic.
use crate::{ToolContext, ToolRequest};
use serde::Serialize;
use serde_json::{json, Value};
use std::{collections::BTreeMap, path::Path};

const MAX_ITEMS: usize = 50_000;

#[derive(Debug, Clone, Serialize)]
#[serde(rename_all = "camelCase")]
struct Issue {
    line: usize,
    #[serde(rename = "type")]
    kind: &'static str,
    severity: &'static str,
    message: String,
}

impl Issue {
    fn new(
        line: usize,
        kind: &'static str,
        severity: &'static str,
        message: impl Into<String>,
    ) -> Self {
        Self {
            line,
            kind,
            severity,
            message: message.into(),
        }
    }
}

#[derive(Debug)]
struct TimedLine {
    time: i64,
    text: String,
}

#[derive(Default)]
struct ParsedLrc {
    lines: Vec<TimedLine>,
    metadata: BTreeMap<String, String>,
    issues: Vec<Issue>,
}

fn decimal(value: &str, min: usize, max: usize) -> Option<i64> {
    if !(min..=max).contains(&value.len()) || !value.bytes().all(|b| b.is_ascii_digit()) {
        return None;
    }
    value.parse().ok()
}

/// LRC's dot form is decimal seconds. The legacy colon fraction is centiseconds.
fn parse_timestamp(tag: &str) -> Option<i64> {
    let (negative, tag) = tag.strip_prefix('-').map_or((false, tag), |s| (true, s));
    let (minute, rest) = tag.split_once(':')?;
    let minute = decimal(minute, 1, 9)?;
    let (second, fraction, legacy) = if let Some((s, f)) = rest.split_once('.') {
        (s, Some(f), false)
    } else if let Some((s, f)) = rest.split_once(':') {
        (s, Some(f), true)
    } else {
        (rest, None, false)
    };
    let second = decimal(second, 2, 2)?;
    if second >= 60 {
        return None;
    }
    let fraction_ms = match fraction {
        Some(f) if legacy => {
            decimal(f, 1, 3)?;
            let first_two = &f[..f.len().min(2)];
            first_two.parse::<i64>().ok()? * if first_two.len() == 1 { 100 } else { 10 }
        }
        Some(f) => {
            decimal(f, 1, 3)?
                * match f.len() {
                    1 => 100,
                    2 => 10,
                    _ => 1,
                }
        }
        None => 0,
    };
    let ms = minute
        .checked_mul(60_000)?
        .checked_add(second * 1000 + fraction_ms)?;
    Some(if negative { -ms } else { ms })
}

fn lrc_time(ms: i64, digits: usize) -> String {
    let negative = if ms < 0 { "-" } else { "" };
    let ms = ms.unsigned_abs();
    let fraction = if digits == 2 {
        format!("{:02}", ms % 1000 / 10)
    } else {
        format!("{:03}", ms % 1000)
    };
    format!(
        "{negative}{:02}:{:02}.{fraction}",
        ms / 60_000,
        ms / 1000 % 60
    )
}

fn metadata(tag: &str) -> Option<(String, String)> {
    let (key, value) = tag.split_once(':')?;
    let key = key.trim().to_ascii_lowercase();
    if matches!(
        key.as_str(),
        "ti" | "ar" | "al" | "by" | "offset" | "re" | "ve" | "length"
    ) {
        Some((key, value.trim().to_string()))
    } else {
        None
    }
}

fn prefix_tags(mut line: &str) -> (Vec<&str>, &str) {
    let mut tags = Vec::new();
    while let Some(after) = line.strip_prefix('[') {
        let Some(end) = after.find(']') else {
            break;
        };
        tags.push(&after[..end]);
        line = &after[end + 1..];
        if tags.len() > MAX_ITEMS {
            break;
        }
    }
    (tags, line)
}

fn parse_lrc(text: &str, context: &ToolContext) -> Result<ParsedLrc, String> {
    let mut parsed = ParsedLrc::default();
    let mut seen: BTreeMap<i64, Vec<(usize, String)>> = BTreeMap::new();
    let mut last = None;
    let mut tag_count = 0;
    for (index, raw) in text.split('\n').enumerate() {
        context.check_cancelled()?;
        if index >= MAX_ITEMS {
            return Err("Lyrics exceed the 50,000-line processing limit.".into());
        }
        let line = index + 1;
        let raw = raw.trim();
        if raw.is_empty() {
            continue;
        }
        let (tags, rest) = prefix_tags(raw);
        tag_count += tags.len();
        if tag_count > MAX_ITEMS {
            return Err("Lyrics exceed the 50,000-tag processing limit.".into());
        }
        if tags.is_empty() {
            parsed.issues.push(Issue::new(
                line,
                if raw.starts_with('[') {
                    "invalid_timestamp"
                } else {
                    "missing_timestamp"
                },
                if raw.starts_with('[') {
                    "error"
                } else {
                    "warning"
                },
                "No complete timestamp tag was found; this line will not sync.",
            ));
            continue;
        }
        let mut timed = false;
        for tag in tags {
            context.check_cancelled()?;
            if let Some((key, value)) = metadata(tag) {
                if key == "offset" && value.parse::<i64>().is_err() {
                    parsed.issues.push(Issue::new(
                        line,
                        "metadata_format",
                        "error",
                        "The offset metadata must contain an integer number of milliseconds.",
                    ));
                }
                parsed.metadata.insert(key, value);
                continue;
            }
            let Some(time) = parse_timestamp(tag) else {
                parsed.issues.push(Issue::new(
                    line,
                    "invalid_timestamp",
                    "error",
                    format!("Invalid timestamp [{tag}]; seconds must be 00–59."),
                ));
                continue;
            };
            if parsed.lines.len() >= MAX_ITEMS {
                return Err("Lyrics exceed the 50,000-timestamp processing limit.".into());
            }
            timed = true;
            if time < 0 {
                parsed.issues.push(Issue::new(line, "negative_timestamp", "warning", "A negative timestamp cannot be represented in SRT and is clamped during conversion."));
            }
            let trimmed = rest.trim();
            let entries = seen.entry(time).or_default();
            if !entries.is_empty()
                && (trimmed.is_empty()
                    || entries.len() >= 3
                    || entries
                        .iter()
                        .any(|(_, text)| text.is_empty() || text == trimmed))
            {
                let previous = entries[0].0;
                parsed.issues.push(Issue::new(
                    line,
                    "duplicate_timestamp",
                    "warning",
                    format!(
                        "Timestamp [{}] also occurs on line {previous}.",
                        lrc_time(time, 3)
                    ),
                ));
            }
            entries.push((line, trimmed.to_string()));
            if last.is_some_and(|previous| previous > time) {
                parsed.issues.push(Issue::new(
                    line,
                    "time_order",
                    "warning",
                    "Timestamps are not in chronological order.",
                ));
            }
            last = Some(time);
            parsed.lines.push(TimedLine {
                time,
                text: rest.trim().to_string(),
            });
        }
        if timed && rest.trim().is_empty() {
            parsed.issues.push(Issue::new(
                line,
                "empty_text",
                "info",
                "Timestamp with empty lyric text.",
            ));
        }
    }
    if parsed.lines.is_empty() {
        parsed.issues.push(Issue::new(
            1,
            "no_timestamps",
            "error",
            "No valid lyric timestamps were found.",
        ));
    }
    Ok(parsed)
}

fn bool_option(request: &ToolRequest, key: &str, default: bool) -> Result<bool, String> {
    match request.options.get(key) {
        None => Ok(default),
        Some(value) => value
            .as_bool()
            .ok_or_else(|| format!("{key} must be a boolean.")),
    }
}

fn integer_option(request: &ToolRequest, key: &str, default: i64) -> Result<i64, String> {
    match request.options.get(key) {
        None => Ok(default),
        Some(value) => value
            .as_i64()
            .ok_or_else(|| format!("{key} must be an integer.")),
    }
}

fn shift(
    text: &str,
    offset: i64,
    clamp: bool,
    digits: usize,
    context: &ToolContext,
) -> Result<(String, usize), String> {
    let mut output = String::with_capacity(text.len());
    let mut clamped = 0;
    let mut count = 0;
    for (index, raw) in text.split_inclusive('\n').enumerate() {
        context.check_cancelled()?;
        if index >= MAX_ITEMS {
            return Err("Lyrics exceed the 50,000-line processing limit.".into());
        }
        let newline = if raw.ends_with("\r\n") {
            "\r\n"
        } else if raw.ends_with('\n') {
            "\n"
        } else {
            ""
        };
        let body = &raw[..raw.len() - newline.len()];
        let trimmed = body.trim_start();
        let leading = &body[..body.len() - trimmed.len()];
        let (tags, rest) = prefix_tags(trimmed);
        if tags.is_empty() || offset == 0 {
            output.push_str(raw);
            continue;
        }
        output.push_str(leading);
        for tag in tags {
            context.check_cancelled()?;
            count += 1;
            if count > MAX_ITEMS {
                return Err("Lyrics exceed the 50,000-tag processing limit.".into());
            }
            output.push('[');
            if let Some(time) = parse_timestamp(tag) {
                let shifted = time
                    .checked_add(offset)
                    .ok_or("The offset exceeds the supported timestamp range.")?;
                let shifted = if clamp && shifted < 0 {
                    clamped += 1;
                    0
                } else {
                    shifted
                };
                output.push_str(&lrc_time(shifted, digits));
            } else {
                output.push_str(tag);
            }
            output.push(']');
        }
        output.push_str(rest);
        output.push_str(newline);
    }
    Ok((output, clamped))
}

fn srt_time(ms: i64) -> String {
    format!(
        "{:02}:{:02}:{:02},{:03}",
        ms / 3_600_000,
        ms / 60_000 % 60,
        ms / 1000 % 60,
        ms % 1000
    )
}

fn lrc_to_srt(parsed: &ParsedLrc, tail: i64, context: &ToolContext) -> Result<String, String> {
    // Equal starts form one multiline block, rather than overlapping zero-length cues.
    // Empty lyrics still mark a boundary and can terminate the preceding cue.
    let mut grouped: BTreeMap<i64, Vec<&str>> = BTreeMap::new();
    for line in &parsed.lines {
        context.check_cancelled()?;
        let group = grouped.entry(line.time.max(0)).or_default();
        if !line.text.is_empty() {
            group.push(&line.text);
        }
    }
    let mut output = Vec::new();
    let mut entries = grouped.iter().peekable();
    while let Some((&start, lines)) = entries.next() {
        context.check_cancelled()?;
        let end = match entries.peek() {
            Some((next, _)) if **next - start > 1 => **next - 1,
            Some((next, _)) => **next,
            None => start
                .checked_add(tail)
                .ok_or("Subtitle end timestamp overflow.")?,
        };
        if lines.is_empty() {
            continue;
        }
        output.push(format!(
            "{}\n{} --> {}\n{}",
            output.len() + 1,
            srt_time(start),
            srt_time(end),
            lines.join("\n")
        ));
    }
    if output.is_empty() {
        return Err("No nonempty timed lyrics could be converted to SRT.".into());
    }
    Ok(output.join("\n\n"))
}

fn parse_srt_time(value: &str) -> Option<i64> {
    let (h, rest) = value.split_once(':')?;
    let (m, rest) = rest.split_once(':')?;
    let (s, fraction) = rest.split_once(',').or_else(|| rest.split_once('.'))?;
    let h = decimal(h, 1, 9)?;
    let m = decimal(m, 2, 2)?;
    let s = decimal(s, 2, 2)?;
    let ms = decimal(fraction, 3, 3)?;
    if m >= 60 || s >= 60 {
        return None;
    }
    h.checked_mul(3_600_000)?
        .checked_add(m * 60_000 + s * 1000 + ms)
}

fn srt_to_lrc(
    text: &str,
    multiline: bool,
    digits: usize,
    context: &ToolContext,
) -> Result<(String, Vec<Issue>), String> {
    let mut issues = Vec::new();
    let mut blocks: Vec<(i64, String)> = Vec::new();
    let mut current: Vec<(usize, &str)> = Vec::new();
    let mut handle_block = |block: &mut Vec<(usize, &str)>| -> Result<(), String> {
        context.check_cancelled()?;
        if block.is_empty() {
            return Ok(());
        }
        let skip_index = block[0].1.trim().bytes().all(|b| b.is_ascii_digit());
        let timeline = usize::from(skip_index);
        let line = block[0].0;
        let valid = (|| {
            let (_, raw) = block.get(timeline)?;
            let (start, end) = raw.trim().split_once("-->")?;
            let start = parse_srt_time(start.trim())?;
            let end = parse_srt_time(end.split_whitespace().next()?)?;
            if end <= start {
                return None;
            }
            Some(start)
        })();
        if let Some(start) = valid {
            let text_lines: Vec<_> = block
                .iter()
                .skip(timeline + 1)
                .map(|(_, s)| s.trim())
                .filter(|s| !s.is_empty())
                .collect();
            if text_lines.is_empty() {
                issues.push(Issue::new(
                    line,
                    "empty_text",
                    "info",
                    "Subtitle block has no text and was skipped.",
                ));
            } else if multiline {
                // Repeating the time keeps each physical LRC line synchronized.
                let text = text_lines
                    .iter()
                    .map(|text| format!("[{}]{text}", lrc_time(start, digits)))
                    .collect::<Vec<_>>()
                    .join("\n");
                blocks.push((start, text));
            } else {
                blocks.push((
                    start,
                    format!("[{}]{}", lrc_time(start, digits), text_lines.join(" ")),
                ));
            }
        } else {
            issues.push(Issue::new(
                line,
                "invalid_srt_block",
                "error",
                "Invalid SRT timing or end time; this block was skipped.",
            ));
        }
        block.clear();
        Ok(())
    };
    for (index, raw) in text.split('\n').enumerate() {
        context.check_cancelled()?;
        if index >= MAX_ITEMS {
            return Err("Subtitles exceed the 50,000-line processing limit.".into());
        }
        if raw.trim().is_empty() {
            handle_block(&mut current)?;
        } else {
            current.push((index + 1, raw.trim_end_matches('\r')));
        }
    }
    handle_block(&mut current)?;
    blocks.sort_by_key(|(time, _)| *time);
    if blocks.is_empty() {
        return Err("No valid subtitle blocks were found in SRT input.".into());
    }
    Ok((
        blocks
            .into_iter()
            .map(|(_, text)| text)
            .collect::<Vec<_>>()
            .join("\n"),
        issues,
    ))
}

pub fn execute(request: &ToolRequest, context: &ToolContext) -> Result<Value, String> {
    if !matches!(request.operation.as_str(), "run" | "export") {
        return Err("Lyrics support run or export operations.".into());
    }
    if request.tool == "lrc-validator" && request.operation != "run" {
        return Err("The lyric validator is read only; save its analysis from the UI.".into());
    }
    if request.text.is_some() && !request.paths.is_empty() {
        return Err("Choose either lyric text or one lyric file.".into());
    }
    let text = crate::read_text(request)?;
    context.check_cancelled()?;
    context.progress(None, "Parsing lyrics");
    let digits = integer_option(request, "millisecondDigits", 3)?;
    if digits != 2 && digits != 3 {
        return Err("millisecondDigits must be 2 or 3.".into());
    }
    let mut warnings = Vec::new();
    let (output, data) = match request.tool.as_str() {
        "lrc-validator" => {
            let parsed = parse_lrc(&text, context)?;
            let error_count = parsed
                .issues
                .iter()
                .filter(|issue| issue.severity == "error")
                .count();
            return Ok(
                json!({"summary": if error_count == 0 { "Lyrics checked" } else { "Lyrics contain format errors" },
                "data":{"issues":parsed.issues,"metadata":parsed.metadata,"timestampCount":parsed.lines.len(),"errorCount":error_count},"outputs":[],"warnings":[]}),
            );
        }
        "lrc-offset" => {
            let offset = integer_option(request, "offsetMs", 0)?;
            let clamp = bool_option(request, "clampNegative", true)?;
            let parsed = parse_lrc(&text, context)?;
            let (output, clamped) = shift(&text, offset, clamp, digits as usize, context)?;
            if clamped > 0 {
                warnings.push(format!(
                    "{clamped} negative timestamps were clamped to zero."
                ));
            }
            (
                output,
                json!({"issues":parsed.issues,"clampedCount":clamped,"offsetMs":offset}),
            )
        }
        "lrc-to-srt" => {
            let tail = integer_option(request, "tailDurationMs", 3000)?;
            if !(1..=86_400_000).contains(&tail) {
                return Err("tailDurationMs must be between 1 and 86400000.".into());
            }
            let parsed = parse_lrc(&text, context)?;
            if !parsed.metadata.is_empty() {
                warnings.push("LRC metadata tags are omitted from SRT; embedded offset metadata is not applied.".into());
            }
            let output = lrc_to_srt(&parsed, tail, context)?;
            (output, json!({"issues":parsed.issues}))
        }
        "srt-to-lrc" => {
            let multiline = bool_option(request, "preserveMultiline", true)?;
            let (output, issues) = srt_to_lrc(&text, multiline, digits as usize, context)?;
            if !issues.is_empty() {
                warnings.push(
                    "Some subtitle blocks were skipped; review the returned diagnostics.".into(),
                );
            }
            (output, json!({"issues":issues}))
        }
        _ => return Err("Unknown lyrics tool.".into()),
    };
    context.check_cancelled()?;
    let mut outputs = Vec::new();
    if request.operation == "export" {
        let destination = request
            .output_path
            .as_deref()
            .ok_or("Choose a new output path before exporting.")?;
        let path = crate::local_path(destination)?;
        if let Some(input) = request.paths.first() {
            let source = std::fs::canonicalize(input).map_err(|error| error.to_string())?;
            if let Ok(target) = std::fs::canonicalize(&path) {
                if source == target {
                    return Err("Export cannot overwrite the input lyric file.".into());
                }
            }
        }
        crate::write_new_output(Path::new(&path), output.as_bytes(), context)?;
        outputs.push(path.to_string_lossy().into_owned());
    }
    context.check_cancelled()?;
    Ok(
        json!({"summary":"Lyrics processed","text":output,"data":data,"outputs":outputs,"warnings":warnings}),
    )
}

#[cfg(test)]
mod tests {
    use super::*;

    fn request(tool: &str, text: &str, options: Value) -> ToolRequest {
        serde_json::from_value(
            json!({"id":"lyrics-test","tool":tool,"text":text,"options":options}),
        )
        .unwrap()
    }

    #[test]
    fn strict_time_ranges_and_legacy_fraction() {
        assert_eq!(parse_timestamp("123:59.123"), Some(7_439_123));
        assert_eq!(parse_timestamp("01:02:3"), Some(62_300));
        assert_eq!(parse_timestamp("01:02:345"), Some(62_340));
        for malformed in ["01:60.00", "01:00.0000", "01:2.01", "x:00", "1:00."] {
            assert_eq!(parse_timestamp(malformed), None);
        }
    }

    #[test]
    fn offset_preserves_metadata_multiple_times_and_crlf() {
        let input = "[ar:Artist]\r\n  [00:00.100][00:01.234] Hi\r\n[bad]kept\r\n";
        let (actual, clamped) = shift(input, -200, true, 3, &ToolContext::default()).unwrap();
        assert_eq!(clamped, 1);
        assert_eq!(
            actual,
            "[ar:Artist]\r\n  [00:00.000][00:01.034] Hi\r\n[bad]kept\r\n"
        );
        let (signed, _) = shift("[00:00.100]A", -200, false, 3, &ToolContext::default()).unwrap();
        assert_eq!(signed, "[-00:00.100]A");
        assert_eq!(parse_timestamp("-00:00.100"), Some(-100));
    }

    #[test]
    fn validator_reports_line_numbers_duplicate_order_and_bad_seconds() {
        let value = execute(
            &request(
                "lrc-validator",
                "[00:02.00][00:01.00]A\n[00:01.00]A\n[00:61.00]bad\nplain",
                json!({}),
            ),
            &ToolContext::default(),
        )
        .unwrap();
        let issues = value["data"]["issues"].as_array().unwrap();
        for kind in [
            "time_order",
            "duplicate_timestamp",
            "invalid_timestamp",
            "missing_timestamp",
        ] {
            assert!(issues.iter().any(|i| i["type"] == kind));
        }
        assert!(issues
            .iter()
            .any(|i| i["type"] == "invalid_timestamp" && i["line"] == 3));
    }

    #[test]
    fn lrc_to_srt_groups_same_starts_and_uses_empty_boundary() {
        let value = execute(
            &request(
                "lrc-to-srt",
                "[00:01.100][00:03.200]A\n[00:01.100]B\n[00:02.000]\n[00:04.000]Tail",
                json!({}),
            ),
            &ToolContext::default(),
        )
        .unwrap();
        assert_eq!(value["text"], "1\n00:00:01,100 --> 00:00:01,999\nA\nB\n\n2\n00:00:03,200 --> 00:00:03,999\nA\n\n3\n00:00:04,000 --> 00:00:07,000\nTail");
    }

    #[test]
    fn srt_multiline_each_line_remains_timed_and_bad_blocks_reported() {
        let input = "1\r\n00:00:01,123 --> 00:00:02,000\r\nA\r\nB\r\n\r\n2\r\n00:61:00,000 --> 00:62:00,000\r\nInvalid\r\n";
        let value = execute(
            &request("srt-to-lrc", input, json!({})),
            &ToolContext::default(),
        )
        .unwrap();
        assert_eq!(value["text"], "[00:01.123]A\n[00:01.123]B");
        assert_eq!(value["data"]["issues"][0]["line"], 6);
        let value = execute(
            &request("srt-to-lrc", input, json!({"preserveMultiline":false})),
            &ToolContext::default(),
        )
        .unwrap();
        assert_eq!(value["text"], "[00:01.123]A B");
    }

    #[test]
    fn utf16_input_exports_new_utf8_without_overwrite() {
        let directory = tempfile::tempdir().unwrap();
        let input = directory.path().join("lyrics.lrc");
        let output = directory.path().join("shifted.lrc");
        let mut bytes = vec![0xff, 0xfe];
        bytes.extend("[00:01.123]歌词".encode_utf16().flat_map(u16::to_le_bytes));
        std::fs::write(&input, &bytes).unwrap();
        let request: ToolRequest = serde_json::from_value(json!({"id":"utf16","tool":"lrc-offset","operation":"export","paths":[input],"outputPath":output,"options":{"offsetMs":1}})).unwrap();
        execute(&request, &ToolContext::default()).unwrap();
        assert_eq!(std::fs::read_to_string(&output).unwrap(), "[00:01.124]歌词");
        assert!(execute(&request, &ToolContext::default()).is_err());
        assert_eq!(std::fs::read(&input).unwrap(), bytes);
    }

    #[test]
    fn cancellation_and_invalid_options_fail() {
        let context = ToolContext::default();
        context
            .cancelled
            .store(true, std::sync::atomic::Ordering::Release);
        assert_eq!(
            execute(&request("lrc-offset", "[00:01]A", json!({})), &context).unwrap_err(),
            "cancelled"
        );
        assert!(execute(
            &request("lrc-offset", "[00:01]A", json!({"offsetMs":0.5})),
            &ToolContext::default()
        )
        .is_err());
    }

    #[test]
    fn translations_share_timestamps_but_duplicate_text_empty_and_fourth_rows_warn() {
        for (text, warnings) in [
            ("[00:01]Hello\n[00:01]你好", 0),
            ("[00:01]Hello\n[00:01]你好\n[00:01]ni hao", 0),
            ("[00:01]Hello\n[00:01]Hello", 1),
            ("[00:01]\n[00:01]", 1),
            ("[00:01]A\n[00:01]B\n[00:01]C\n[00:01]D", 1),
        ] {
            let parsed = parse_lrc(text, &ToolContext::default()).unwrap();
            assert_eq!(
                parsed
                    .issues
                    .iter()
                    .filter(|issue| issue.kind == "duplicate_timestamp")
                    .count(),
                warnings,
                "{text}"
            );
        }
    }
}
