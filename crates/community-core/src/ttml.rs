//! Bounded TTML lyric profile. This is a fresh parser of the W3C/Apple vocabulary,
//! not an import of another lyric parser implementation.
use crate::lyrics::{LyricsCandidate, LyricsContentKind, LyricsLine, LyricsSourceKind, LyricsWord};
use quick_xml::{events::Event, Reader};
use std::{collections::HashMap, io::Read, path::Path};

const TT: &str = "http://www.w3.org/ns/ttml";
const TTM: &str = "http://www.w3.org/ns/ttml#metadata";
const TTS: &str = "http://www.w3.org/ns/ttml#styling";
const TTP: &str = "http://www.w3.org/ns/ttml#parameter";
const ITUNES: &str = "http://music.apple.com/lyric-ttml-internal";
const ITUNES_LEGACY: &str = "http://itunes.apple.com/lyric-ttml-extensions";
const AMLL: &str = "http://www.example.com/ns/amll";
const XML: &str = "http://www.w3.org/XML/1998/namespace";
const MAX_TTML_BYTES: usize = 2 * 1024 * 1024;
const MAX_DEPTH: usize = 48;
const MAX_NODES: usize = 100_000;

pub(super) fn read_ttml(path: &Path) -> Result<String, String> {
    let file = std::fs::File::open(path)
        .map_err(|e| format!("Failed to open TTML '{}': {e}", path.display()))?;
    if file
        .metadata()
        .map_err(|e| format!("Failed to stat TTML '{}': {e}", path.display()))?
        .len()
        > MAX_TTML_BYTES as u64
    {
        return Err(format!(
            "TTML '{}' exceeds the 2 MiB input limit",
            path.display()
        ));
    }
    let mut bytes = Vec::new();
    file.take((MAX_TTML_BYTES + 1) as u64)
        .read_to_end(&mut bytes)
        .map_err(|e| format!("Failed to read TTML '{}': {e}", path.display()))?;
    if bytes.len() > MAX_TTML_BYTES {
        return Err(format!(
            "TTML '{}' exceeds the 2 MiB input limit",
            path.display()
        ));
    }
    let bytes = bytes.strip_prefix(&[0xef, 0xbb, 0xbf]).unwrap_or(&bytes);
    String::from_utf8(bytes.to_vec()).map_err(|_| format!("TTML '{}' is not UTF-8", path.display()))
}

#[derive(Debug)]
enum Child {
    Element(Node),
    Text(String),
}

#[derive(Debug)]
struct Node {
    raw: String,
    uri: String,
    local: String,
    attrs: Vec<(String, String, String)>,
    children: Vec<Child>,
}

impl Node {
    fn attr(&self, uri: &str, local: &str) -> Option<&str> {
        self.attrs
            .iter()
            .find(|(u, l, _)| u == uri && l == local)
            .map(|(_, _, v)| v.as_str())
    }
    fn descendants<'a>(&'a self, uri: &str, local: &str, out: &mut Vec<&'a Node>) {
        for child in &self.children {
            if let Child::Element(node) = child {
                if node.uri == uri && node.local == local {
                    out.push(node);
                }
                node.descendants(uri, local, out);
            }
        }
    }
    fn all_text(&self) -> String {
        let mut text = String::new();
        for child in &self.children {
            match child {
                Child::Text(s) => text.push_str(s),
                Child::Element(n) => text.push_str(&n.all_text()),
            }
        }
        text
    }
}

fn qualified(
    raw: &str,
    namespaces: &HashMap<String, String>,
    attribute: bool,
) -> Result<(String, String), String> {
    if let Some((prefix, local)) = raw.split_once(':') {
        let uri = namespaces
            .get(prefix)
            .ok_or_else(|| format!("TTML uses undeclared namespace prefix '{prefix}'"))?;
        Ok((
            if uri == ITUNES_LEGACY {
                ITUNES.to_string()
            } else {
                uri.clone()
            },
            local.to_string(),
        ))
    } else {
        Ok((
            if attribute {
                String::new()
            } else {
                namespaces.get("").cloned().unwrap_or_default()
            },
            raw.to_string(),
        ))
    }
}

fn make_node(
    start: &quick_xml::events::BytesStart<'_>,
    parent_ns: &HashMap<String, String>,
    decoder: quick_xml::encoding::Decoder,
) -> Result<(Node, HashMap<String, String>), String> {
    let mut ns = parent_ns.clone();
    let mut raw_attrs = Vec::new();
    for attr in start.attributes() {
        let attr = attr.map_err(|e| format!("TTML attribute error: {e}"))?;
        let key = std::str::from_utf8(attr.key.as_ref())
            .map_err(|_| "TTML attribute name is not UTF-8")?
            .to_string();
        let value = attr
            .decode_and_unescape_value(decoder)
            .map_err(|e| format!("TTML attribute value error: {e}"))?
            .into_owned();
        if key == "xmlns" {
            ns.insert(String::new(), value);
        } else if let Some(prefix) = key.strip_prefix("xmlns:") {
            ns.insert(prefix.to_string(), value);
        } else {
            raw_attrs.push((key, value));
        }
    }
    let raw = std::str::from_utf8(start.name().as_ref())
        .map_err(|_| "TTML element name is not UTF-8")?
        .to_string();
    let (uri, local) = qualified(&raw, &ns, false)?;
    let mut attrs = Vec::new();
    for (key, value) in raw_attrs {
        let (uri, local) = qualified(&key, &ns, true)?;
        attrs.push((uri, local, value));
    }
    Ok((
        Node {
            raw,
            uri,
            local,
            attrs,
            children: Vec::new(),
        },
        ns,
    ))
}

fn parse_xml(input: &str) -> Result<Node, String> {
    if input.len() > MAX_TTML_BYTES {
        return Err("TTML exceeds the 2 MiB input limit".into());
    }
    let mut reader = Reader::from_str(input);
    reader.config_mut().trim_text(false);
    let mut stack: Vec<(Node, HashMap<String, String>)> = Vec::new();
    let mut root = None;
    let mut node_count = 0;
    loop {
        let event = reader
            .read_event()
            .map_err(|e| format!("Invalid TTML XML: {e}"))?;
        let empty = matches!(event, Event::Empty(_));
        match event {
            Event::Start(e) | Event::Empty(e) => {
                node_count += 1;
                if node_count > MAX_NODES {
                    return Err("TTML exceeds the element limit".into());
                }
                if stack.len() >= MAX_DEPTH {
                    return Err("TTML exceeds the nesting limit".into());
                }
                let parent_ns = stack
                    .last()
                    .map(|(_, ns)| ns.clone())
                    .unwrap_or_else(|| HashMap::from([("xml".into(), XML.into())]));
                let (node, ns) = make_node(&e, &parent_ns, reader.decoder())?;
                if empty {
                    attach_node(node, &mut stack, &mut root)?;
                } else {
                    stack.push((node, ns));
                }
            }
            Event::End(e) => {
                let (node, _) = stack.pop().ok_or("TTML has an unexpected closing tag")?;
                if node.raw.as_bytes() != e.name().as_ref() {
                    return Err("TTML has mismatched XML tags".into());
                }
                attach_node(node, &mut stack, &mut root)?;
            }
            Event::Text(e) => {
                let decoded = e
                    .xml_content()
                    .map_err(|e| format!("Invalid TTML text: {e}"))?;
                let value = quick_xml::escape::unescape(&decoded)
                    .map_err(|e| format!("Invalid TTML entity: {e}"))?;
                if let Some((node, _)) = stack.last_mut() {
                    node.children.push(Child::Text(value.into_owned()));
                } else if !value.trim().is_empty() {
                    return Err("TTML has text outside its root".into());
                }
            }
            Event::CData(e) => {
                let value = e
                    .xml_content()
                    .map_err(|e| format!("Invalid TTML CDATA: {e}"))?;
                if let Some((node, _)) = stack.last_mut() {
                    node.children.push(Child::Text(value.into_owned()));
                }
            }
            Event::GeneralRef(e) => {
                let value = if let Some(ch) = e
                    .resolve_char_ref()
                    .map_err(|e| format!("Invalid TTML character reference: {e}"))?
                {
                    ch.to_string()
                } else {
                    match e
                        .decode()
                        .map_err(|e| format!("Invalid TTML entity: {e}"))?
                        .as_ref()
                    {
                        "amp" => "&",
                        "lt" => "<",
                        "gt" => ">",
                        "quot" => "\"",
                        "apos" => "'",
                        other => return Err(format!("Unsupported TTML entity '&{other};'")),
                    }
                    .to_string()
                };
                if let Some((node, _)) = stack.last_mut() {
                    node.children.push(Child::Text(value));
                }
            }
            Event::DocType(_) => return Err("TTML DTD declarations are not supported".into()),
            Event::Eof => break,
            _ => {}
        }
    }
    if !stack.is_empty() {
        return Err("TTML XML ended before its closing tag".into());
    }
    root.ok_or_else(|| "TTML has no root element".into())
}

fn attach_node(
    node: Node,
    stack: &mut [(Node, HashMap<String, String>)],
    root: &mut Option<Node>,
) -> Result<(), String> {
    if let Some((parent, _)) = stack.last_mut() {
        parent.children.push(Child::Element(node));
    } else if root.replace(node).is_some() {
        return Err("TTML has multiple root elements".into());
    }
    Ok(())
}

fn parse_time(raw: &str) -> Result<f64, String> {
    let value = raw.trim();
    let parsed = if let Some(n) = value.strip_suffix("ms") {
        n.parse::<f64>().ok().map(|v| v / 1000.0)
    } else if let Some(n) = value.strip_suffix('s') {
        n.parse::<f64>().ok()
    } else if let Some(n) = value.strip_suffix('m') {
        n.parse::<f64>().ok().map(|v| v * 60.0)
    } else if let Some(n) = value.strip_suffix('h') {
        n.parse::<f64>().ok().map(|v| v * 3600.0)
    } else if value.contains(':') {
        let parts: Vec<&str> = value.split(':').collect();
        match parts.as_slice() {
            [m, s] => m
                .parse::<f64>()
                .ok()
                .zip(s.parse::<f64>().ok())
                .map(|(m, s)| m * 60.0 + s),
            [h, m, s] => h
                .parse::<f64>()
                .ok()
                .zip(m.parse::<f64>().ok())
                .zip(s.parse::<f64>().ok())
                .map(|((h, m), s)| h * 3600.0 + m * 60.0 + s),
            _ => None,
        }
    } else {
        value.parse::<f64>().ok()
    };
    parsed
        .filter(|v| v.is_finite() && *v >= 0.0)
        .ok_or_else(|| {
            format!(
                "Unsupported TTML time expression '{value}' (frame/tick timing is not supported)"
            )
        })
}

fn timed(
    node: &Node,
    parent_start: f64,
    parent_end: Option<f64>,
    absolute: bool,
) -> Result<(f64, Option<f64>), String> {
    if node.attr("", "timeContainer").is_some_and(|v| v != "par") {
        return Err("TTML sequential time containers are not supported".into());
    }
    let base = if absolute { 0.0 } else { parent_start };
    let begin = node
        .attr("", "begin")
        .map(parse_time)
        .transpose()?
        .map(|v| base + v)
        .unwrap_or(parent_start);
    let end = node
        .attr("", "end")
        .map(parse_time)
        .transpose()?
        .map(|v| base + v);
    let dur = node.attr("", "dur").map(parse_time).transpose()?;
    let end = [end, dur.map(|v| begin + v), parent_end]
        .into_iter()
        .flatten()
        .reduce(f64::min);
    if end.is_some_and(|v| v < begin) {
        return Err("TTML end precedes begin".into());
    }
    Ok((begin, end))
}

fn normalized_fragment(value: &str, preserve: bool) -> String {
    if preserve {
        return value.to_string();
    }
    if value.contains('\n') && value.trim().is_empty() {
        return String::new();
    }
    let mut output = String::new();
    let mut whitespace = false;
    for ch in value.chars() {
        if ch.is_whitespace() {
            if !whitespace {
                output.push(' ');
                whitespace = true;
            }
        } else {
            output.push(ch);
            whitespace = false;
        }
    }
    output
}

#[derive(Default)]
struct Inline {
    text: String,
    words: Vec<LyricsWord>,
    translation: Vec<String>,
    roman: Vec<String>,
    backgrounds: Vec<LyricsLine>,
}

fn inline(
    node: &Node,
    start: f64,
    end: Option<f64>,
    absolute: bool,
    preserve: bool,
    agent: &Option<String>,
) -> Result<Inline, String> {
    let mut out = Inline::default();
    let preserve = match node.attr(XML, "space") {
        Some("preserve") => true,
        Some("default") => false,
        _ => preserve,
    };
    for child in &node.children {
        match child {
            Child::Text(value) => {
                let fragment = normalized_fragment(value, preserve);
                if !fragment.is_empty() && fragment.trim().is_empty() {
                    if let Some(word) = out.words.last_mut() {
                        word.text.push_str(&fragment);
                    }
                }
                out.text.push_str(&fragment);
            }
            Child::Element(span) if span.uri == TT && span.local == "span" => {
                let (s, e) = timed(span, start, end, absolute)?;
                let role = span.attr(TTM, "role").unwrap_or("");
                let nested = inline(span, s, e, absolute, preserve, agent)?;
                match role {
                    "x-translation" => out.translation.push(nested.text.trim().to_string()),
                    "x-roman" => out.roman.push(nested.text.trim().to_string()),
                    "x-bg" => {
                        if !nested.text.trim().is_empty() {
                            let bg_start = if span.attr("", "begin").is_some() {
                                s
                            } else {
                                nested
                                    .words
                                    .iter()
                                    .map(|w| w.start_time)
                                    .reduce(f64::min)
                                    .unwrap_or(s)
                            };
                            let bg_end = if span.attr("", "end").is_some()
                                || span.attr("", "dur").is_some()
                            {
                                e
                            } else {
                                nested
                                    .words
                                    .iter()
                                    .map(|w| w.end_time)
                                    .reduce(f64::max)
                                    .or(e)
                            };
                            out.backgrounds.push(LyricsLine {
                                index: 0,
                                text: nested.text.trim().to_string(),
                                start_time: Some(bg_start),
                                end_time: bg_end,
                                translated_lyric: nested.translation.join("\n"),
                                roman_lyric: nested.roman.join("\n"),
                                words: nested.words,
                                is_bg: true,
                                is_duet: false,
                                agent: agent.clone(),
                            });
                        }
                        out.backgrounds.extend(nested.backgrounds);
                    }
                    _ => {
                        if !nested.text.is_empty()
                            && ["begin", "end", "dur"]
                                .iter()
                                .any(|key| span.attr("", key).is_some())
                            && e.is_some_and(|end| end > s)
                            && nested.words.is_empty()
                        {
                            out.words.push(LyricsWord {
                                text: nested.text.clone(),
                                start_time: s,
                                end_time: e.unwrap(),
                            });
                        } else {
                            out.words.extend(nested.words);
                        }
                        out.text.push_str(&nested.text);
                        out.translation.extend(nested.translation);
                        out.roman.extend(nested.roman);
                        out.backgrounds.extend(nested.backgrounds);
                    }
                }
            }
            Child::Element(br) if br.uri == TT && br.local == "br" => out.text.push('\n'),
            _ => {}
        }
    }
    Ok(out)
}

pub(super) fn parse_ttml_candidate(
    input: &str,
    path: &Path,
    match_score: u16,
) -> Result<LyricsCandidate, String> {
    let root = parse_xml(input).map_err(|e| format!("TTML '{}': {e}", path.display()))?;
    if root.uri != TT || root.local != "tt" {
        return Err(format!(
            "TTML '{}' has no TTML namespace <tt> root",
            path.display()
        ));
    }
    if root.attr(TTP, "timeBase").is_some_and(|v| v != "media") {
        return Err("TTML timeBase other than media is not supported".into());
    }
    for key in [
        "frameRate",
        "frameRateMultiplier",
        "subFrameRate",
        "tickRate",
        "dropMode",
        "markerMode",
    ] {
        if root.attr(TTP, key).is_some() {
            return Err(format!("TTML {key} timing parameter is not supported"));
        }
    }
    let mut bodies = Vec::new();
    root.descendants(TT, "body", &mut bodies);
    if bodies.len() != 1 {
        return Err("TTML requires exactly one TTML body".into());
    }
    let mut spans = Vec::new();
    bodies[0].descendants(TT, "span", &mut spans);
    if spans.iter().any(|span| span.attr(TTS, "ruby").is_some()) {
        return Err("TTML ruby annotation is not supported".into());
    }
    let mut p_nodes = Vec::new();
    bodies[0].descendants(TT, "p", &mut p_nodes);
    if p_nodes.is_empty() {
        return Err("TTML contains no timed lyric paragraphs".into());
    }
    let mut amll_nodes = Vec::new();
    root.descendants(AMLL, "meta", &mut amll_nodes);
    let mut itunes_nodes = Vec::new();
    root.descendants(ITUNES, "iTunesMetadata", &mut itunes_nodes);
    let absolute = root.attr(ITUNES, "timing").is_some()
        || root.attr(AMLL, "timing").is_some()
        || p_nodes.iter().any(|p| p.attr(ITUNES, "key").is_some())
        || !amll_nodes.is_empty()
        || !itunes_nodes.is_empty();
    let mut sidecar = HashMap::<String, (Vec<String>, Vec<String>)>::new();
    let mut texts = Vec::new();
    root.descendants(ITUNES, "text", &mut texts);
    for text in texts {
        let Some(key) = text.attr("", "for") else {
            continue;
        };
        let mut ancestors = Vec::new();
        find_ancestors(&root, text as *const Node, &mut ancestors);
        let entry = sidecar.entry(key.to_string()).or_default();
        if ancestors
            .iter()
            .any(|n| n.uri == ITUNES && n.local == "translation")
        {
            entry.0.push(text.all_text().trim().into());
        }
        if ancestors
            .iter()
            .any(|n| n.uri == ITUNES && n.local == "transliteration")
        {
            entry.1.push(text.all_text().trim().into());
        }
    }
    let primary_agent = p_nodes
        .iter()
        .filter_map(|p| p.attr(TTM, "agent"))
        .next()
        .map(str::to_string);
    let mut lines = Vec::new();
    for p in p_nodes {
        // W3C offset times are relative to each time container. Apple/AMLL lyric
        // documents mark their profile and use absolute media times in p/span.
        let mut ancestors = Vec::new();
        find_ancestors(&root, p as *const Node, &mut ancestors);
        let mut parent = (0.0, None);
        for ancestor in ancestors {
            parent = timed(ancestor, parent.0, parent.1, absolute)?;
        }
        let (start, end) = timed(p, parent.0, parent.1, absolute)?;
        let agent = p.attr(TTM, "agent").map(str::to_string);
        let preserve = ancestors_space(&root, p as *const Node);
        let mut value = inline(p, start, end, absolute, preserve, &agent)?;
        if let Some(last_word) = value.words.last_mut() {
            last_word.text = last_word.text.trim_end().to_string();
        }
        let text = value.text.trim().to_string();
        if !text.is_empty() {
            let inferred_end =
                end.or_else(|| value.words.iter().map(|w| w.end_time).reduce(f64::max));
            let mut line = LyricsLine {
                index: 0,
                text,
                start_time: Some(start),
                end_time: inferred_end,
                translated_lyric: value.translation.join("\n"),
                roman_lyric: value.roman.join("\n"),
                words: value.words,
                is_bg: false,
                is_duet: primary_agent
                    .as_ref()
                    .is_some_and(|primary| agent.as_ref().is_some_and(|id| id != primary)),
                agent: agent.clone(),
            };
            if let Some(key) = p.attr(ITUNES, "key") {
                if let Some((translation, roman)) = sidecar.get(key) {
                    for value in translation {
                        if !value.is_empty()
                            && !line
                                .translated_lyric
                                .lines()
                                .any(|existing| existing == value)
                        {
                            if !line.translated_lyric.is_empty() {
                                line.translated_lyric.push('\n');
                            }
                            line.translated_lyric.push_str(value);
                        }
                    }
                    for value in roman {
                        if !value.is_empty()
                            && !line.roman_lyric.lines().any(|existing| existing == value)
                        {
                            if !line.roman_lyric.is_empty() {
                                line.roman_lyric.push('\n');
                            }
                            line.roman_lyric.push_str(value);
                        }
                    }
                }
            }
            lines.push(line);
        }
        lines.extend(value.backgrounds);
    }
    if lines.is_empty() {
        return Err("TTML contains no displayable lyric paragraphs".into());
    }
    lines.sort_by(|a, b| {
        a.start_time
            .partial_cmp(&b.start_time)
            .unwrap_or(std::cmp::Ordering::Equal)
            .then_with(|| a.is_bg.cmp(&b.is_bg))
    });
    for (index, line) in lines.iter_mut().enumerate() {
        line.index = index;
        line.is_duet = primary_agent
            .as_ref()
            .is_some_and(|primary| line.agent.as_ref().is_some_and(|id| id != primary));
    }
    let mut metadata = Vec::new();
    root.descendants(TTM, "title", &mut metadata);
    let title = metadata
        .first()
        .map(|n| n.all_text().trim().to_string())
        .unwrap_or_default();
    let mut amll_meta = Vec::new();
    root.descendants(AMLL, "meta", &mut amll_meta);
    let meta = |key: &str| {
        amll_meta
            .iter()
            .find(|n| n.attr("", "key") == Some(key))
            .and_then(|n| n.attr("", "value"))
            .unwrap_or("")
            .to_string()
    };
    let display = lines
        .iter()
        .map(|l| l.text.clone())
        .collect::<Vec<_>>()
        .join("\n");
    Ok(LyricsCandidate {
        source: LyricsSourceKind::SidecarTtml,
        source_path: Some(path.to_string_lossy().into_owned()),
        kind: LyricsContentKind::Synced,
        text: display,
        lines,
        title: if title.is_empty() {
            meta("musicName")
        } else {
            title
        },
        artist: meta("artists"),
        album: meta("album"),
        by: String::new(),
        language: root.attr(XML, "lang").unwrap_or("").into(),
        offset_ms: 0,
        match_score,
    })
}

fn find_ancestors<'a>(root: &'a Node, target: *const Node, output: &mut Vec<&'a Node>) -> bool {
    for child in &root.children {
        if let Child::Element(node) = child {
            if std::ptr::eq(node, target) {
                output.push(root);
                return true;
            }
            if find_ancestors(node, target, output) {
                output.insert(0, root);
                return true;
            }
        }
    }
    false
}

fn ancestors_space(root: &Node, target: *const Node) -> bool {
    let mut ancestors = Vec::new();
    find_ancestors(root, target, &mut ancestors);
    let mut preserve = false;
    for node in ancestors {
        match node.attr(XML, "space") {
            Some("preserve") => preserve = true,
            Some("default") => preserve = false,
            _ => {}
        }
    }
    preserve
}

#[cfg(test)]
mod tests {
    use super::*;
    const NS: &str = "xmlns=\"http://www.w3.org/ns/ttml\" xmlns:ttm=\"http://www.w3.org/ns/ttml#metadata\" xmlns:itunes=\"http://music.apple.com/lyric-ttml-internal\"";
    fn parse(xml: &str) -> LyricsCandidate {
        parse_ttml_candidate(xml, Path::new("song.ttml"), 1000).unwrap()
    }

    #[test]
    fn apple_absolute_words_entities_spaces_and_sidecar_translation() {
        let xml = format!(
            r#"<tt {NS} itunes:timing="Word" xml:lang="en"><head><iTunesMetadata xmlns="http://music.apple.com/lyric-ttml-internal"><translations><translation><text for="L1">你好 &amp; 世界</text></translation></translations><transliterations><transliteration><text for="L1">ni hao</text></transliteration></transliterations></iTunesMetadata></head><body><div><p begin="10.000" end="12.000" itunes:key="L1"><span begin="10.000" end="10.500">Hello</span><span begin="10.500" end="11.000"> world</span> &amp; more</p></div></body></tt>"#
        );
        let lyric = parse(&xml);
        assert_eq!(lyric.lines[0].text, "Hello world & more");
        assert_eq!(lyric.lines[0].words.len(), 2);
        assert_eq!(lyric.lines[0].words[0].start_time, 10.0);
        assert_eq!(lyric.lines[0].words[1].text, " world");
        assert_eq!(lyric.lines[0].translated_lyric, "你好 & 世界");
        assert_eq!(lyric.lines[0].roman_lyric, "ni hao");
        assert_eq!(lyric.language, "en");
    }

    #[test]
    fn inter_span_space_stays_in_timed_words_without_adding_cjk_space() {
        let xml = format!(
            r#"<tt {NS} itunes:timing="Word"><body><div><p begin="1s" end="3s"><span begin="1s" end="1.5s">Hello</span> <span begin="1.5s" end="2s">world</span></p><p begin="3s" end="4s"><span begin="3s" end="3.5s">你</span><span begin="3.5s" end="4s">好</span></p></div></body></tt>"#
        );
        let lyric = parse(&xml);
        assert_eq!(lyric.lines[0].text, "Hello world");
        assert_eq!(
            lyric.lines[0]
                .words
                .iter()
                .map(|w| w.text.as_str())
                .collect::<String>(),
            "Hello world"
        );
        assert_eq!(lyric.lines[1].text, "你好");
        assert_eq!(
            lyric.lines[1]
                .words
                .iter()
                .map(|w| w.text.as_str())
                .collect::<String>(),
            "你好"
        );
    }

    #[test]
    fn standard_relative_time_and_dur_clipped_by_parent() {
        let xml = format!(
            r#"<tt {NS}><body><div begin="10s"><p begin="2s" dur="3s"><span begin="0.5s" dur="1s">甲</span><span begin="2s" end="4s">乙</span></p></div></body></tt>"#
        );
        let lyric = parse(&xml);
        assert_eq!(lyric.lines[0].start_time, Some(12.0));
        assert_eq!(lyric.lines[0].end_time, Some(15.0));
        assert_eq!(lyric.lines[0].words[0].start_time, 12.5);
        assert_eq!(lyric.lines[0].words[0].end_time, 13.5);
        assert_eq!(lyric.lines[0].words[1].end_time, 15.0);
    }

    #[test]
    fn background_and_other_agent_remain_concurrent_and_distinct() {
        let xml = format!(
            r#"<tt {NS} itunes:timing="Word"><body><div><p begin="2s" end="4s" ttm:agent="v1"><span begin="2s" end="3s">主</span><span ttm:role="x-bg" begin="2.4s" end="3.4s"><span begin="2.4s" end="3.4s">和</span><span ttm:role="x-translation">Harmony</span></span></p><p begin="2s" end="3s" ttm:agent="v2">副</p></div></body></tt>"#
        );
        let lyric = parse(&xml);
        assert_eq!(lyric.lines.len(), 3);
        assert_eq!(lyric.lines[0].text, "主");
        assert_eq!(lyric.lines[0].end_time, Some(4.0));
        assert!(!lyric.lines[0].is_duet);
        assert_eq!(lyric.lines[1].agent.as_deref(), Some("v2"));
        assert!(lyric.lines[1].is_duet);
        assert!(lyric.lines[2].is_bg);
        assert_eq!(lyric.lines[2].translated_lyric, "Harmony");
        assert_eq!(lyric.lines[2].start_time, Some(2.4));
        assert_eq!(lyric.lines[2].end_time, Some(3.4));
    }

    #[test]
    fn namespace_prefixes_and_preserved_whitespace() {
        let xml = r#"<t:tt xmlns:t="http://www.w3.org/ns/ttml" xml:space="preserve"><t:body><t:div><t:p begin="1s" end="2s"><t:span begin="0s" end="1s">你 好</t:span></t:p></t:div></t:body></t:tt>"#;
        let lyric = parse(xml);
        assert_eq!(lyric.lines[0].text, "你 好");
        assert_eq!(lyric.lines[0].words[0].text, "你 好");
    }

    #[test]
    fn itunes_key_without_root_timing_uses_absolute_media_time() {
        let xml = format!(
            r#"<tt {NS}><body><div begin="10s" end="20s"><p begin="10s" end="12s" itunes:key="L1"><span begin="10s" end="11s">歌</span></p></div></body></tt>"#
        );
        let lyric = parse(&xml);
        assert_eq!(lyric.lines[0].start_time, Some(10.0));
        assert_eq!(lyric.lines[0].words[0].start_time, 10.0);
    }

    #[test]
    fn background_without_own_timing_uses_inner_words() {
        let xml = format!(
            r#"<tt {NS} itunes:timing="Word"><body><div><p begin="10s" end="15s"><span begin="10s" end="11s">主</span><span ttm:role="x-bg"><span begin="12s" end="13s">和</span></span></p></div></body></tt>"#
        );
        let lyric = parse(&xml);
        assert_eq!(lyric.lines[1].start_time, Some(12.0));
        assert_eq!(lyric.lines[1].end_time, Some(13.0));
    }

    #[test]
    fn legacy_itunes_namespace_is_recognized_by_uri() {
        let xml = r#"<tt xmlns="http://www.w3.org/ns/ttml" xmlns:i="http://itunes.apple.com/lyric-ttml-extensions" i:timing="Word"><body><div begin="3s"><p begin="3s" end="4s" i:key="L1"><span begin="3s" end="4s">Old</span></p></div></body></tt>"#;
        let lyric = parse(xml);
        assert_eq!(lyric.lines[0].words[0].start_time, 3.0);
    }

    #[test]
    fn rejects_unsupported_timing_dtd_and_bad_xml() {
        let frame = format!(
            r#"<tt {NS}><body><div><p begin="00:00:01:12" end="2s">bad</p></div></body></tt>"#
        );
        assert!(parse_ttml_candidate(&frame, Path::new("bad.ttml"), 1)
            .unwrap_err()
            .contains("Unsupported TTML time"));
        let dtd = format!(
            r#"<!DOCTYPE tt [<!ENTITY x "oops">]><tt {NS}><body><div><p begin="1s">&x;</p></div></body></tt>"#
        );
        assert!(parse_ttml_candidate(&dtd, Path::new("bad.ttml"), 1)
            .unwrap_err()
            .contains("DTD"));
        assert!(parse_ttml_candidate("<tt>", Path::new("bad.ttml"), 1).is_err());
        let ruby = format!(
            r#"<tt {NS} xmlns:tts="http://www.w3.org/ns/ttml#styling"><body><div><p begin="1s" end="2s"><span tts:ruby="container"><span tts:ruby="base">漢</span><span tts:ruby="text">かん</span></span></p></div></body></tt>"#
        );
        assert!(parse_ttml_candidate(&ruby, Path::new("bad.ttml"), 1)
            .unwrap_err()
            .contains("ruby"));
    }

    #[test]
    fn bounded_file_read_rejects_oversized_ttml() {
        let path =
            std::env::temp_dir().join(format!("ofplayer-ttml-limit-{}.ttml", std::process::id()));
        std::fs::write(&path, vec![b'x'; MAX_TTML_BYTES + 1]).unwrap();
        let error = read_ttml(&path).unwrap_err();
        let _ = std::fs::remove_file(&path);
        assert!(error.contains("2 MiB"));
    }
}
