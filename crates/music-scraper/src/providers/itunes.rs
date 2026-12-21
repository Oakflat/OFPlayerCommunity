use super::*;
use crate::{AlbumCandidate, AlbumQuery, ArtistCandidate, ArtistQuery, TrackCandidate, TrackQuery};

const ID: ProviderId = ProviderId::ITunes;

async fn search(http: &ScraperHttp, entity: &str, term: &str, locale: &str) -> Result<Value> {
    let country = locale
        .split(['-', '_'])
        .nth(1)
        .filter(|s| s.len() == 2 && s.bytes().all(|ch| ch.is_ascii_alphabetic()))
        .map(str::to_ascii_uppercase)
        .unwrap_or_else(|| {
            match language(locale) {
                "ja" => "JP",
                "zh" => "TW",
                "de" => "DE",
                "fr" => "FR",
                _ => "US",
            }
            .into()
        });
    get(
        http,
        ID,
        "https://itunes.apple.com/search",
        &[
            ("term", term),
            ("country", &country),
            ("media", "music"),
            ("entity", entity),
            ("limit", "8"),
        ],
    )
    .await
}

pub(crate) async fn artist(
    http: &ScraperHttp,
    q: &ArtistQuery,
    locale: &str,
) -> Result<Vec<ArtistCandidate>> {
    let data = search(http, "musicArtist", &q.name, locale).await?;
    Ok(rows(&data["results"]).map(parse_artist).collect())
}
pub(crate) async fn album(
    http: &ScraperHttp,
    q: &AlbumQuery,
    locale: &str,
) -> Result<Vec<AlbumCandidate>> {
    let data = search(http, "album", &combined(&q.artist, &q.album), locale).await?;
    Ok(rows(&data["results"]).map(parse_album).collect())
}
pub(crate) async fn track(
    http: &ScraperHttp,
    q: &TrackQuery,
    locale: &str,
) -> Result<Vec<TrackCandidate>> {
    let data = search(http, "song", &combined(&q.artist, &q.title), locale).await?;
    Ok(rows(&data["results"]).map(parse_track).collect())
}

fn art(value: &Value) -> String {
    https(value).replace("/100x100bb.", "/1200x1200bb.")
}
fn genre(value: &Value) -> Vec<String> {
    Some(text(&value["primaryGenreName"]))
        .filter(|s| !s.is_empty())
        .into_iter()
        .collect()
}
fn parse_artist(value: &Value) -> ArtistCandidate {
    ArtistCandidate {
        source: source(ID, &value["artistLinkUrl"]),
        name: text(&value["artistName"]),
        genres: genre(value),
        ..Default::default()
    }
}
fn parse_album(value: &Value) -> AlbumCandidate {
    AlbumCandidate {
        source: source(ID, &value["collectionViewUrl"]),
        album: text(&value["collectionName"]),
        artist: text(&value["artistName"]),
        cover_url: art(&value["artworkUrl100"]),
        year: year(&value["releaseDate"]),
        genres: genre(value),
        ..Default::default()
    }
}
fn parse_track(value: &Value) -> TrackCandidate {
    TrackCandidate {
        source: source(ID, &value["trackViewUrl"]),
        title: text(&value["trackName"]),
        artist: text(&value["artistName"]),
        album: text(&value["collectionName"]),
        cover_url: art(&value["artworkUrl100"]),
        duration_ms: value["trackTimeMillis"].as_u64(),
        track_number: number(&value["trackNumber"]),
        disc_number: number(&value["discNumber"]),
        year: year(&value["releaseDate"]),
        genres: genre(value),
        ..Default::default()
    }
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn upgrades_apple_artwork_and_keeps_store_link() {
        let item = serde_json::json!({"trackName":"First Love","collectionName":"First Love","artistName":"宇多田ヒカル",
            "trackViewUrl":"https://music.apple.com/jp/album/first-love/123?i=456","trackTimeMillis":257000,
            "artworkUrl100":"https://is1-ssl.mzstatic.com/image/thumb/Music1/v4/record/100x100bb.jpg"});
        let item = parse_track(&item);
        assert!(item.cover_url.ends_with("/1200x1200bb.jpg"));
        assert!(item.source.source_url.ends_with("123?i=456"));
        assert_eq!(item.duration_ms, Some(257000));
    }
}
