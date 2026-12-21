use super::*;
use crate::{AlbumCandidate, AlbumQuery, ArtistCandidate, ArtistQuery, TrackCandidate, TrackQuery};

const ID: ProviderId = ProviderId::Deezer;
async fn search(http: &ScraperHttp, kind: &str, term: &str) -> Result<Value> {
    let response = get(
        http,
        ID,
        &format!("https://api.deezer.com/search/{kind}"),
        &[("q", term), ("limit", "8")],
    )
    .await?;
    if response["error"].is_object() {
        return Err(HttpError::invalid());
    }
    Ok(response)
}
pub(crate) async fn artist(http: &ScraperHttp, q: &ArtistQuery) -> Result<Vec<ArtistCandidate>> {
    let data = search(http, "artist", &q.name).await?;
    Ok(rows(&data["data"]).map(parse_artist).collect())
}
pub(crate) async fn album(http: &ScraperHttp, q: &AlbumQuery) -> Result<Vec<AlbumCandidate>> {
    let data = search(http, "album", &combined(&q.artist, &q.album)).await?;
    Ok(rows(&data["data"]).map(parse_album).collect())
}
pub(crate) async fn track(http: &ScraperHttp, q: &TrackQuery) -> Result<Vec<TrackCandidate>> {
    let data = search(http, "track", &combined(&q.artist, &q.title)).await?;
    Ok(rows(&data["data"]).map(parse_track).collect())
}
fn parse_artist(value: &Value) -> ArtistCandidate {
    ArtistCandidate {
        source: source(ID, &value["link"]),
        name: text(&value["name"]),
        avatar_url: https(&value["picture_xl"]),
        ..Default::default()
    }
}
fn parse_album(value: &Value) -> AlbumCandidate {
    AlbumCandidate {
        source: source(ID, &value["link"]),
        album: text(&value["title"]),
        artist: text(&value["artist"]["name"]),
        cover_url: https(&value["cover_xl"]),
        year: year(&value["release_date"]),
        ..Default::default()
    }
}
fn parse_track(value: &Value) -> TrackCandidate {
    TrackCandidate {
        source: source(ID, &value["link"]),
        title: text(&value["title"]),
        artist: text(&value["artist"]["name"]),
        album: text(&value["album"]["title"]),
        cover_url: https(&value["album"]["cover_xl"]),
        duration_ms: value["duration"].as_u64().and_then(|n| n.checked_mul(1000)),
        isrc: text(&value["isrc"]),
        ..Default::default()
    }
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn reads_xl_portrait_and_cover() {
        let value = serde_json::json!({"name":"Daft Punk","picture":"https://api.deezer.com/artist/27/image",
            "picture_xl":"https://cdn-images.dzcdn.net/images/artist/example/1000x1000.jpg"});
        assert!(parse_artist(&value).avatar_url.ends_with("1000x1000.jpg"));
        let track = serde_json::json!({"title":"One More Time","duration":320,"album":{"title":"Discovery",
            "cover_xl":"https://cdn-images.dzcdn.net/images/cover/example/1000x1000.jpg"}});
        assert_eq!(parse_track(&track).duration_ms, Some(320000));
        assert!(parse_track(&track).cover_url.ends_with("1000x1000.jpg"));
    }
}
