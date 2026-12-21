use music_scraper::{
    has_secret, Attribution, ProviderId, ProxyConfig, ProxyMode, ScraperConfig, ScraperHttp,
    PROVIDERS,
};
use rusqlite::{params, Connection, OptionalExtension, Row, TransactionBehavior};
use serde::{de::DeserializeOwned, Deserialize, Serialize};
use std::collections::BTreeMap;

const PROFILE_FIELDS: &str = "artist_key, display_name, avatar_path, banner_path, bio, genres_json,
    country, mbid, wikidata_id, source_provider, source_url, is_manual_override, updated_at, expires_at,
    attributions_json";

pub(crate) fn ensure_schema(connection: &Connection) -> Result<(), String> {
    connection.execute_batch(
        "CREATE TABLE IF NOT EXISTS scraper_config (
            id INTEGER PRIMARY KEY CHECK (id = 1), payload_json TEXT NOT NULL, updated_at INTEGER NOT NULL
        );
        CREATE TABLE IF NOT EXISTS artist_profiles (
            artist_key TEXT PRIMARY KEY NOT NULL, display_name TEXT NOT NULL,
            avatar_path TEXT NOT NULL DEFAULT '', banner_path TEXT NOT NULL DEFAULT '',
            bio TEXT NOT NULL DEFAULT '', genres_json TEXT NOT NULL DEFAULT '[]',
            country TEXT NOT NULL DEFAULT '', mbid TEXT NOT NULL DEFAULT '', wikidata_id TEXT NOT NULL DEFAULT '',
            source_provider TEXT NOT NULL DEFAULT '', source_url TEXT NOT NULL DEFAULT '',
            is_manual_override INTEGER NOT NULL DEFAULT 0, updated_at INTEGER NOT NULL, expires_at INTEGER NOT NULL,
            attributions_json TEXT NOT NULL DEFAULT '{}'
        );
        CREATE TABLE IF NOT EXISTS scrape_cache (
            cache_key TEXT PRIMARY KEY NOT NULL, kind TEXT NOT NULL, payload_json TEXT NOT NULL,
            hit INTEGER NOT NULL, updated_at INTEGER NOT NULL, expires_at INTEGER NOT NULL
        );
        CREATE INDEX IF NOT EXISTS scrape_cache_expiry ON scrape_cache(expires_at);",
    ).map_err(db)
}

pub(crate) fn now() -> i64 {
    chrono::Utc::now().timestamp()
}

fn db(_: rusqlite::Error) -> String {
    "Scraper database operation failed".into()
}
fn encode(value: &impl Serialize) -> Result<String, String> {
    serde_json::to_string(value).map_err(|_| "Could not encode scraper data".into())
}

pub(crate) fn config(connection: &Connection) -> Result<ScraperConfig, String> {
    let payload: Option<String> = connection
        .query_row(
            "SELECT payload_json FROM scraper_config WHERE id = 1",
            [],
            |row| row.get(0),
        )
        .optional()
        .map_err(db)?;
    payload
        .map(|value| {
            serde_json::from_str(&value).map_err(|_| "Invalid saved scraper configuration".into())
        })
        .transpose()
        .map(Option::unwrap_or_default)
}

#[derive(Default, Deserialize)]
#[serde(default, rename_all = "camelCase")]
pub(crate) struct ConfigPatch {
    enabled: Option<bool>,
    auto_fetch_artist_avatars: Option<bool>,
    preferred_language: Option<String>,
    proxy: Option<ProxyPatch>,
    providers: Vec<ProviderPatch>,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct ProxyPatch {
    mode: Option<ProxyMode>,
    url: Option<String>,
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct ProviderPatch {
    id: ProviderId,
    enabled: Option<bool>,
    priority: Option<u16>,
    api_key: Option<String>,
    client_id: Option<String>,
    client_secret: Option<String>,
    #[serde(default)]
    clear_api_key: bool,
    #[serde(default)]
    clear_client_id: bool,
    #[serde(default)]
    clear_client_secret: bool,
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
pub(crate) struct PublicScraperConfig {
    enabled: bool,
    auto_fetch_artist_avatars: bool,
    preferred_language: String,
    proxy: ProxyConfig,
    providers: Vec<PublicProviderConfig>,
}
#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct PublicProviderConfig {
    id: ProviderId,
    enabled: bool,
    priority: u16,
    has_api_key: bool,
    has_client_id: bool,
    has_client_secret: bool,
}
impl From<&ScraperConfig> for PublicScraperConfig {
    fn from(config: &ScraperConfig) -> Self {
        let mut proxy = config.proxy.clone();
        proxy.url = proxy.url.as_deref().and_then(|value| {
            let mut url = url::Url::parse(value).ok()?;
            url.set_password(None).ok()?;
            url.set_username("").ok()?;
            url.set_query(None);
            url.set_fragment(None);
            Some(url.origin().ascii_serialization())
        });
        Self {
            enabled: config.enabled,
            auto_fetch_artist_avatars: config.auto_fetch_artist_avatars,
            preferred_language: config.preferred_language.clone(),
            proxy,
            providers: PROVIDERS
                .iter()
                .map(|descriptor| {
                    let provider = config.provider(descriptor.id);
                    PublicProviderConfig {
                        id: provider.id,
                        enabled: provider.enabled,
                        priority: provider.priority,
                        has_api_key: has_secret(&provider.api_key),
                        has_client_id: has_secret(&provider.client_id),
                        has_client_secret: has_secret(&provider.client_secret),
                    }
                })
                .collect(),
        }
    }
}

pub(crate) fn save_config(
    connection: &mut Connection,
    patch: ConfigPatch,
) -> Result<PublicScraperConfig, String> {
    let transaction = connection
        .transaction_with_behavior(TransactionBehavior::Immediate)
        .map_err(db)?;
    let mut config = config(&transaction)?;
    let previous = config.clone();
    if let Some(enabled) = patch.enabled {
        config.enabled = enabled;
    }
    if let Some(enabled) = patch.auto_fetch_artist_avatars {
        config.auto_fetch_artist_avatars = enabled;
    }
    if let Some(language) = patch.preferred_language {
        let language = language.trim();
        if language.is_empty()
            || language.len() > 32
            || !language
                .bytes()
                .all(|byte| byte.is_ascii_alphanumeric() || matches!(byte, b'-' | b'_'))
        {
            return Err("Invalid scraper language".into());
        }
        config.preferred_language = language.to_owned();
    }
    if let Some(proxy) = patch.proxy {
        if let Some(mode) = proxy.mode {
            config.proxy.mode = mode;
        }
        if let Some(url) = proxy.url {
            let public = PublicScraperConfig::from(&config).proxy.url;
            if public.as_deref() != Some(url.as_str()) {
                config.proxy.url = (!url.is_empty()).then_some(url);
            }
        }
    }
    ScraperHttp::validate_proxy(&config.proxy)?;
    for change in patch.providers {
        let mut provider = config.provider(change.id);
        if let Some(enabled) = change.enabled {
            provider.enabled = enabled;
        }
        if let Some(priority) = change.priority {
            provider.priority = priority;
        }
        update_secret(&mut provider.api_key, change.api_key, change.clear_api_key)?;
        update_secret(
            &mut provider.client_id,
            change.client_id,
            change.clear_client_id,
        )?;
        update_secret(
            &mut provider.client_secret,
            change.client_secret,
            change.clear_client_secret,
        )?;
        config.providers.retain(|item| item.id != change.id);
        config.providers.push(provider);
    }
    config.providers.sort_by_key(|provider| provider.id);
    if config != previous {
        transaction.execute("INSERT INTO scraper_config (id, payload_json, updated_at) VALUES (1, ?1, ?2)
            ON CONFLICT(id) DO UPDATE SET payload_json = excluded.payload_json, updated_at = excluded.updated_at",
            params![encode(&config)?, now()]).map_err(db)?;
        transaction
            .execute("DELETE FROM scrape_cache", [])
            .map_err(db)?;
    }
    transaction.commit().map_err(db)?;
    Ok(PublicScraperConfig::from(&config))
}

fn update_secret(
    target: &mut Option<String>,
    update: Option<String>,
    clear: bool,
) -> Result<(), String> {
    if clear {
        *target = None;
    } else if let Some(value) = update {
        if value.len() > 2048
            || value.chars().any(char::is_control)
            || (!value.is_empty() && value.trim().is_empty())
        {
            return Err("Invalid provider credential".into());
        }
        *target = (!value.is_empty()).then_some(value);
    }
    Ok(())
}

#[derive(Default, Serialize)]
#[serde(rename_all = "camelCase")]
pub(crate) struct ArtistProfile {
    pub artist_key: String,
    pub display_name: String,
    pub avatar_path: String,
    pub banner_path: String,
    pub bio: String,
    pub genres: Vec<String>,
    pub country: String,
    pub mbid: String,
    pub wikidata_id: String,
    pub source_provider: Option<ProviderId>,
    pub source_url: String,
    pub is_manual_override: bool,
    pub updated_at: i64,
    pub expires_at: i64,
    pub attributions: BTreeMap<String, Attribution>,
}

fn decode_field<T: DeserializeOwned + Default>(row: &Row<'_>, index: usize) -> rusqlite::Result<T> {
    Ok(serde_json::from_str(&row.get::<_, String>(index)?).unwrap_or_default())
}
fn profile_row(row: &Row<'_>) -> rusqlite::Result<ArtistProfile> {
    let provider: String = row.get(9)?;
    Ok(ArtistProfile {
        artist_key: row.get(0)?,
        display_name: row.get(1)?,
        avatar_path: row.get(2)?,
        banner_path: row.get(3)?,
        bio: row.get(4)?,
        genres: decode_field(row, 5)?,
        country: row.get(6)?,
        mbid: row.get(7)?,
        wikidata_id: row.get(8)?,
        source_provider: serde_json::from_value(serde_json::Value::String(provider)).ok(),
        source_url: row.get(10)?,
        is_manual_override: row.get(11)?,
        updated_at: row.get(12)?,
        expires_at: row.get(13)?,
        attributions: decode_field(row, 14)?,
    })
}

pub(crate) fn profile(connection: &Connection, key: &str) -> Result<Option<ArtistProfile>, String> {
    connection
        .query_row(
            &format!("SELECT {PROFILE_FIELDS} FROM artist_profiles WHERE artist_key = ?1"),
            [key],
            profile_row,
        )
        .optional()
        .map_err(db)
}

pub(crate) fn profiles(
    connection: &Connection,
    keys: &[String],
) -> Result<BTreeMap<String, ArtistProfile>, String> {
    let mut profiles = BTreeMap::new();
    for batch in keys.chunks(256) {
        let placeholders = vec!["?"; batch.len()].join(",");
        let mut statement = connection
            .prepare(&format!(
                "SELECT {PROFILE_FIELDS} FROM artist_profiles WHERE artist_key IN ({placeholders})"
            ))
            .map_err(db)?;
        let rows = statement
            .query_map(rusqlite::params_from_iter(batch), profile_row)
            .map_err(db)?;
        for row in rows {
            let profile = row.map_err(db)?;
            profiles.insert(profile.artist_key.clone(), profile);
        }
    }
    Ok(profiles)
}

pub(crate) fn save_profile(connection: &Connection, profile: &ArtistProfile) -> Result<(), String> {
    let provider = serde_json::to_value(profile.source_provider)
        .map_err(|_| "Invalid artist profile source")?;
    connection.execute(&format!("INSERT INTO artist_profiles ({PROFILE_FIELDS})
        VALUES (?1,?2,?3,?4,?5,?6,?7,?8,?9,?10,?11,?12,?13,?14,?15)
        ON CONFLICT(artist_key) DO UPDATE SET
            display_name=excluded.display_name, avatar_path=excluded.avatar_path, banner_path=excluded.banner_path,
            bio=excluded.bio, genres_json=excluded.genres_json, country=excluded.country, mbid=excluded.mbid,
            wikidata_id=excluded.wikidata_id, source_provider=excluded.source_provider, source_url=excluded.source_url,
            is_manual_override=excluded.is_manual_override, updated_at=excluded.updated_at,
            expires_at=excluded.expires_at, attributions_json=excluded.attributions_json
        WHERE excluded.is_manual_override = 1 OR artist_profiles.is_manual_override = 0"),
        params![profile.artist_key, profile.display_name, profile.avatar_path, profile.banner_path, profile.bio,
            encode(&profile.genres)?, profile.country, profile.mbid, profile.wikidata_id,
            provider.as_str().unwrap_or_default(), profile.source_url, profile.is_manual_override,
            profile.updated_at, profile.expires_at, encode(&profile.attributions)?]).map_err(db)?;
    Ok(())
}

pub(crate) fn delete_profile(connection: &Connection, key: &str) -> Result<bool, String> {
    connection
        .execute("DELETE FROM artist_profiles WHERE artist_key = ?1", [key])
        .map(|count| count > 0)
        .map_err(db)
}

pub(crate) fn cache<T: DeserializeOwned>(
    connection: &Connection,
    key: &str,
    now: i64,
) -> Result<Option<T>, String> {
    let payload: Option<String> = connection
        .query_row(
            "SELECT payload_json FROM scrape_cache WHERE cache_key = ?1 AND expires_at > ?2",
            params![key, now],
            |row| row.get(0),
        )
        .optional()
        .map_err(db)?;
    Ok(payload.and_then(|payload| serde_json::from_str(&payload).ok()))
}

pub(crate) fn save_cache(
    connection: &Connection,
    key: &str,
    kind: &str,
    payload: &impl Serialize,
    hit: bool,
    now: i64,
    expires_at: i64,
) -> Result<(), String> {
    connection
        .execute("DELETE FROM scrape_cache WHERE expires_at <= ?1", [now])
        .map_err(db)?;
    connection.execute("INSERT INTO scrape_cache (cache_key,kind,payload_json,hit,updated_at,expires_at)
        VALUES (?1,?2,?3,?4,?5,?6) ON CONFLICT(cache_key) DO UPDATE SET
        payload_json=excluded.payload_json, hit=excluded.hit, updated_at=excluded.updated_at, expires_at=excluded.expires_at",
        params![key, kind, encode(payload)?, hit, now, expires_at]).map_err(db)?;
    Ok(())
}

pub(crate) fn clear_cache(
    connection: &mut Connection,
    clear_profiles: bool,
) -> Result<(usize, usize), String> {
    let transaction = connection.transaction().map_err(db)?;
    let cached = transaction
        .execute("DELETE FROM scrape_cache", [])
        .map_err(db)?;
    let profiles = if clear_profiles {
        transaction
            .execute(
                "DELETE FROM artist_profiles WHERE is_manual_override = 0",
                [],
            )
            .map_err(db)?
    } else {
        0
    };
    transaction.commit().map_err(db)?;
    Ok((cached, profiles))
}

#[cfg(test)]
#[path = "scraper_store/tests.rs"]
mod tests;
