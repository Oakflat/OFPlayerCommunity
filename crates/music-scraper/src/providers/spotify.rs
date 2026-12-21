use super::*;
use crate::{
    AlbumCandidate, AlbumQuery, ArtistCandidate, ArtistQuery, ProviderConfig, TrackCandidate,
    TrackQuery,
};
use std::time::{Duration, Instant};
use tokio::sync::Mutex;

const ID: ProviderId = ProviderId::Spotify;
#[derive(Default)]
pub(crate) struct Spotify {
    token: Mutex<Option<Token>>,
}
struct Token {
    bearer: String,
    expires: Instant,
}
impl Spotify {
    pub(crate) async fn clear(&self) {
        self.token.lock().await.take();
    }

    async fn bearer(&self, http: &ScraperHttp, config: &ProviderConfig) -> Result<String> {
        let mut cache = self.token.lock().await;
        if let Some(token) = cache
            .as_ref()
            .filter(|token| token.expires > Instant::now())
        {
            return Ok(token.bearer.clone());
        }
        let request = http
            .post("https://accounts.spotify.com/api/token")
            .basic_auth(
                config.client_id.as_deref().unwrap_or_default(),
                config.client_secret.as_deref(),
            )
            .header(
                reqwest::header::CONTENT_TYPE,
                "application/x-www-form-urlencoded",
            )
            .body("grant_type=client_credentials");
        let value = http.json(ID, request).await?;
        let token = parse_token(&value).ok_or_else(HttpError::invalid)?;
        let bearer = token.bearer.clone();
        *cache = Some(token);
        Ok(bearer)
    }

    async fn search(
        &self,
        http: &ScraperHttp,
        config: &ProviderConfig,
        kind: &str,
        term: &str,
    ) -> Result<Value> {
        let endpoint = url(
            "https://api.spotify.com/v1/search",
            &[("q", term), ("type", kind), ("limit", "8")],
        );
        let bearer = self.bearer(http, config).await?;
        let result = http.json(ID, http.get(endpoint).bearer_auth(&bearer)).await;
        if result.as_ref().err().is_some_and(HttpError::unauthorized) {
            self.clear().await;
        }
        result
    }

    pub(crate) async fn artist(
        &self,
        http: &ScraperHttp,
        config: &ProviderConfig,
        q: &ArtistQuery,
    ) -> Result<Vec<ArtistCandidate>> {
        let value = self.search(http, config, "artist", &q.name).await?;
        Ok(rows(&value["artists"]["items"]).map(parse_artist).collect())
    }
    pub(crate) async fn album(
        &self,
        http: &ScraperHttp,
        config: &ProviderConfig,
        q: &AlbumQuery,
    ) -> Result<Vec<AlbumCandidate>> {
        let value = self
            .search(http, config, "album", &combined(&q.artist, &q.album))
            .await?;
        Ok(rows(&value["albums"]["items"]).map(parse_album).collect())
    }
    pub(crate) async fn track(
        &self,
        http: &ScraperHttp,
        config: &ProviderConfig,
        q: &TrackQuery,
    ) -> Result<Vec<TrackCandidate>> {
        let term = q
            .isrc
            .as_deref()
            .filter(|code| code.len() == 12 && code.bytes().all(|c| c.is_ascii_alphanumeric()))
            .map(|code| format!("isrc:{code}"))
            .unwrap_or_else(|| combined(&q.artist, &q.title));
        let value = self.search(http, config, "track", &term).await?;
        Ok(rows(&value["tracks"]["items"]).map(parse_track).collect())
    }
}
fn parse_token(value: &Value) -> Option<Token> {
    let token_type = value["token_type"].as_str()?;
    let bearer = value["access_token"].as_str()?.to_owned();
    let seconds = value["expires_in"].as_u64()?.min(86_400);
    if !token_type.eq_ignore_ascii_case("bearer") || seconds == 0 || bearer.is_empty() {
        return None;
    }
    Some(Token {
        bearer,
        expires: Instant::now() + Duration::from_secs(seconds.saturating_sub(30)),
    })
}
fn origin(value: &Value) -> CandidateSource {
    source(ID, &value["external_urls"]["spotify"])
}
fn image(value: &Value) -> String {
    rows(&value["images"])
        .filter_map(|item| {
            let url = https(&item["url"]);
            (!url.is_empty()).then_some((number(&item["width"]).unwrap_or(0), url))
        })
        .max_by_key(|(width, _)| *width)
        .map(|(_, url)| url)
        .unwrap_or_default()
}
fn artists(value: &Value) -> String {
    rows(&value["artists"])
        .map(|item| text(&item["name"]))
        .filter(|name| !name.is_empty())
        .collect::<Vec<_>>()
        .join(", ")
}
fn parse_artist(value: &Value) -> ArtistCandidate {
    ArtistCandidate {
        source: origin(value),
        name: text(&value["name"]),
        avatar_url: image(value),
        genres: strings(&value["genres"]),
        ..Default::default()
    }
}
fn parse_album(value: &Value) -> AlbumCandidate {
    AlbumCandidate {
        source: origin(value),
        album: text(&value["name"]),
        artist: artists(value),
        year: year(&value["release_date"]),
        cover_url: image(value),
        ..Default::default()
    }
}
fn parse_track(value: &Value) -> TrackCandidate {
    let album = &value["album"];
    TrackCandidate {
        source: origin(value),
        title: text(&value["name"]),
        artist: artists(value),
        album: text(&album["name"]),
        album_artist: artists(album),
        duration_ms: value["duration_ms"].as_u64(),
        year: year(&album["release_date"]),
        cover_url: image(album),
        track_number: number(&value["track_number"]),
        disc_number: number(&value["disc_number"]),
        isrc: text(&value["external_ids"]["isrc"]),
        ..Default::default()
    }
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn parses_token_and_attributed_search_items() {
        let token =
            serde_json::json!({"access_token":"fixture","token_type":"Bearer","expires_in":3600});
        assert!(parse_token(&token).is_some_and(|token| token.expires > Instant::now()));
        assert!(parse_token(
            &serde_json::json!({"access_token":"fixture","token_type":"other","expires_in":100})
        )
        .is_none());
        let artist = serde_json::json!({"name":"Björk","external_urls":{"spotify":"https://open.spotify.com/artist/test"},
            "genres":["art pop"],"images":[{"width":64,"url":"https://i.scdn.co/64.jpg"},{"width":640,"url":"https://i.scdn.co/640.jpg"}]});
        let parsed = parse_artist(&artist);
        assert!(parsed.avatar_url.ends_with("640.jpg"));
        assert_eq!(parsed.genres, ["art pop"]);
        assert_eq!(
            parsed.source.source_url,
            "https://open.spotify.com/artist/test"
        );
        let album =
            serde_json::json!({"name":"Debut","release_date":"1993-07-05","artists":[artist]});
        assert_eq!(parse_album(&album).year, Some(1993));
        assert_eq!(
            parse_track(&serde_json::json!({"album":album,"duration_ms":235000})).duration_ms,
            Some(235000)
        );
    }
}
