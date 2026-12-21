use serde::{Deserialize, Serialize};
use std::collections::BTreeMap;

#[derive(
    Clone, Copy, Debug, Default, Deserialize, Eq, Hash, Ord, PartialEq, PartialOrd, Serialize,
)]
#[serde(rename_all = "kebab-case")]
pub enum ProviderId {
    #[default]
    MusicBrainz,
    CoverArtArchive,
    Wikimedia,
    #[serde(rename = "itunes")]
    ITunes,
    Deezer,
    Lrclib,
    #[serde(rename = "theaudiodb")]
    TheAudioDb,
    FanartTv,
    Discogs,
    #[serde(rename = "lastfm")]
    LastFm,
    Spotify,
}

#[derive(Clone, Copy, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct ProviderDescriptor {
    pub id: ProviderId,
    pub display_name: &'static str,
    pub requires_key: bool,
    pub key_fields: &'static [&'static str],
    pub capabilities: &'static [Capability],
    pub docs_url: &'static str,
    pub default_enabled: bool,
    pub default_priority: u16,
    pub preview_only: bool,
}

#[derive(Clone, Copy, Serialize)]
#[serde(rename_all = "camelCase")]
pub enum Capability {
    ArtistAvatar,
    ArtistBio,
    ArtistBanner,
    AlbumCover,
    AlbumMetadata,
    TrackMetadata,
    Lyrics,
}

use Capability::*;
use ProviderId::*;

const fn descriptor(
    id: ProviderId,
    display_name: &'static str,
    key_fields: &'static [&'static str],
    capabilities: &'static [Capability],
    docs_url: &'static str,
    default_priority: u16,
    preview_only: bool,
) -> ProviderDescriptor {
    ProviderDescriptor {
        id,
        display_name,
        key_fields,
        capabilities,
        docs_url,
        default_priority,
        preview_only,
        requires_key: !key_fields.is_empty(),
        default_enabled: key_fields.is_empty(),
    }
}

const KEY: &[&str] = &["apiKey"];
pub const PROVIDERS: &[ProviderDescriptor] = &[
    descriptor(
        MusicBrainz,
        "MusicBrainz",
        &[],
        &[AlbumMetadata, TrackMetadata],
        "https://musicbrainz.org/doc/MusicBrainz_API",
        10,
        false,
    ),
    descriptor(
        CoverArtArchive,
        "Cover Art Archive",
        &[],
        &[AlbumCover],
        "https://coverartarchive.org/",
        20,
        false,
    ),
    descriptor(
        Wikimedia,
        "Wikimedia",
        &[],
        &[ArtistAvatar, ArtistBio],
        "https://www.wikidata.org/wiki/Wikidata:Data_access",
        30,
        false,
    ),
    descriptor(
        ITunes,
        "iTunes",
        &[],
        &[AlbumCover, AlbumMetadata, TrackMetadata],
        "https://performance-partners.apple.com/search-api",
        40,
        true,
    ),
    descriptor(
        Deezer,
        "Deezer",
        &[],
        &[ArtistAvatar, AlbumCover, AlbumMetadata, TrackMetadata],
        "https://developers.deezer.com/api",
        50,
        true,
    ),
    descriptor(
        Lrclib,
        "LRCLIB",
        &[],
        &[Lyrics],
        "https://lrclib.net/docs",
        60,
        false,
    ),
    descriptor(
        TheAudioDb,
        "TheAudioDB",
        KEY,
        &[
            ArtistAvatar,
            ArtistBio,
            ArtistBanner,
            AlbumCover,
            AlbumMetadata,
        ],
        "https://www.theaudiodb.com/docs_api.php",
        70,
        false,
    ),
    descriptor(
        FanartTv,
        "Fanart.tv",
        KEY,
        &[ArtistAvatar, ArtistBanner, AlbumCover],
        "https://fanart.tv/api-docs/",
        80,
        false,
    ),
    descriptor(
        Discogs,
        "Discogs",
        KEY,
        &[ArtistAvatar, ArtistBio, AlbumCover, AlbumMetadata],
        "https://www.discogs.com/developers/",
        90,
        true,
    ),
    descriptor(
        LastFm,
        "Last.fm",
        KEY,
        &[ArtistBio, AlbumCover, AlbumMetadata, TrackMetadata],
        "https://www.last.fm/api",
        100,
        true,
    ),
    descriptor(
        Spotify,
        "Spotify",
        &["clientId", "clientSecret"],
        &[ArtistAvatar, AlbumCover, AlbumMetadata, TrackMetadata],
        "https://developer.spotify.com/documentation/web-api",
        110,
        true,
    ),
];

impl ProviderId {
    pub fn descriptor(self) -> &'static ProviderDescriptor {
        PROVIDERS
            .iter()
            .find(|provider| provider.id == self)
            .expect("provider catalog")
    }
}

#[derive(Clone, Copy, Default, Deserialize, Eq, PartialEq, Serialize)]
#[serde(rename_all = "lowercase")]
pub enum ProxyMode {
    #[default]
    System,
    Direct,
    Custom,
}

#[derive(Clone, Default, Deserialize, Eq, PartialEq, Serialize)]
#[serde(default, rename_all = "camelCase")]
pub struct ProxyConfig {
    pub mode: ProxyMode,
    pub url: Option<String>,
}

// These types deliberately omit Debug: credentials are only serialized to the private store.
#[derive(Clone, Deserialize, PartialEq, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct ProviderConfig {
    pub id: ProviderId,
    pub enabled: bool,
    pub priority: u16,
    pub api_key: Option<String>,
    pub client_id: Option<String>,
    pub client_secret: Option<String>,
}

pub fn has_secret(value: &Option<String>) -> bool {
    value
        .as_deref()
        .is_some_and(|value| !value.trim().is_empty())
}

impl ProviderConfig {
    pub fn defaults(id: ProviderId) -> Self {
        Self {
            id,
            enabled: true,
            priority: id.descriptor().default_priority,
            api_key: None,
            client_id: None,
            client_secret: None,
        }
    }

    pub fn has_credentials(&self) -> bool {
        match self.id {
            Spotify => has_secret(&self.client_id) && has_secret(&self.client_secret),
            id if id.descriptor().requires_key => has_secret(&self.api_key),
            _ => true,
        }
    }
}

#[derive(Clone, Deserialize, PartialEq, Serialize)]
#[serde(default, rename_all = "camelCase")]
pub struct ScraperConfig {
    pub enabled: bool,
    pub auto_fetch_artist_avatars: bool,
    pub preferred_language: String,
    pub proxy: ProxyConfig,
    pub providers: Vec<ProviderConfig>,
}

impl Default for ScraperConfig {
    fn default() -> Self {
        Self {
            enabled: true,
            auto_fetch_artist_avatars: true,
            preferred_language: "en".into(),
            proxy: ProxyConfig::default(),
            providers: PROVIDERS
                .iter()
                .map(|provider| ProviderConfig::defaults(provider.id))
                .collect(),
        }
    }
}

impl ScraperConfig {
    pub fn provider(&self, id: ProviderId) -> ProviderConfig {
        self.providers
            .iter()
            .find(|config| config.id == id)
            .cloned()
            .unwrap_or_else(|| ProviderConfig::defaults(id))
    }
}

macro_rules! data {
    ($name:ident { $($field:ident: $ty:ty),* $(,)? }) => {
        #[derive(Clone, Debug, Default, Deserialize, Serialize)]
        #[serde(default, rename_all = "camelCase")]
        pub struct $name { $(pub $field: $ty),* }
    }
}

data!(ArtistQuery {
    name: String, album_hint: Option<String>, track_hint: Option<String>,
    mbid_hint: Option<String>, language: Option<String>,
});
data!(AlbumQuery {
    album: String, artist: String, year_hint: Option<u32>, mbid_hint: Option<String>,
    language: Option<String>,
});
data!(TrackQuery {
    title: String, artist: String, album: Option<String>, duration_ms: Option<u64>,
    isrc: Option<String>, language: Option<String>,
});
data!(LyricsQuery {
    title: String, artist: String, album: Option<String>, duration_ms: Option<u64>,
});

data!(Attribution {
    provider: ProviderId,
    url: String,
    credit: String,
    license_url: String,
});

#[derive(Clone, Debug, Default, Deserialize, Serialize)]
#[serde(default, rename_all = "camelCase")]
pub struct CandidateSource {
    pub provider: ProviderId,
    pub source_url: String,
    pub confidence: u16,
    pub field_sources: BTreeMap<String, Attribution>,
}

macro_rules! candidate {
    ($name:ident { $($field:ident: $ty:ty),* $(,)? }) => {
        #[derive(Clone, Debug, Default, Deserialize, Serialize)]
        #[serde(default, rename_all = "camelCase")]
        pub struct $name {
            #[serde(flatten)]
            pub source: CandidateSource,
            $(pub $field: $ty),*
        }
        impl Candidate for $name {
            fn source(&self) -> &CandidateSource { &self.source }
            fn source_mut(&mut self) -> &mut CandidateSource { &mut self.source }
        }
    }
}

candidate!(ArtistCandidate {
    name: String, avatar_url: String, banner_url: String, bio: String, genres: Vec<String>,
    country: String, mbid: String, wikidata_id: String, url_relations: Vec<String>,
});
candidate!(AlbumCandidate {
    album: String, artist: String, year: Option<u32>, cover_url: String, description: String,
    genres: Vec<String>, styles: Vec<String>, label: String, mbid: String, release_group_mbid: String,
});
candidate!(TrackCandidate {
    title: String, artist: String, album: String, album_artist: String, duration_ms: Option<u64>,
    track_number: Option<u32>, disc_number: Option<u32>, year: Option<u32>, isrc: String,
    genres: Vec<String>, cover_url: String, mbid: String, release_mbid: String, release_group_mbid: String,
});
candidate!(LyricsCandidate {
    title: String, artist: String, album: String, duration_ms: Option<u64>,
    synced_lyrics: String, plain_lyrics: String, instrumental: bool,
});

pub trait Candidate: Clone {
    fn source(&self) -> &CandidateSource;
    fn source_mut(&mut self) -> &mut CandidateSource;

    fn is_preview_only(&self) -> bool {
        self.source().provider.descriptor().preview_only
            || self
                .source()
                .field_sources
                .values()
                .any(|source| source.provider.descriptor().preview_only)
    }
}

impl CandidateSource {
    pub fn attribution(&self, field: &str) -> Attribution {
        self.field_sources
            .get(field)
            .cloned()
            .unwrap_or_else(|| Attribution {
                provider: self.provider,
                url: self.source_url.clone(),
                ..Attribution::default()
            })
    }
}

#[derive(Clone, Copy, Debug, Deserialize, Eq, PartialEq, Serialize)]
#[serde(rename_all = "camelCase")]
pub enum ProviderStatus {
    Hit,
    Miss,
    Disabled,
    MissingCredentials,
    MissingIdentifier,
    Error,
    PreviewOnly,
}

#[derive(Clone, Debug, Deserialize, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct ProviderOutcome {
    pub provider: ProviderId,
    pub status: ProviderStatus,
    pub candidate_count: usize,
    pub error: Option<String>,
}

#[derive(Clone, Debug, Deserialize, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct ScrapeBundle<T> {
    pub candidates: Vec<T>,
    pub merged: Option<T>,
    pub outcomes: Vec<ProviderOutcome>,
}
