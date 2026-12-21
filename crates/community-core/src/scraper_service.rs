use crate::scraper_store as store;
use base64::{engine::general_purpose::STANDARD, Engine};
use music_scraper::*;
use rusqlite::Connection;
use serde::{de::DeserializeOwned, Serialize};
use serde_json::{json, Value};
use sha2::{Digest, Sha256};
use std::path::Path;
use tokio::runtime::{Builder, Runtime};

mod artwork;
use artwork::{cache_artwork, download, read_local_image};
#[path = "scraper_service/writeback.rs"]
pub(crate) mod writeback;

const PROFILE_TTL: i64 = 90 * 24 * 60 * 60;
const CACHE_TTL: i64 = 30 * 24 * 60 * 60;
const MISS_TTL: i64 = 24 * 60 * 60;

#[cfg(test)]
#[test]
fn scraper_cache_keeps_hits_and_misses_and_force_refresh_bypasses_them() {
    use std::cell::Cell;
    let db = Connection::open_in_memory().unwrap();
    store::ensure_schema(&db).unwrap();
    let mut service = ScraperService::default();
    let calls = Cell::new(0);
    let mut scrape = |force, hit: bool| {
        service
            .cached(&db, "artist", &"Example", force, |_, _| {
                calls.set(calls.get() + 1);
                Box::pin(async move {
                    let candidate = hit.then(ArtistCandidate::default);
                    ScrapeBundle {
                        candidates: candidate.iter().cloned().collect(),
                        merged: candidate,
                        outcomes: Vec::new(),
                    }
                })
            })
            .unwrap()
    };
    let ttl = || {
        db.query_row(
            "SELECT expires_at-updated_at FROM scrape_cache",
            [],
            |row| row.get::<_, i64>(0),
        )
        .unwrap()
    };
    assert!(scrape(false, false).candidates.is_empty());
    assert_eq!(ttl(), 24 * 60 * 60);
    assert!(scrape(false, true).candidates.is_empty());
    assert_eq!(calls.get(), 1);
    assert_eq!(scrape(true, true).candidates.len(), 1);
    assert_eq!(ttl(), 30 * 24 * 60 * 60);
    assert_eq!(scrape(false, false).candidates.len(), 1);
    assert_eq!(calls.get(), 2);
    let profile = profile_from_candidate("artist", ArtistCandidate::default(), false);
    assert_eq!(profile.expires_at - profile.updated_at, 90 * 24 * 60 * 60);
}

#[derive(Default)]
pub struct ScraperService {
    client: Option<(Runtime, MusicScraper)>,
}

#[derive(Serialize)]
pub(crate) struct ArtistFetch {
    profile: Option<store::ArtistProfile>,
    bundle: ScrapeBundle<ArtistCandidate>,
}

impl ScraperService {
    fn client(&mut self, config: ScraperConfig) -> Result<(&Runtime, &MusicScraper), String> {
        if self.client.is_none() {
            let runtime = Builder::new_current_thread()
                .enable_all()
                .build()
                .map_err(|_| "Could not initialize scraper runtime")?;
            self.client = Some((runtime, MusicScraper::new(config)?));
        } else if let Some((_, engine)) = self.client.as_mut() {
            engine.set_config(config)?;
        }
        let (runtime, engine) = self.client.as_ref().ok_or("Scraper runtime unavailable")?;
        Ok((runtime, engine))
    }

    pub(crate) fn fetch_artist(
        &mut self,
        connection: &Connection,
        key: &str,
        query: ArtistQuery,
        force: bool,
    ) -> Result<ArtistFetch, String> {
        let current = store::profile(connection, key)?;
        let config = store::config(connection)?;
        let bundle = self.cached(connection, "artist", &query, force, |engine, query| {
            Box::pin(engine.scrape_artist(query))
        })?;
        let fresh = current.as_ref().is_some_and(|profile| {
            profile.is_manual_override || (!force && profile.expires_at > store::now())
        });
        if !fresh && config.enabled && config.auto_fetch_artist_avatars {
            if let Some(candidate) = bundle.merged.clone() {
                let mut profile = profile_from_candidate(key, candidate.clone(), false);
                self.populate_artist_images(&config, &candidate, &mut profile, current.as_ref())?;
                if !profile.avatar_path.is_empty()
                    || !profile.bio.is_empty()
                    || !profile.banner_path.is_empty()
                {
                    store::save_profile(connection, &profile)?;
                    return Ok(ArtistFetch {
                        profile: store::profile(connection, key)?,
                        bundle,
                    });
                }
            }
        }
        Ok(ArtistFetch {
            profile: current,
            bundle,
        })
    }

    pub(crate) fn apply_artist_profile(
        &mut self,
        connection: &Connection,
        key: &str,
        name: &str,
        candidate: Option<ArtistCandidate>,
        local_avatar: Option<&Path>,
    ) -> Result<store::ArtistProfile, String> {
        if candidate.is_none() && local_avatar.is_none() {
            return Err("An artist candidate or local avatar is required".into());
        }
        let mut profile = match candidate {
            Some(candidate) => {
                let config = store::config(connection)?;
                let mut image_candidate = candidate.clone();
                if local_avatar.is_some() {
                    image_candidate.avatar_url.clear();
                }
                let mut profile = profile_from_candidate(key, candidate, true);
                self.populate_artist_images(&config, &image_candidate, &mut profile, None)?;
                profile
            }
            None => store::profile(connection, key)?.unwrap_or_else(|| store::ArtistProfile {
                artist_key: key.into(),
                display_name: name.into(),
                ..Default::default()
            }),
        };
        if let Some(path) = local_avatar {
            profile.avatar_path = cache_artwork(read_local_image(path)?)?;
            profile.attributions.remove("avatarUrl");
        }
        if profile.display_name.trim().is_empty() {
            profile.display_name = name.into();
        }
        profile.is_manual_override = true;
        profile.updated_at = store::now();
        profile.expires_at = i64::MAX;
        store::save_profile(connection, &profile)?;
        Ok(profile)
    }

    fn populate_artist_images(
        &mut self,
        config: &ScraperConfig,
        candidate: &ArtistCandidate,
        profile: &mut store::ArtistProfile,
        previous: Option<&store::ArtistProfile>,
    ) -> Result<(), String> {
        if candidate.avatar_url.is_empty() && candidate.banner_url.is_empty() {
            return Ok(());
        }
        if !config.enabled {
            return Err("Scraper network access is disabled".into());
        }
        let (runtime, engine) = self.client(config.clone())?;
        let http = engine.http();
        let (avatar, banner) = runtime.block_on(async {
            futures_util::join!(
                download(
                    http,
                    candidate.source.attribution("avatarUrl"),
                    &candidate.avatar_url
                ),
                download(
                    http,
                    candidate.source.attribution("bannerUrl"),
                    &candidate.banner_url
                )
            )
        });
        for (field, download, path, old_path) in [
            (
                "avatarUrl",
                avatar,
                &mut profile.avatar_path,
                previous.map(|item| &item.avatar_path),
            ),
            (
                "bannerUrl",
                banner,
                &mut profile.banner_path,
                previous.map(|item| &item.banner_path),
            ),
        ] {
            match download.and_then(|image| image.map(cache_artwork).transpose()) {
                Ok(local) => *path = local.unwrap_or_default(),
                Err(error) if profile.is_manual_override => return Err(error),
                Err(_) => {
                    profile.expires_at = store::now() + MISS_TTL;
                    profile.attributions.remove(field);
                    if let Some(old) = old_path.filter(|old| Path::new(old).is_file()) {
                        *path = old.clone();
                        if let Some(credit) = previous.and_then(|item| item.attributions.get(field))
                        {
                            profile.attributions.insert(field.into(), credit.clone());
                        }
                    }
                }
            }
        }
        Ok(())
    }

    pub(crate) fn search_album(
        &mut self,
        connection: &Connection,
        query: AlbumQuery,
        force: bool,
    ) -> Result<ScrapeBundle<AlbumCandidate>, String> {
        self.cached(connection, "album", &query, force, |engine, query| {
            Box::pin(engine.scrape_album(query))
        })
    }

    pub(crate) fn search_track(
        &mut self,
        connection: &Connection,
        query: TrackQuery,
        force: bool,
    ) -> Result<ScrapeBundle<TrackCandidate>, String> {
        self.cached(connection, "track", &query, force, |engine, query| {
            Box::pin(engine.scrape_track(query))
        })
    }

    pub(crate) fn search_lyrics(
        &mut self,
        connection: &Connection,
        query: LyricsQuery,
        force: bool,
    ) -> Result<ScrapeBundle<LyricsCandidate>, String> {
        self.cached(connection, "lyrics", &query, force, |engine, query| {
            Box::pin(engine.scrape_lyrics(query))
        })
    }

    fn cached<Q, T>(
        &mut self,
        connection: &Connection,
        kind: &str,
        query: &Q,
        force: bool,
        fetch: impl for<'a> FnOnce(
            &'a MusicScraper,
            &'a Q,
        ) -> futures_util::future::LocalBoxFuture<'a, ScrapeBundle<T>>,
    ) -> Result<ScrapeBundle<T>, String>
    where
        Q: Serialize,
        T: Candidate + Serialize + DeserializeOwned,
    {
        let config = store::config(connection)?;
        let bytes = serde_json::to_vec(query).map_err(|_| "Invalid scraper query")?;
        let key = format!("v1:{kind}:{:x}", Sha256::digest(bytes));
        if config.enabled && !force {
            if let Some(bundle) = store::cache(connection, &key, store::now())? {
                return Ok(bundle);
            }
        }
        let enabled = config.enabled;
        let (runtime, engine) = self.client(config)?;
        let bundle = runtime.block_on(fetch(engine, query));
        if enabled {
            let hit = !bundle.candidates.is_empty();
            let complete_miss = bundle.candidates.is_empty()
                && bundle
                    .outcomes
                    .iter()
                    .all(|outcome| outcome.status != ProviderStatus::Error);
            if hit || complete_miss {
                let now = store::now();
                store::save_cache(
                    connection,
                    &key,
                    kind,
                    &bundle,
                    hit,
                    now,
                    now + if hit { CACHE_TTL } else { MISS_TTL },
                )?;
            }
        }
        Ok(bundle)
    }

    pub(crate) fn apply_track_metadata(
        &mut self,
        connection: &Connection,
        track: &Value,
        candidate: TrackCandidate,
        cache_cover: bool,
        write_to_file: bool,
        apply: impl FnOnce(&Value) -> Result<Value, String>,
    ) -> Result<Value, String> {
        let cover = if !candidate.cover_url.is_empty() && (cache_cover || write_to_file) {
            let config = store::config(connection)?;
            if !config.enabled {
                return Err("Scraper network access is disabled".into());
            }
            let (runtime, engine) = self.client(config)?;
            runtime.block_on(download(
                engine.http(),
                candidate.source.attribution("coverUrl"),
                &candidate.cover_url,
            ))?
        } else {
            None
        };
        let patch = track_patch(&candidate, cover.as_ref().filter(|_| cache_cover));
        if patch.as_object().is_none_or(|fields| fields.is_empty()) && cover.is_none() {
            return Err("No applicable track metadata".into());
        }
        let update = || apply(&patch);
        if write_to_file {
            let path = writeback::local_audio_path(track)?;
            writeback::stage_tags(&path, &candidate, cover.as_ref())?.commit(update)
        } else {
            update()
        }
    }
}

pub(crate) fn save_track_lyrics(
    track: &Value,
    candidate: LyricsCandidate,
    apply: impl FnOnce(&Value) -> Result<Value, String>,
) -> Result<Value, String> {
    if candidate.instrumental {
        return Err("Instrumental tracks have no lyrics to save".into());
    }
    let lyrics = if candidate.synced_lyrics.trim().is_empty() {
        &candidate.plain_lyrics
    } else {
        &candidate.synced_lyrics
    };
    let audio = writeback::local_audio_path(track)?;
    let path = audio.with_extension("lrc");
    let catalog_path = path.to_str().ok_or("Invalid lyrics sidecar path")?;
    writeback::stage_lyrics(&path, lyrics)?.commit(|| {
        apply(&json!({ "lyricsPath": catalog_path }))?;
        Ok(json!({ "lyricsPath": catalog_path, "bound": true }))
    })
}

fn profile_from_candidate(
    key: &str,
    candidate: ArtistCandidate,
    manual: bool,
) -> store::ArtistProfile {
    let now = store::now();
    let mut attributions = candidate.source.field_sources.clone();
    for (key, present) in [
        ("avatarUrl", !candidate.avatar_url.is_empty()),
        ("bannerUrl", !candidate.banner_url.is_empty()),
        ("bio", !candidate.bio.is_empty()),
    ] {
        if present {
            attributions.insert(key.into(), candidate.source.attribution(key));
        }
    }
    store::ArtistProfile {
        artist_key: key.into(),
        display_name: candidate.name,
        bio: candidate.bio,
        genres: candidate.genres,
        country: candidate.country,
        mbid: candidate.mbid,
        wikidata_id: candidate.wikidata_id,
        source_provider: Some(candidate.source.provider),
        source_url: candidate.source.source_url,
        is_manual_override: manual,
        updated_at: now,
        expires_at: if manual { i64::MAX } else { now + PROFILE_TTL },
        attributions,
        ..Default::default()
    }
}

fn track_patch(candidate: &TrackCandidate, cover: Option<&ScraperImage>) -> Value {
    let mut fields = serde_json::Map::new();
    for (key, value) in [
        ("title", candidate.title.as_str()),
        ("displayTitle", candidate.title.as_str()),
        ("artist", candidate.artist.as_str()),
        ("album", candidate.album.as_str()),
        ("albumArtist", candidate.album_artist.as_str()),
        ("isrc", candidate.isrc.as_str()),
    ] {
        if !value.trim().is_empty() {
            fields.insert(key.to_owned(), json!(value));
        }
    }
    if !candidate.artist.trim().is_empty() {
        fields.insert(
            "artists".into(),
            json!(crate::catalog_browse::artist_names([candidate
                .artist
                .as_str()])),
        );
    }
    for (key, value) in [
        ("year", candidate.year),
        ("trackNumber", candidate.track_number),
        ("discNumber", candidate.disc_number),
    ] {
        if let Some(value) = value.filter(|value| *value > 0) {
            fields.insert(key.into(), json!(value));
        }
    }
    if !candidate.genres.is_empty() {
        fields.insert("genre".into(), json!(candidate.genres.join("; ")));
    }
    if let Some(cover) = cover {
        fields.insert(
            "artwork".into(),
            json!(format!(
                "data:{};base64,{}",
                cover.format.mime(),
                STANDARD.encode(&cover.bytes)
            )),
        );
    }
    Value::Object(fields)
}

#[cfg(test)]
#[path = "scraper_service/tests.rs"]
mod tests;

pub mod commands;
