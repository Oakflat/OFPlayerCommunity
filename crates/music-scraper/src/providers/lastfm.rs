use super::*;
use crate::{AlbumCandidate, AlbumQuery, ArtistCandidate, ArtistQuery, TrackCandidate, TrackQuery};
const ID: ProviderId = ProviderId::LastFm;
async fn info(
    http: &ScraperHttp,
    key: &str,
    method: &str,
    mut params: Vec<(&str, &str)>,
) -> Result<Value> {
    params.extend([
        ("api_key", key),
        ("method", method),
        ("format", "json"),
        ("autocorrect", "0"),
    ]);
    let result = get(http, ID, "https://ws.audioscrobbler.com/2.0/", &params).await?;
    if result["error"] == 6 {
        return Ok(Value::Null);
    }
    if result["error"].is_number() {
        return Err(HttpError::invalid());
    }
    Ok(result)
}
pub(crate) async fn artist(
    http: &ScraperHttp,
    key: &str,
    q: &ArtistQuery,
    locale: &str,
) -> Result<Vec<ArtistCandidate>> {
    let lang = language(locale);
    let data = info(
        http,
        key,
        "artist.getInfo",
        vec![("artist", &q.name), ("lang", lang)],
    )
    .await?;
    if !data["artist"].is_object() {
        return Ok(Vec::new());
    }
    let mut item = parse_artist(&data["artist"]);
    if item.bio.is_empty() && lang != "en" {
        if let Ok(english) = info(
            http,
            key,
            "artist.getInfo",
            vec![("artist", &q.name), ("lang", "en")],
        )
        .await
        {
            item.bio = parse_artist(&english["artist"]).bio;
        }
    }
    Ok(vec![item])
}
pub(crate) async fn album(
    http: &ScraperHttp,
    key: &str,
    q: &AlbumQuery,
    locale: &str,
) -> Result<Vec<AlbumCandidate>> {
    let data = info(
        http,
        key,
        "album.getInfo",
        vec![
            ("artist", &q.artist),
            ("album", &q.album),
            ("lang", language(locale)),
        ],
    )
    .await?;
    Ok(data["album"]
        .is_object()
        .then(|| parse_album(&data["album"]))
        .into_iter()
        .collect())
}
pub(crate) async fn track(
    http: &ScraperHttp,
    key: &str,
    q: &TrackQuery,
) -> Result<Vec<TrackCandidate>> {
    let data = info(
        http,
        key,
        "track.getInfo",
        vec![("artist", &q.artist), ("track", &q.title)],
    )
    .await?;
    Ok(data["track"]
        .is_object()
        .then(|| parse_track(&data["track"]))
        .into_iter()
        .collect())
}
fn tags(value: &Value) -> Vec<String> {
    let tags = if value["tags"]["tag"].is_array() {
        &value["tags"]["tag"]
    } else {
        &value["toptags"]["tag"]
    };
    rows(tags)
        .map(|tag| text(&tag["name"]))
        .filter(|name| !name.is_empty())
        .collect()
}
fn image(value: &Value) -> String {
    rows(&value["image"])
        .filter_map(|item| {
            let image = https(&item["#text"]);
            let size = match item["size"].as_str() {
                Some("mega") => 4,
                Some("extralarge") => 3,
                Some("large") => 2,
                _ => 1,
            };
            (!image.is_empty()).then_some((size, image))
        })
        .max_by_key(|(size, _)| *size)
        .map(|(_, image)| image)
        .unwrap_or_default()
}
fn parse_artist(value: &Value) -> ArtistCandidate {
    ArtistCandidate {
        source: source(ID, &value["url"]),
        name: text(&value["name"]),
        mbid: text(&value["mbid"]),
        bio: plain(
            value["bio"]
                .get("summary")
                .unwrap_or(&value["bio"]["content"]),
        ),
        genres: tags(value),
        ..Default::default()
    }
}
fn parse_album(value: &Value) -> AlbumCandidate {
    AlbumCandidate {
        source: source(ID, &value["url"]),
        album: text(&value["name"]),
        artist: text(&value["artist"]),
        cover_url: image(value),
        description: plain(&value["wiki"]["summary"]),
        genres: tags(value),
        ..Default::default()
    }
}
fn parse_track(value: &Value) -> TrackCandidate {
    TrackCandidate {
        source: source(ID, &value["url"]),
        title: text(&value["name"]),
        artist: text(&value["artist"]["name"]),
        album: text(&value["album"]["title"]),
        cover_url: image(&value["album"]),
        mbid: text(&value["mbid"]),
        duration_ms: number(&value["duration"]).filter(|n| *n > 0).map(u64::from),
        genres: tags(value),
        ..Default::default()
    }
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn strips_html_bio_and_retains_tags() {
        let item = serde_json::json!({"name":"Björk","url":"https://www.last.fm/music/Bj%C3%B6rk","tags":{"tag":[{"name":"art pop"}]},
            "bio":{"summary":"<b>Icelandic</b> &amp; independent. <a href=\"https://www.last.fm/music/Bjork\">Read more on Last.fm</a>"}});
        let item = parse_artist(&item);
        assert_eq!(item.bio, "Icelandic & independent.");
        assert_eq!(item.genres, ["art pop"]);
        let track = serde_json::json!({"name":"Jóga","duration":"305000","artist":{"name":"Björk"},"album":{"title":"Homogenic"}});
        assert_eq!(parse_track(&track).duration_ms, Some(305000));
    }
}
