use super::*;
use crate::{AlbumCandidate, ArtistCandidate};
const ID: ProviderId = ProviderId::FanartTv;

async fn lookup(http: &ScraperHttp, key: &str, path: &str) -> Result<Option<Value>> {
    let endpoint = url(
        &format!("https://webservice.fanart.tv/v3/music/{path}"),
        &[("api_key", key)],
    );
    match http.json(ID, http.get(endpoint)).await {
        Ok(data) => Ok(Some(data)),
        Err(error) if error.not_found() => Ok(None),
        Err(error) => Err(error),
    }
}
pub(crate) async fn artist(
    http: &ScraperHttp,
    key: &str,
    reference: &ArtistCandidate,
) -> Result<Vec<ArtistCandidate>> {
    let Some(id) = mbid(&reference.mbid) else {
        return Ok(Vec::new());
    };
    let Some(data) = lookup(http, key, id).await? else {
        return Ok(Vec::new());
    };
    Ok(parse_artist(&data, reference).into_iter().collect())
}
pub(crate) async fn album(
    http: &ScraperHttp,
    key: &str,
    reference: &AlbumCandidate,
) -> Result<Vec<AlbumCandidate>> {
    let Some(id) = mbid(&reference.release_group_mbid) else {
        return Ok(Vec::new());
    };
    let Some(data) = lookup(http, key, &format!("albums/{id}")).await? else {
        return Ok(Vec::new());
    };
    Ok(parse_album(&data, reference).into_iter().collect())
}
fn best(value: &Value) -> String {
    rows(value)
        .filter_map(|item| {
            let image = https(&item["url"]);
            (!image.is_empty()).then(|| (number(&item["likes"]).unwrap_or(0), image))
        })
        .max_by_key(|(likes, _)| *likes)
        .map(|(_, image)| image)
        .unwrap_or_default()
}
fn parse_artist(value: &Value, reference: &ArtistCandidate) -> Option<ArtistCandidate> {
    let avatar_url = best(&value["artistthumb"]);
    let banner_url = ["musicbanner", "artistbackground"]
        .into_iter()
        .map(|key| best(&value[key]))
        .find(|image| !image.is_empty())
        .unwrap_or_default();
    if avatar_url.is_empty() && banner_url.is_empty() {
        return None;
    }
    Some(ArtistCandidate {
        source: CandidateSource {
            provider: ID,
            source_url: format!("https://fanart.tv/artist/{}/", reference.mbid),
            ..Default::default()
        },
        name: reference.name.clone(),
        mbid: reference.mbid.clone(),
        avatar_url,
        banner_url,
        ..Default::default()
    })
}
fn parse_album(value: &Value, reference: &AlbumCandidate) -> Option<AlbumCandidate> {
    let group = &reference.release_group_mbid;
    let nested = &value["albums"][group]["albumcover"];
    let cover_url = best(if nested.is_array() {
        nested
    } else {
        &value["albumcover"]
    });
    if cover_url.is_empty() {
        return None;
    }
    Some(AlbumCandidate {
        source: CandidateSource {
            provider: ID,
            source_url: "https://fanart.tv/".into(),
            ..Default::default()
        },
        album: reference.album.clone(),
        artist: reference.artist.clone(),
        release_group_mbid: group.clone(),
        cover_url,
        ..Default::default()
    })
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn selects_mbid_images_and_prefers_votes() {
        let artist = serde_json::json!({"artistthumb":[{"likes":"1","url":"https://assets.fanart.tv/one.jpg"},
            {"likes":"5","url":"https://assets.fanart.tv/two.jpg"}],
            "artistbackground":[{"likes":"4","url":"https://assets.fanart.tv/background.jpg"}]});
        let parsed = parse_artist(
            &artist,
            &ArtistCandidate {
                mbid: "artist".into(),
                ..Default::default()
            },
        )
        .unwrap();
        assert!(parsed.avatar_url.ends_with("two.jpg"));
        assert!(parsed.banner_url.ends_with("background.jpg"));
        let album = serde_json::json!({"albums":{"group":{"albumcover":[{"likes":"3","url":"https://assets.fanart.tv/art.jpg"}]}}});
        let parsed = parse_album(
            &album,
            &AlbumCandidate {
                release_group_mbid: "group".into(),
                ..Default::default()
            },
        )
        .unwrap();
        assert!(parsed.cover_url.ends_with("art.jpg"));
    }
}
