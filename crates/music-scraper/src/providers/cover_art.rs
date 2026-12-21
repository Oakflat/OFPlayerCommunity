use super::*;
use crate::AlbumCandidate;

const ID: ProviderId = ProviderId::CoverArtArchive;

pub(crate) async fn album(
    http: &ScraperHttp,
    reference: &AlbumCandidate,
) -> Result<Vec<AlbumCandidate>> {
    for (kind, id) in [
        ("release", &reference.mbid),
        ("release-group", &reference.release_group_mbid),
    ] {
        let Some(id) = mbid(id) else { continue };
        let endpoint = format!("https://coverartarchive.org/{kind}/{id}");
        let response = match get(http, ID, &endpoint, &[]).await {
            Ok(response) => response,
            Err(error) if error.not_found() => continue,
            Err(error) => return Err(error),
        };
        if let Some(cover) = parse(&response, reference, &endpoint) {
            return Ok(vec![cover]);
        }
    }
    Ok(Vec::new())
}

fn parse(value: &Value, reference: &AlbumCandidate, endpoint: &str) -> Option<AlbumCandidate> {
    let image = rows(&value["images"])
        .find(|image| image["front"] == true && image["approved"] != false)?;
    let cover_url = [
        &image["thumbnails"]["1200"],
        &image["image"],
        &image["thumbnails"]["large"],
    ]
    .into_iter()
    .map(https)
    .find(|url| !url.is_empty())?;
    Some(AlbumCandidate {
        source: CandidateSource {
            provider: ID,
            source_url: endpoint.into(),
            ..Default::default()
        },
        album: reference.album.clone(),
        artist: reference.artist.clone(),
        cover_url,
        mbid: reference.mbid.clone(),
        release_group_mbid: reference.release_group_mbid.clone(),
        ..Default::default()
    })
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn picks_approved_front_art_and_upgrades_transport() {
        let value = serde_json::json!({"images":[{"front":false,"image":"https://archive.org/back.jpg"},
            {"front":true,"approved":true,"image":"http://archive.org/front.jpg",
            "thumbnails":{"1200":"http://archive.org/front-1200.jpg"}}]});
        let cover = parse(
            &value,
            &AlbumCandidate::default(),
            "https://coverartarchive.org/release/id",
        )
        .unwrap();
        assert_eq!(cover.cover_url, "https://archive.org/front-1200.jpg");
    }
}
