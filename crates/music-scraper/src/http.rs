use crate::{ProviderId, ProxyConfig, ProxyMode, PROVIDERS};
use reqwest::{
    header::{ACCEPT, LOCATION},
    redirect::Policy,
    Client, RequestBuilder, Response,
};
use serde_json::Value;
use std::{collections::HashMap, sync::Arc, time::Duration};
use tokio::{
    sync::Mutex,
    time::{sleep_until, Instant},
};
use url::Url;

const MAX_JSON_BYTES: usize = 2 * 1024 * 1024;
pub const MAX_IMAGE_BYTES: usize = 12 * 1024 * 1024;
const USER_AGENT: &str = "OFPlayer/26.1 (https://ofplayer.org)";

#[derive(Debug)]
pub(crate) struct HttpError(&'static str, Option<u16>);

impl HttpError {
    pub(crate) fn invalid() -> Self {
        Self("Invalid provider response", None)
    }
    pub(crate) fn unauthorized(&self) -> bool {
        self.1 == Some(401)
    }
    pub(crate) fn not_found(&self) -> bool {
        self.1 == Some(404)
    }
}

impl std::fmt::Display for HttpError {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        match self.1 {
            Some(code) => write!(f, "{} ({code})", self.0),
            None => f.write_str(self.0),
        }
    }
}

type Limits = Arc<HashMap<ProviderId, Mutex<Instant>>>;

#[derive(Clone)]
pub struct ScraperHttp {
    client: Client,
    limits: Limits,
}

impl ScraperHttp {
    pub fn new(proxy: &ProxyConfig) -> Result<Self, String> {
        Ok(Self {
            client: build_client(proxy)?,
            limits: Arc::new(
                PROVIDERS
                    .iter()
                    .map(|p| (p.id, Mutex::new(Instant::now())))
                    .collect(),
            ),
        })
    }

    pub(crate) fn reconfigure(&self, proxy: &ProxyConfig) -> Result<Self, String> {
        Ok(Self {
            client: build_client(proxy)?,
            limits: self.limits.clone(),
        })
    }

    pub fn validate_proxy(proxy: &ProxyConfig) -> Result<(), String> {
        if proxy.mode == ProxyMode::Custom {
            custom_proxy(proxy)?;
        }
        Ok(())
    }

    pub(crate) fn get(&self, url: Url) -> RequestBuilder {
        self.client.get(url)
    }
    pub(crate) fn post(&self, url: &str) -> RequestBuilder {
        self.client.post(url)
    }

    pub(crate) async fn json(
        &self,
        provider: ProviderId,
        request: RequestBuilder,
    ) -> Result<Value, HttpError> {
        let bytes = self
            .read(
                provider,
                request.header(ACCEPT, "application/json"),
                MAX_JSON_BYTES,
            )
            .await?;
        serde_json::from_slice(&bytes).map_err(|_| HttpError::invalid())
    }

    pub async fn image(&self, provider: ProviderId, url: &str) -> Result<ScraperImage, String> {
        let url = Url::parse(url).map_err(|_| "Invalid artwork URL")?;
        if !safe_https(&url) || !artwork_host(provider, url.host_str().unwrap_or_default()) {
            return Err("Artwork URL is outside the provider's HTTPS endpoints".into());
        }
        let bytes = self
            .read(provider, self.client.get(url), MAX_IMAGE_BYTES)
            .await
            .map_err(|error| error.to_string())?;
        let format = ImageFormat::detect(&bytes).ok_or("Unsupported artwork image format")?;
        Ok(ScraperImage { bytes, format })
    }

    async fn read(
        &self,
        provider: ProviderId,
        request: RequestBuilder,
        limit: usize,
    ) -> Result<Vec<u8>, HttpError> {
        let mut next = self.limits[&provider].lock().await;
        if *next > Instant::now() + Duration::from_secs(10) {
            return Err(HttpError("Provider cooling down", None));
        }
        sleep_until(*next).await;
        *next = Instant::now() + interval(provider);
        let mut response = send(request).await?;
        // The Archive documents legacy HTTP Location values. Upgrade those hops
        // before issuing a new anonymous request to the same archival service.
        if provider == ProviderId::CoverArtArchive && response.status().is_redirection() {
            if let Some(target) = response
                .headers()
                .get(LOCATION)
                .and_then(|value| value.to_str().ok())
                .and_then(|location| archive_redirect(response.url(), location))
            {
                response = send(self.client.get(target)).await?;
            }
        }
        if let Some(seconds) = retry_after(&response) {
            if let Some(deadline) = Instant::now().checked_add(Duration::from_secs(seconds)) {
                *next = (*next).max(deadline);
            }
        }
        let status = response.status();
        if !status.is_success() {
            return Err(HttpError("Provider HTTP error", Some(status.as_u16())));
        }
        bounded(response, limit).await
    }
}

async fn send(request: RequestBuilder) -> Result<Response, HttpError> {
    request.send().await.map_err(|error| {
        let message = if error.is_timeout() {
            "Provider request timed out"
        } else {
            "Provider request failed"
        };
        HttpError(message, None)
    })
}

fn archive_redirect(source: &Url, location: &str) -> Option<Url> {
    let mut target = source.join(location).ok()?;
    if target.scheme() != "http" || !archive(source.host_str()?) || !archive(target.host_str()?) {
        return None;
    }
    target.set_scheme("https").ok()?;
    safe_https(&target).then_some(target)
}

fn interval(provider: ProviderId) -> Duration {
    Duration::from_millis(match provider {
        ProviderId::MusicBrainz => 1100,
        ProviderId::Discogs => 1000,
        ProviderId::ITunes => 3100,
        ProviderId::Lrclib => 700,
        ProviderId::FanartTv => 500,
        ProviderId::Wikimedia => 250,
        _ => 120,
    })
}

fn retry_after(response: &Response) -> Option<u64> {
    if !matches!(response.status().as_u16(), 429 | 503) {
        return None;
    }
    let value = response
        .headers()
        .get(reqwest::header::RETRY_AFTER)?
        .to_str()
        .ok()?;
    value.parse().ok()
}

async fn bounded(mut response: Response, limit: usize) -> Result<Vec<u8>, HttpError> {
    let too_large = || HttpError("Provider response exceeds size limit", None);
    if response
        .content_length()
        .is_some_and(|len| len > limit as u64)
    {
        return Err(too_large());
    }
    let mut bytes = Vec::new();
    while let Some(chunk) = response
        .chunk()
        .await
        .map_err(|_| HttpError("Provider response interrupted", None))?
    {
        if chunk.len() > limit - bytes.len() {
            return Err(too_large());
        }
        bytes.extend_from_slice(&chunk);
    }
    Ok(bytes)
}

fn custom_proxy(proxy: &ProxyConfig) -> Result<reqwest::Proxy, String> {
    let url = proxy
        .url
        .as_deref()
        .and_then(|url| Url::parse(url).ok())
        .ok_or("Invalid custom proxy URL")?;
    if !matches!(url.scheme(), "http" | "https")
        || url.host_str().is_none()
        || url.query().is_some()
        || url.fragment().is_some()
        || url.path() != "/"
    {
        return Err("Invalid custom proxy URL".into());
    }
    reqwest::Proxy::all(url.as_str()).map_err(|_| "Invalid custom proxy URL".into())
}

fn build_client(proxy: &ProxyConfig) -> Result<Client, String> {
    let mut builder = Client::builder()
        .user_agent(USER_AGENT)
        .timeout(Duration::from_secs(10))
        .redirect(Policy::custom(|attempt| {
            let url = attempt.url();
            let source = attempt
                .previous()
                .first()
                .and_then(Url::host_str)
                .unwrap_or_default();
            let target = url.host_str().unwrap_or_default();
            let allowed = (archive(source) && archive(target))
                || (source == target
                    && matches!(
                        source,
                        "www.wikidata.org"
                            | "en.wikipedia.org"
                            | "zh.wikipedia.org"
                            | "ja.wikipedia.org"
                            | "fr.wikipedia.org"
                            | "de.wikipedia.org"
                    ))
                || (artwork_host(ProviderId::Wikimedia, source)
                    && artwork_host(ProviderId::Wikimedia, target));
            if safe_https(url) && allowed && attempt.previous().len() < 5 {
                attempt.follow()
            } else {
                attempt.stop()
            }
        }));
    builder = match proxy.mode {
        ProxyMode::System => builder,
        ProxyMode::Direct => builder.no_proxy(),
        ProxyMode::Custom => builder.no_proxy().proxy(custom_proxy(proxy)?),
    };
    builder
        .build()
        .map_err(|_| "Could not initialize scraper HTTP client".into())
}

fn safe_https(url: &Url) -> bool {
    url.scheme() == "https"
        && url.port().is_none()
        && url.username().is_empty()
        && url.password().is_none()
}

fn archive(host: &str) -> bool {
    host == "coverartarchive.org" || host == "archive.org" || host.ends_with(".archive.org")
}

fn artwork_host(provider: ProviderId, host: &str) -> bool {
    match provider {
        ProviderId::CoverArtArchive => archive(host),
        ProviderId::Wikimedia => matches!(host, "commons.wikimedia.org" | "upload.wikimedia.org"),
        ProviderId::TheAudioDb => matches!(
            host,
            "www.theaudiodb.com" | "theaudiodb.com" | "r2.theaudiodb.com"
        ),
        ProviderId::FanartTv => matches!(host, "fanart.tv" | "assets.fanart.tv"),
        _ => false,
    }
}

#[derive(Clone, Copy, Debug, Eq, PartialEq)]
pub enum ImageFormat {
    Jpeg,
    Png,
    WebP,
}

impl ImageFormat {
    pub fn detect(bytes: &[u8]) -> Option<Self> {
        if bytes.starts_with(&[0xff, 0xd8, 0xff]) {
            Some(Self::Jpeg)
        } else if bytes.starts_with(b"\x89PNG\r\n\x1a\n") {
            Some(Self::Png)
        } else if bytes.starts_with(b"RIFF") && bytes.get(8..12) == Some(b"WEBP") {
            Some(Self::WebP)
        } else {
            None
        }
    }

    pub fn mime(self) -> &'static str {
        match self {
            Self::Jpeg => "image/jpeg",
            Self::Png => "image/png",
            Self::WebP => "image/webp",
        }
    }

    pub fn extension(self) -> &'static str {
        match self {
            Self::Jpeg => "jpg",
            Self::Png => "png",
            Self::WebP => "webp",
        }
    }
}

pub struct ScraperImage {
    pub bytes: Vec<u8>,
    pub format: ImageFormat,
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn validates_proxy_without_echoing_credentials() {
        let mut proxy = ProxyConfig {
            mode: ProxyMode::Custom,
            url: Some("http://user:fixture@localhost:3128".into()),
        };
        assert!(ScraperHttp::validate_proxy(&proxy).is_ok());
        proxy.url = Some("file:///fixture".into());
        assert_eq!(
            ScraperHttp::validate_proxy(&proxy).unwrap_err(),
            "Invalid custom proxy URL"
        );
        proxy.url = None;
        assert!(ScraperHttp::validate_proxy(&proxy).is_err());
        proxy.mode = ProxyMode::Direct;
        assert!(ScraperHttp::validate_proxy(&proxy).is_ok());
    }

    #[test]
    fn validates_magic_and_artwork_origin() {
        let source = Url::parse("https://coverartarchive.org/release/id").unwrap();
        let redirect = archive_redirect(&source, "http://archive.org/download/cover.jpg").unwrap();
        assert_eq!(redirect.as_str(), "https://archive.org/download/cover.jpg");
        assert!(archive_redirect(&source, "http://archive.org.local/cover.jpg").is_none());
        assert_eq!(
            ImageFormat::detect(b"RIFF1234WEBP"),
            Some(ImageFormat::WebP)
        );
        assert_eq!(ImageFormat::detect(b"<html>"), None);
        assert!(artwork_host(
            ProviderId::CoverArtArchive,
            "ia123.archive.org"
        ));
        assert!(!artwork_host(
            ProviderId::CoverArtArchive,
            "archive.org.local"
        ));
        assert!(!safe_https(
            &Url::parse("https://user@example.org/image").unwrap()
        ));
    }
}
