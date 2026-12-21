pub(crate) mod cover_art;
pub(crate) mod deezer;
pub(crate) mod discogs;
pub(crate) mod fanart;
pub(crate) mod itunes;
pub(crate) mod lastfm;
pub(crate) mod lrclib;
pub(crate) mod musicbrainz;
pub(crate) mod spotify;
pub(crate) mod theaudiodb;
pub(crate) mod wikimedia;

use crate::{http::HttpError, CandidateSource, ProviderId, ScraperHttp};
use serde_json::Value;
use url::Url;

pub(crate) type Result<T> = std::result::Result<T, HttpError>;

fn url(endpoint: &str, params: &[(&str, &str)]) -> Url {
    let mut url = Url::parse(endpoint).expect("official provider endpoint");
    if !params.is_empty() {
        url.query_pairs_mut().extend_pairs(params.iter().copied());
    }
    url
}

async fn get(
    http: &ScraperHttp,
    provider: ProviderId,
    endpoint: &str,
    params: &[(&str, &str)],
) -> Result<Value> {
    http.json(provider, http.get(url(endpoint, params))).await
}

fn text(value: &Value) -> String {
    value.as_str().unwrap_or_default().trim().to_owned()
}
fn rows(value: &Value) -> impl Iterator<Item = &Value> {
    value.as_array().into_iter().flatten()
}
fn strings(value: &Value) -> Vec<String> {
    rows(value)
        .map(text)
        .filter(|value| !value.is_empty())
        .collect()
}
fn number(value: &Value) -> Option<u32> {
    value
        .as_u64()
        .and_then(|n| u32::try_from(n).ok())
        .or_else(|| value.as_str()?.parse().ok())
}
fn year(value: &Value) -> Option<u32> {
    value.as_str()?.get(..4)?.parse().ok()
}

fn source(provider: ProviderId, link: &Value) -> CandidateSource {
    let source_url = https(link);
    CandidateSource {
        provider,
        source_url,
        ..CandidateSource::default()
    }
}

fn https(value: &Value) -> String {
    let raw = text(value);
    let Ok(mut url) = Url::parse(&raw) else {
        return String::new();
    };
    if !matches!(url.scheme(), "http" | "https")
        || url.host_str().is_none()
        || url.port().is_some()
        || !url.username().is_empty()
        || url.password().is_some()
    {
        return String::new();
    }
    let _ = url.set_scheme("https");
    url.set_fragment(None);
    url.to_string()
}

fn language(value: &str) -> &str {
    match value.split(['-', '_']).next().unwrap_or_default() {
        "zh" => "zh",
        "ja" => "ja",
        "fr" => "fr",
        "de" => "de",
        _ => "en",
    }
}

fn plain(value: &Value) -> String {
    let input = value.as_str().unwrap_or_default();
    let mut output = String::new();
    let mut rest = input;
    while let Some((before, after)) = rest.split_once('<') {
        output.push_str(before);
        let Some((tag, next)) = after.split_once('>') else {
            rest = after;
            break;
        };
        if tag.starts_with("a ")
            && tag.contains("last.fm")
            && next.trim_start().starts_with("Read more")
        {
            rest = "";
            break;
        }
        if matches!(tag, "br" | "br/" | "br /" | "/p") {
            output.push('\n');
        }
        rest = next;
    }
    output.push_str(rest);
    output
        .replace("&lt;", "<")
        .replace("&gt;", ">")
        .replace("&quot;", "\"")
        .replace("&#39;", "'")
        .replace("&apos;", "'")
        .replace("&nbsp;", " ")
        .replace("&amp;", "&")
        .trim()
        .into()
}

pub(crate) fn mbid(value: &str) -> Option<&str> {
    (value.len() == 36
        && value.bytes().enumerate().all(|(index, ch)| {
            if matches!(index, 8 | 13 | 18 | 23) {
                ch == b'-'
            } else {
                ch.is_ascii_hexdigit()
            }
        }))
    .then_some(value)
}

fn combined(primary: &str, secondary: &str) -> String {
    format!("{primary} {secondary}").trim().to_owned()
}
