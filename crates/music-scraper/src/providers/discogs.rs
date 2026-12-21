use super::*;
use crate::{scoring::similarity, AlbumCandidate, AlbumQuery, ArtistCandidate, ArtistQuery};
use reqwest::header::{HeaderValue, AUTHORIZATION};

const ID: ProviderId = ProviderId::Discogs;
const API: &str = "https://api.discogs.com";
async fn request(
    http: &ScraperHttp,
    key: &str,
    path: &str,
    params: &[(&str, &str)],
) -> Result<Value> {
    let mut auth =
        HeaderValue::from_str(&format!("Discogs token={key}")).map_err(|_| HttpError::invalid())?;
    auth.set_sensitive(true);
    let req = http
        .get(url(&format!("{API}/{path}"), params))
        .header(AUTHORIZATION, auth);
    http.json(ID, req).await
}
pub(crate) async fn artist(
    http: &ScraperHttp,
    key: &str,
    q: &ArtistQuery,
) -> Result<Vec<ArtistCandidate>> {
    let value = request(
        http,
        key,
        "database/search",
        &[("type", "artist"), ("q", &q.name), ("per_page", "6")],
    )
    .await?;
    let mut results: Vec<_> = rows(&value["results"]).map(parse_artist).collect();
    let exact = results
        .iter()
        .enumerate()
        .filter(|(_, row)| similarity(&row.name, &q.name) == 100)
        .map(|(i, _)| i)
        .collect::<Vec<_>>();
    if let [index] = exact.as_slice() {
        if let Some(id) = value["results"][*index]["id"].as_u64() {
            if let Ok(details) = request(http, key, &format!("artists/{id}"), &[]).await {
                let mut item = parse_artist(&details);
                if item.avatar_url.is_empty() {
                    item.avatar_url = results[*index].avatar_url.clone();
                }
                if !item.name.is_empty() {
                    results[*index] = item;
                }
            }
        }
    }
    Ok(results)
}
pub(crate) async fn album(
    http: &ScraperHttp,
    key: &str,
    q: &AlbumQuery,
) -> Result<Vec<AlbumCandidate>> {
    let data = request(
        http,
        key,
        "database/search",
        &[
            ("type", "release"),
            ("release_title", &q.album),
            ("artist", &q.artist),
            ("per_page", "8"),
        ],
    )
    .await?;
    Ok(rows(&data["results"])
        .map(|item| parse_album(item, q))
        .collect())
}
fn link(value: &Value) -> Value {
    let uri = text(&value["uri"]);
    if uri.starts_with('/') && !uri.starts_with("//") {
        Value::String(format!("https://www.discogs.com{uri}"))
    } else {
        Value::String(uri)
    }
}
fn parse_artist(value: &Value) -> ArtistCandidate {
    let image = rows(&value["images"])
        .find(|image| image["type"] == "primary")
        .unwrap_or(&Value::Null);
    ArtistCandidate {
        source: source(ID, &link(value)),
        name: text(value.get("name").unwrap_or(&value["title"])),
        bio: plain(&value["profile"]),
        avatar_url: [&image["uri"], &value["cover_image"], &value["thumb"]]
            .into_iter()
            .map(https)
            .find(|value| !value.is_empty())
            .unwrap_or_default(),
        ..Default::default()
    }
}
fn parse_album(value: &Value, q: &AlbumQuery) -> AlbumCandidate {
    let title = text(&value["title"]);
    let (artist, album) = title
        .match_indices(" - ")
        .map(|(index, _)| (&title[..index], &title[index + 3..]))
        .max_by_key(|(artist, album)| (similarity(artist, &q.artist), similarity(album, &q.album)))
        .unwrap_or(("", &title));
    AlbumCandidate {
        source: source(ID, &link(value)),
        album: album.into(),
        artist: artist.into(),
        year: number(&value["year"]),
        label: text(&value["label"][0]),
        genres: strings(&value["genre"]),
        styles: strings(&value["style"]),
        cover_url: https(&value["cover_image"]),
        ..Default::default()
    }
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn parses_artist_profile_and_release_details() {
        let artist = serde_json::json!({"name":"Björk","uri":"https://www.discogs.com/artist/1373-Bj%C3%B6rk",
            "profile":"Icelandic musician.","images":[{"type":"primary","uri":"https://i.discogs.com/art.jpg"}]});
        assert_eq!(parse_artist(&artist).bio, "Icelandic musician.");
        let release = serde_json::json!({"title":"Björk - Debut","uri":"/release/123","year":"1993",
            "label":["One Little Indian"],"genre":["Electronic"],"style":["House"],"cover_image":"https://i.discogs.com/front.jpg"});
        let item = parse_album(
            &release,
            &AlbumQuery {
                artist: "Björk".into(),
                album: "Debut".into(),
                ..Default::default()
            },
        );
        assert_eq!(item.label, "One Little Indian");
        assert_eq!(item.year, Some(1993));
        assert_eq!(item.styles, ["House"]);
        assert_eq!(
            item.source.source_url,
            "https://www.discogs.com/release/123"
        );
    }
}
