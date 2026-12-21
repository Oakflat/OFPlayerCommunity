pub use super::ScraperService;
use super::{self as scraper_service};
use crate::scraper_store as store;
use crate::{app_paths::existing_local_file as local_file, desktop_state::DesktopStateStore};
use music_scraper::{AlbumQuery, ArtistQuery, LyricsQuery, TrackQuery, PROVIDERS};
use serde::{de::DeserializeOwned, Serialize};
use serde_json::{json, Value};

pub fn dispatch(
    state: &DesktopStateStore,
    service: &mut scraper_service::ScraperService,
    command: &str,
    args: &Value,
) -> Result<Value, String> {
    if command == "scraper_list_providers" {
        return output(PROVIDERS);
    }
    let db = state.open_index_connection()?;
    let mut connection = db.lock().map_err(|_| "Scraper database unavailable")?;
    store::ensure_schema(&connection)?;
    let force = flag(args, "forceRefresh")?;
    match command {
        "scraper_get_config" => output(store::PublicScraperConfig::from(&store::config(
            &connection,
        )?)),
        "scraper_save_config" => output(store::save_config(
            &mut connection,
            input(
                args.get("config")
                    .or_else(|| args.get("patch"))
                    .unwrap_or(args),
            )?,
        )?),
        "scraper_clear_cache" => {
            let (entries, profiles) =
                store::clear_cache(&mut connection, flag(args, "clearArtistProfiles")?)?;
            Ok(json!({ "clearedEntries": entries, "clearedArtistProfiles": profiles }))
        }
        "scraper_get_artist_profiles_batch" => {
            let keys: Vec<String> = input(&args["artistKeys"])?;
            if keys.len() > 4096
                || keys
                    .iter()
                    .any(|key| key.trim().is_empty() || key.len() > 1024)
            {
                return Err("Invalid artist key batch".into());
            }
            output(store::profiles(&connection, &keys)?)
        }
        "scraper_fetch_artist" => {
            let query: ArtistQuery = input(query(args))?;
            require_text(&query.name)?;
            let key = artist_key(args, &query.name)?;
            output(service.fetch_artist(&connection, &key, query, force)?)
        }
        "scraper_apply_artist_profile" => {
            let candidate: Option<music_scraper::ArtistCandidate> = args
                .get("candidate")
                .filter(|value| !value.is_null())
                .map(input)
                .transpose()?;
            let name = args["name"]
                .as_str()
                .or_else(|| candidate.as_ref().map(|candidate| candidate.name.as_str()))
                .unwrap_or_default()
                .to_owned();
            let key = artist_key(args, &name)?;
            let name = if name.trim().is_empty() {
                key.as_str()
            } else {
                name.as_str()
            };
            let local = args["localAvatarPath"]
                .as_str()
                .filter(|path| !path.trim().is_empty())
                .map(local_file)
                .transpose()?;
            output(service.apply_artist_profile(
                &connection,
                &key,
                name,
                candidate,
                local.as_deref(),
            )?)
        }
        "scraper_clear_artist_profile" => Ok(
            json!({ "cleared": store::delete_profile(&connection, required(args, "artistKey")?)? }),
        ),
        "scraper_search_album" => {
            let query: AlbumQuery = input(query(args))?;
            require_text(&query.album)?;
            require_text(&query.artist)?;
            output(service.search_album(&connection, query, force)?)
        }
        "scraper_search_track" => {
            let query: TrackQuery = input(query(args))?;
            require_text(&query.title)?;
            require_text(&query.artist)?;
            output(service.search_track(&connection, query, force)?)
        }
        "scraper_search_lyrics" => {
            let query: LyricsQuery = input(query(args))?;
            require_text(&query.title)?;
            require_text(&query.artist)?;
            output(service.search_lyrics(&connection, query, force)?)
        }
        "scraper_apply_track_metadata" => {
            let track_id = required(args, "trackId")?;
            let track = state.get_track(track_id, false)?.ok_or("Track not found")?;
            let candidate = input(&args["candidate"])?;
            let cache_cover = args
                .get("cacheCover")
                .map_or(Ok(true), |_| flag(args, "cacheCover"))?;
            let write_to_file = flag(args, "writeToFile")?;
            if write_to_file {
                local_file(required(&track["source"], "path")?)?;
            }
            service.apply_track_metadata(
                &connection,
                &track,
                candidate,
                cache_cover,
                write_to_file,
                |patch| apply_track_patch(state, track_id, patch),
            )
        }
        "scraper_save_track_lyrics" => {
            let track_id = required(args, "trackId")?;
            let track = state.get_track(track_id, false)?.ok_or("Track not found")?;
            local_file(required(&track["source"], "path")?)?;
            scraper_service::save_track_lyrics(&track, input(&args["candidate"])?, |patch| {
                apply_track_patch(state, track_id, patch)
            })
        }
        _ => Err("unknown-command".into()),
    }
}

fn apply_track_patch(
    state: &DesktopStateStore,
    track_id: &str,
    patch: &Value,
) -> Result<Value, String> {
    state
        .update_track(track_id, patch)?
        .ok_or_else(|| "Track no longer exists".into())
}

fn input<T: DeserializeOwned>(value: &Value) -> Result<T, String> {
    if value.is_null() {
        return Err("Missing scraper command arguments".into());
    }
    serde_json::from_value(value.clone()).map_err(|_| "Invalid scraper command arguments".into())
}
fn output(value: impl Serialize) -> Result<Value, String> {
    serde_json::to_value(value).map_err(|_| "Could not encode scraper result".into())
}
fn query(args: &Value) -> &Value {
    args.get("query").unwrap_or(args)
}
fn flag(args: &Value, field: &str) -> Result<bool, String> {
    args.get(field)
        .filter(|value| !value.is_null())
        .map_or(Ok(false), |value| {
            value
                .as_bool()
                .ok_or_else(|| format!("{field} must be a boolean"))
        })
}
fn require_text(text: &str) -> Result<&str, String> {
    let text = text.trim();
    if text.is_empty() || text.len() > 1024 {
        return Err("Invalid scraper text parameter".into());
    }
    Ok(text)
}
fn required<'a>(args: &'a Value, field: &str) -> Result<&'a str, String> {
    args[field]
        .as_str()
        .ok_or_else(|| format!("{field} is required"))
        .and_then(require_text)
}
fn artist_key(args: &Value, name: &str) -> Result<String, String> {
    if args.get("artistKey").is_some() {
        return required(args, "artistKey").map(str::to_owned);
    }
    let name = crate::catalog_browse::text_key(require_text(name)?);
    if name.is_empty() {
        return Err("artistKey is required".into());
    }
    Ok(name)
}

pub fn handles(command: &str) -> bool {
    matches!(
        command,
        "scraper_list_providers"
            | "scraper_get_config"
            | "scraper_save_config"
            | "scraper_clear_cache"
            | "scraper_get_artist_profiles_batch"
            | "scraper_fetch_artist"
            | "scraper_apply_artist_profile"
            | "scraper_clear_artist_profile"
            | "scraper_search_album"
            | "scraper_search_track"
            | "scraper_search_lyrics"
            | "scraper_apply_track_metadata"
            | "scraper_save_track_lyrics"
    )
}
