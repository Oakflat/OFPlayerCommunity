use super::*;
use crate::{LyricsCandidate, LyricsQuery};
const ID: ProviderId = ProviderId::Lrclib;
const BASE: &str = "https://lrclib.net";

pub(crate) async fn lyrics(
    http: &ScraperHttp,
    query: &LyricsQuery,
) -> Result<Vec<LyricsCandidate>> {
    let mut params = vec![
        ("track_name", query.title.as_str()),
        ("artist_name", query.artist.as_str()),
    ];
    if let Some(album) = query.album.as_deref().filter(|s| !s.trim().is_empty()) {
        params.push(("album_name", album));
    }
    if let Some(ms) = query
        .duration_ms
        .filter(|ms| (1000..=3_600_000).contains(ms))
    {
        let duration = format!("{:.3}", ms as f64 / 1000.0);
        let mut exact = params.clone();
        exact.push(("duration", &duration));
        match get(http, ID, &format!("{BASE}/api/get"), &exact).await {
            Ok(data) => {
                if let Some(item) = parse(&data) {
                    return Ok(vec![item]);
                }
            }
            Err(error) if error.not_found() => {}
            Err(error) => return Err(error),
        }
    }
    let data = get(http, ID, &format!("{BASE}/api/search"), &params).await?;
    Ok(rows(&data).filter_map(parse).take(12).collect())
}

fn parse(value: &Value) -> Option<LyricsCandidate> {
    let id = value["id"].as_u64()?;
    let duration_ms = value["duration"]
        .as_f64()
        .filter(|n| n.is_finite() && *n >= 0.0)
        .map(|seconds| (seconds * 1000.0).round() as u64);
    let mut item = LyricsCandidate {
        source: CandidateSource {
            provider: ID,
            source_url: format!("{BASE}/api/get/{id}"),
            ..Default::default()
        },
        title: text(value.get("trackName").unwrap_or(&value["name"])),
        artist: text(&value["artistName"]),
        album: text(&value["albumName"]),
        duration_ms,
        instrumental: value["instrumental"] == true,
        ..Default::default()
    };
    if !item.instrumental {
        item.synced_lyrics = text(&value["syncedLyrics"]);
        item.plain_lyrics = text(&value["plainLyrics"]);
    }
    Some(item)
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn parses_synced_plain_and_instrumental() {
        let data = serde_json::json!({"id":123,"trackName":"Fixture","artistName":"Artist","duration":180.25,
            "syncedLyrics":"[00:08.00] Fixture line","plainLyrics":"Fixture line","instrumental":false});
        let item = parse(&data).unwrap();
        assert_eq!(item.duration_ms, Some(180250));
        assert_eq!(item.synced_lyrics, "[00:08.00] Fixture line");
        assert_eq!(item.plain_lyrics, "Fixture line");
        assert!(
            parse(&serde_json::json!({"id":124,"instrumental":true}))
                .unwrap()
                .instrumental
        );
    }
}
