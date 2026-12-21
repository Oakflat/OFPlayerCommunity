use super::*;
use crate::{
    scoring::similarity, AlbumCandidate, AlbumQuery, ArtistCandidate, ArtistQuery, TrackCandidate,
    TrackQuery,
};

const BASE: &str = "https://musicbrainz.org";
const ID: ProviderId = ProviderId::MusicBrainz;

async fn search(http: &ScraperHttp, kind: &str, query: &str) -> Result<Value> {
    get(
        http,
        ID,
        &format!("{BASE}/ws/2/{kind}"),
        &[("query", query), ("fmt", "json"), ("limit", "8")],
    )
    .await
}

async fn lookup(http: &ScraperHttp, kind: &str, id: &str, inc: &str) -> Result<Value> {
    get(
        http,
        ID,
        &format!("{BASE}/ws/2/{kind}/{id}"),
        &[("inc", inc), ("fmt", "json")],
    )
    .await
}

fn term(field: &str, raw: &str) -> String {
    let mut value = String::new();
    for ch in raw.chars() {
        if matches!(ch, '\\' | '"') {
            value.push('\\');
        }
        value.push(ch);
    }
    format!("{field}:\"{value}\"")
}

pub(crate) async fn artist(
    http: &ScraperHttp,
    query: &ArtistQuery,
) -> Result<Vec<ArtistCandidate>> {
    if let Some(id) = query.mbid_hint.as_deref().and_then(mbid) {
        match lookup(http, "artist", id, "url-rels+genres").await {
            Ok(value) => return Ok(vec![parse_artist(&value)]),
            Err(error) if error.not_found() => {}
            Err(error) => return Err(error),
        }
    }
    let response = search(http, "artist", &term("artist", &query.name)).await?;
    let mut items: Vec<_> = rows(&response["artists"]).map(parse_artist).collect();
    let mut exact: Vec<_> = items
        .iter()
        .enumerate()
        .filter(|(_, item)| similarity(&item.name, &query.name) == 100)
        .map(|(index, _)| index)
        .collect();
    if exact.len() > 1 {
        let hints = [
            query
                .track_hint
                .as_deref()
                .filter(|s| !s.is_empty())
                .map(|s| term("recording", s)),
            query
                .album_hint
                .as_deref()
                .filter(|s| !s.is_empty())
                .map(|s| term("release", s)),
        ];
        if hints.iter().any(Option::is_some) {
            let mut terms = vec![term("artist", &query.name)];
            terms.extend(hints.into_iter().flatten());
            if let Ok(recordings) = search(http, "recording", &terms.join(" AND ")).await {
                exact.retain(|&index| {
                    rows(&recordings["recordings"]).any(|recording| {
                        rows(&recording["artist-credit"]).any(|credit| {
                            credit["artist"]["id"].as_str() == Some(&items[index].mbid)
                        })
                    })
                });
            }
        }
    }
    if let [index] = exact.as_slice() {
        if let Some(id) = mbid(&items[*index].mbid) {
            if let Ok(value) = lookup(http, "artist", id, "url-rels+genres").await {
                let mut detailed = parse_artist(&value);
                detailed.source.confidence = 110;
                items[*index] = detailed;
            }
        }
    }
    Ok(items)
}

pub(crate) async fn album(http: &ScraperHttp, query: &AlbumQuery) -> Result<Vec<AlbumCandidate>> {
    if let Some(id) = query.mbid_hint.as_deref().and_then(mbid) {
        match lookup(
            http,
            "release",
            id,
            "artist-credits+release-groups+labels+genres",
        )
        .await
        {
            Ok(value) => return Ok(vec![parse_album(&value)]),
            Err(error) if error.not_found() => {
                match lookup(http, "release-group", id, "artist-credits+genres").await {
                    Ok(value) => {
                        let mut candidate = parse_album(&value);
                        candidate.source.source_url = format!("{BASE}/release-group/{id}");
                        candidate.release_group_mbid = std::mem::take(&mut candidate.mbid);
                        return Ok(vec![candidate]);
                    }
                    Err(error) if error.not_found() => {}
                    Err(error) => return Err(error),
                }
            }
            Err(error) => return Err(error),
        }
    }
    let query_text = format!(
        "{} AND {}",
        term("release", &query.album),
        term("artist", &query.artist)
    );
    let response = search(http, "release", &query_text).await?;
    Ok(rows(&response["releases"]).map(parse_album).collect())
}

pub(crate) async fn track(http: &ScraperHttp, query: &TrackQuery) -> Result<Vec<TrackCandidate>> {
    let mut response = Value::Null;
    if let Some(isrc) = query
        .isrc
        .as_deref()
        .map(str::trim)
        .filter(|id| !id.is_empty())
    {
        response = search(http, "recording", &term("isrc", isrc)).await?;
    }
    if rows(&response["recordings"]).next().is_none() {
        let terms = format!(
            "{} AND {}",
            term("recording", &query.title),
            term("artist", &query.artist)
        );
        response = search(http, "recording", &terms).await?;
    }
    let recordings = rows(&response["recordings"])
        .map(|value| parse_track(value, query.album.as_deref()))
        .collect();
    Ok(recordings)
}

fn origin(value: &Value, kind: &str) -> CandidateSource {
    CandidateSource {
        provider: ID,
        source_url: format!("{BASE}/{kind}/{}", text(&value["id"])),
        ..Default::default()
    }
}

fn parse_artist(value: &Value) -> ArtistCandidate {
    let mut candidate = ArtistCandidate {
        source: origin(value, "artist"),
        name: text(&value["name"]),
        mbid: text(&value["id"]),
        country: text(&value["country"]),
        genres: genres(value),
        ..Default::default()
    };
    for relation in rows(&value["relations"]) {
        let link = https(&relation["url"]["resource"]);
        if let Ok(url) = Url::parse(&link) {
            if relation["type"] == "wikidata"
                && matches!(url.host_str(), Some("www.wikidata.org" | "wikidata.org"))
            {
                if let Some(id) = url
                    .path_segments()
                    .and_then(|mut parts| parts.next_back())
                    .filter(|id| super::wikimedia::is_qid(id))
                {
                    candidate.wikidata_id = id.into();
                }
            }
            candidate.url_relations.push(link);
        }
    }
    candidate
}

fn credit(value: &Value) -> String {
    rows(&value["artist-credit"])
        .map(|item| {
            format!(
                "{}{}",
                text(&item["name"]),
                item["joinphrase"].as_str().unwrap_or_default()
            )
        })
        .collect()
}

fn genres(value: &Value) -> Vec<String> {
    let entries = value.get("genres").unwrap_or(&value["tags"]);
    rows(entries)
        .map(|entry| text(&entry["name"]))
        .filter(|s| !s.is_empty())
        .collect()
}

fn parse_album(value: &Value) -> AlbumCandidate {
    AlbumCandidate {
        source: origin(value, "release"),
        album: text(&value["title"]),
        artist: credit(value),
        mbid: text(&value["id"]),
        release_group_mbid: text(&value["release-group"]["id"]),
        year: year(&value["date"]).or_else(|| year(&value["first-release-date"])),
        label: text(&value["label-info"][0]["label"]["name"]),
        genres: genres(value),
        ..Default::default()
    }
}

fn parse_track(value: &Value, album: Option<&str>) -> TrackCandidate {
    let release = rows(&value["releases"]).max_by_key(|release| {
        album
            .map(|album| similarity(release["title"].as_str().unwrap_or_default(), album))
            .unwrap_or(0)
    });
    let release = release.unwrap_or(&Value::Null);
    TrackCandidate {
        source: origin(value, "recording"),
        title: text(&value["title"]),
        artist: credit(value),
        album: text(&release["title"]),
        album_artist: credit(release),
        release_mbid: text(&release["id"]),
        release_group_mbid: text(&release["release-group"]["id"]),
        duration_ms: value["length"].as_u64(),
        track_number: number(&release["media"][0]["track"][0]["number"]),
        disc_number: number(&release["media"][0]["position"]),
        mbid: text(&value["id"]),
        year: year(&value["first-release-date"]),
        isrc: text(&value["isrcs"][0]),
        genres: genres(value),
        ..Default::default()
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use serde_json::json;

    #[test]
    fn extracts_wikidata_and_relations() {
        let data = json!({"name":"Björk","id":"artist-id","country":"IS","genres":[{"name":"art pop"}],
            "relations":[{"type":"wikidata","url":{"resource":"https://www.wikidata.org/wiki/Q42455"}},
                         {"type":"official homepage","url":{"resource":"https://bjork.com/"}}]});
        let artist = parse_artist(&data);
        assert_eq!(artist.wikidata_id, "Q42455");
        assert_eq!(artist.url_relations.len(), 2);
        assert_eq!(artist.genres, ["art pop"]);
    }

    #[test]
    fn parses_release_and_recording_metadata() {
        let release = json!({"title":"Debut","date":"1993-07-05","artist-credit":[{"name":"Björk"}],
            "release-group":{"id":"group"},"label-info":[{"label":{"name":"One Little Indian"}}]});
        let album = parse_album(&release);
        assert_eq!(
            (album.artist.as_str(), album.year, album.label.as_str()),
            ("Björk", Some(1993), "One Little Indian")
        );
        let track = parse_track(
            &json!({"title":"Human Behaviour","length":252000,
            "artist-credit":[{"name":"Björk"}],"releases":[release],"isrcs":["GBBTF9300001"]}),
            Some("Debut"),
        );
        assert_eq!(track.album, "Debut");
        assert_eq!(track.duration_ms, Some(252000));
    }
}
