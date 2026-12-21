use super::*;
use crate::{AlbumCandidate, AlbumQuery, ArtistCandidate, ArtistQuery};

const ID: ProviderId = ProviderId::TheAudioDb;
const BASE: &str = "https://www.theaudiodb.com";

async fn search(
    http: &ScraperHttp,
    key: &str,
    path: &str,
    params: &[(&str, &str)],
) -> Result<Value> {
    let mut endpoint = url(&format!("{BASE}/api/v1/json/"), params);
    endpoint
        .path_segments_mut()
        .expect("TheAudioDB URL")
        .pop_if_empty()
        .extend([key, path]);
    http.json(ID, http.get(endpoint)).await
}

pub(crate) async fn artist(
    http: &ScraperHttp,
    key: &str,
    q: &ArtistQuery,
    locale: &str,
) -> Result<Vec<ArtistCandidate>> {
    let data = search(http, key, "search.php", &[("s", &q.name)]).await?;
    Ok(rows(&data["artists"])
        .take(8)
        .map(|item| parse_artist(item, locale))
        .collect())
}
pub(crate) async fn album(
    http: &ScraperHttp,
    key: &str,
    q: &AlbumQuery,
    locale: &str,
) -> Result<Vec<AlbumCandidate>> {
    let data = search(
        http,
        key,
        "searchalbum.php",
        &[("s", &q.artist), ("a", &q.album)],
    )
    .await?;
    Ok(rows(&data["album"])
        .take(8)
        .map(|item| parse_album(item, locale))
        .collect())
}

fn translated(value: &Value, prefix: &str, locale: &str) -> String {
    let suffix = match language(locale) {
        "zh" => "CN",
        "ja" => "JA",
        "fr" => "FR",
        "de" => "DE",
        _ => "EN",
    };
    let localized = plain(&value[format!("{prefix}{suffix}")]);
    if localized.is_empty() {
        plain(&value[format!("{prefix}EN")])
    } else {
        localized
    }
}
fn origin(value: &Value, id: &str, path: &str) -> CandidateSource {
    let id = text(&value[id]);
    let source_url = if id.bytes().all(|byte| byte.is_ascii_digit()) {
        format!("{BASE}/{path}/{id}")
    } else {
        String::new()
    };
    CandidateSource {
        provider: ID,
        source_url,
        ..Default::default()
    }
}
fn first_image(value: &Value, keys: &[&str]) -> String {
    keys.iter()
        .map(|key| https(&value[*key]))
        .find(|image| !image.is_empty())
        .unwrap_or_default()
}
fn genre(value: &Value) -> Vec<String> {
    Some(text(&value["strGenre"]))
        .filter(|s| !s.is_empty())
        .into_iter()
        .collect()
}
fn parse_artist(value: &Value, locale: &str) -> ArtistCandidate {
    ArtistCandidate {
        source: origin(value, "idArtist", "artist"),
        name: text(&value["strArtist"]),
        avatar_url: https(&value["strArtistThumb"]),
        banner_url: first_image(value, &["strArtistBanner", "strArtistFanart"]),
        bio: translated(value, "strBiography", locale),
        genres: genre(value),
        country: text(&value["strCountry"]),
        mbid: text(&value["strMusicBrainzID"]),
        ..Default::default()
    }
}
fn parse_album(value: &Value, locale: &str) -> AlbumCandidate {
    AlbumCandidate {
        source: origin(value, "idAlbum", "album"),
        album: text(&value["strAlbum"]),
        artist: text(&value["strArtist"]),
        cover_url: first_image(value, &["strAlbumThumbHQ", "strAlbumThumb"]),
        description: translated(value, "strDescription", locale),
        year: number(&value["intYearReleased"]),
        genres: genre(value),
        label: text(&value["strLabel"]),
        release_group_mbid: text(&value["strMusicBrainzID"]),
        ..Default::default()
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn selects_localized_bio_with_english_fallback() {
        let item = serde_json::json!({"idArtist":"112233","strArtist":"Fixture","strBiographyCN":"音乐家",
            "strBiographyJA":"音楽家","strBiographyEN":"Musician","strArtistFanart":"https://www.theaudiodb.com/images/fanart.jpg"});
        assert_eq!(parse_artist(&item, "zh-CN").bio, "音乐家");
        assert_eq!(parse_artist(&item, "ja").bio, "音楽家");
        assert_eq!(parse_artist(&item, "de").bio, "Musician");
        assert!(parse_artist(&item, "en").banner_url.ends_with("fanart.jpg"));
        let album = serde_json::json!({"strAlbum":"Fixture","intYearReleased":"2001","strDescriptionFR":"Description de test"});
        assert_eq!(parse_album(&album, "fr").year, Some(2001));
        assert_eq!(parse_album(&album, "fr").description, "Description de test");
    }
}
