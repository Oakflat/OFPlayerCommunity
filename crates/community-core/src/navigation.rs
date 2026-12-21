use crate::{
    db_helpers::{
        elapsed_ms, load_json_from_connection, load_track_id_query, nonnegative_i64_to_u64,
        optional_number_as_f64, optional_number_as_u64, optional_text_field,
        required_boolean_field, required_text_field,
    },
    desktop_types::{
        CollectionTrackQueryRequest, NavigationQueryDiagnostics, NavigationQueryRequest,
        NavigationQueryResult,
    },
    diagnostics::{
        build_diagnostic_step_profile, build_process_resource_diagnostics, DiagnosticStepProfile,
        ProcessResourceSnapshot,
    },
    session_ops::{load_all_catalog_track_ids, SESSION_STATE_KEY},
    sorting::{
        query_tracks, QueryTrackRow, QueryTracksDiagnostics, QueryTracksRequest, QueryTracksResult,
        SortableTrack,
    },
};
use rusqlite::{params, Connection, OptionalExtension};
use serde_json::Value;
use std::{
    cell::RefCell,
    collections::{BTreeSet, HashMap, HashSet},
    time::Instant,
};

const PLAYLIST_COLLECTION_PREFIX: &str = "playlist:";
const VIEW_COLLECTION_PREFIX: &str = "view:";
const SYSTEM_PLAYLIST_ALL_TRACKS_KEY: &str = "all-tracks";
const SMART_VIEW_RECENT_IMPORTS: &str = "recent-imports";
const SMART_VIEW_RECENTLY_PLAYED: &str = "all-plays";
const SMART_VIEW_FAVORITES: &str = "all-favorites";
const SMART_VIEW_CURRENT_QUEUE: &str = "current-queue";
const SMART_VIEW_ALBUMS: &str = "albums";
const SMART_VIEW_ARTISTS: &str = "artists";

#[derive(Debug, Clone)]
struct LibraryHeader {
    id: String,
}

#[derive(Debug, Clone)]
struct PlaylistHeader {
    id: String,
    system_key: Option<String>,
}

#[derive(Debug, Clone, Default)]
struct SortableTrackLoadDiagnostics {
    payload_query_ms: u64,
    payload_deserialize_ms: u64,
    project_ms: u64,
    cache_used: bool,
    cache_build_ms: u64,
    cache_entries: usize,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum CollectionRefKind<'a> {
    Playlist(&'a str),
    View(&'a str),
    Invalid,
}

pub(crate) fn create_navigation_request_from_preferences(
    preferences: Option<&Value>,
) -> NavigationQueryRequest {
    NavigationQueryRequest {
        active_library: preferences.and_then(|value| optional_text_field(value, "activeLibrary")),
        active_collection_ref: preferences
            .and_then(|value| optional_text_field(value, "activeCollection")),
    }
}

pub(crate) fn resolve_navigation_summary_from_connection(
    connection: &Connection,
    request: &NavigationQueryRequest,
) -> Result<NavigationQueryResult, String> {
    let total_start = Instant::now();
    let process_start = crate::diagnostics::capture_process_resource_snapshot();
    let mut step_profiles = Vec::new();
    let libraries = load_library_headers(connection)?;

    if libraries.is_empty() {
        return Ok(NavigationQueryResult::default());
    }

    let library_counts_start = Instant::now();
    let library_counts_resource_start = crate::diagnostics::capture_process_resource_snapshot();
    let library_track_counts = load_library_track_counts(connection)?;
    let library_counts_ms = elapsed_ms(library_counts_start);
    let library_counts_resource_end = crate::diagnostics::capture_process_resource_snapshot();
    step_profiles.push(build_diagnostic_step_profile(
        "libraryCounts",
        library_counts_ms,
        library_counts_resource_start.as_ref(),
        library_counts_resource_end.as_ref(),
    ));
    let active_library = resolve_active_library_id(&libraries, request.active_library.as_deref());
    let Some(active_library_id) = active_library.clone() else {
        let process_end = crate::diagnostics::capture_process_resource_snapshot();
        return Ok(NavigationQueryResult {
            active_library,
            library_track_counts,
            diagnostics: NavigationQueryDiagnostics {
                library_counts_ms,
                total_ms: elapsed_ms(total_start),
                process: build_process_resource_diagnostics(
                    process_start.as_ref(),
                    process_end.as_ref(),
                ),
                step_profiles,
                ..NavigationQueryDiagnostics::default()
            },
            ..NavigationQueryResult::default()
        });
    };

    let collection_ids_start = Instant::now();
    let collection_ids_resource_start = crate::diagnostics::capture_process_resource_snapshot();
    let library_track_ids = load_library_track_ids_by_order(connection, &active_library_id)?;
    let library_track_id_set = library_track_ids.iter().cloned().collect::<HashSet<_>>();
    let recent_import_track_ids =
        load_library_track_ids_by_import_date(connection, &active_library_id)?;
    let favorite_track_ids = load_favorite_track_ids(connection, &active_library_id)?;
    let recent_history_track_count =
        load_recently_played_track_count(connection, &active_library_id)?;
    let queue_track_ids = load_current_queue_track_ids(connection)?;
    let (album_group_count, artist_group_count) =
        load_browse_group_counts(connection, &active_library_id)?;
    let playlists = load_playlist_headers_for_library(connection, &active_library_id)?;
    let collection_ids_ms = elapsed_ms(collection_ids_start);
    let collection_ids_resource_end = crate::diagnostics::capture_process_resource_snapshot();
    step_profiles.push(build_diagnostic_step_profile(
        "collectionIds",
        collection_ids_ms,
        collection_ids_resource_start.as_ref(),
        collection_ids_resource_end.as_ref(),
    ));

    let playlist_counts_start = Instant::now();
    let playlist_counts_resource_start = crate::diagnostics::capture_process_resource_snapshot();
    let mut playlist_track_counts = HashMap::new();

    for playlist in &playlists {
        let count = if playlist.system_key.as_deref() == Some(SYSTEM_PLAYLIST_ALL_TRACKS_KEY) {
            library_track_ids.len()
        } else {
            load_playlist_track_ids(connection, &playlist.id, &library_track_id_set)?.len()
        };

        playlist_track_counts.insert(playlist.id.clone(), count);
    }
    let playlist_counts_ms = elapsed_ms(playlist_counts_start);
    let playlist_counts_resource_end = crate::diagnostics::capture_process_resource_snapshot();
    step_profiles.push(build_diagnostic_step_profile(
        "playlistCounts",
        playlist_counts_ms,
        playlist_counts_resource_start.as_ref(),
        playlist_counts_resource_end.as_ref(),
    ));

    let smart_counts_start = Instant::now();
    let smart_counts_resource_start = crate::diagnostics::capture_process_resource_snapshot();
    let smart_collection_counts = HashMap::from([
        (
            String::from(SMART_VIEW_RECENT_IMPORTS),
            recent_import_track_ids.len(),
        ),
        (
            String::from(SMART_VIEW_RECENTLY_PLAYED),
            recent_history_track_count,
        ),
        (String::from(SMART_VIEW_FAVORITES), favorite_track_ids.len()),
        (
            String::from(SMART_VIEW_CURRENT_QUEUE),
            queue_track_ids.len(),
        ),
        (String::from(SMART_VIEW_ALBUMS), album_group_count),
        (String::from(SMART_VIEW_ARTISTS), artist_group_count),
    ]);
    let smart_counts_ms = elapsed_ms(smart_counts_start);
    let smart_counts_resource_end = crate::diagnostics::capture_process_resource_snapshot();
    step_profiles.push(build_diagnostic_step_profile(
        "smartCounts",
        smart_counts_ms,
        smart_counts_resource_start.as_ref(),
        smart_counts_resource_end.as_ref(),
    ));

    let default_collection_key = resolve_default_collection_key(&playlists);
    let active_collection_key = resolve_active_collection_key(
        request.active_collection_ref.as_deref(),
        &playlists,
        default_collection_key.as_deref(),
    );
    let process_end = crate::diagnostics::capture_process_resource_snapshot();
    Ok(NavigationQueryResult {
        active_library: Some(active_library_id),
        active_collection_key,
        library_track_counts,
        playlist_track_counts,
        smart_collection_counts,
        diagnostics: NavigationQueryDiagnostics {
            library_counts_ms,
            collection_ids_ms,
            playlist_counts_ms,
            smart_counts_ms,
            total_ms: elapsed_ms(total_start),
            process: build_process_resource_diagnostics(
                process_start.as_ref(),
                process_end.as_ref(),
            ),
            step_profiles,
            ..NavigationQueryDiagnostics::default()
        },
    })
}

fn resolve_active_library_id(
    libraries: &[LibraryHeader],
    preferred_library_id: Option<&str>,
) -> Option<String> {
    if let Some(preferred_library_id) = preferred_library_id {
        if libraries
            .iter()
            .any(|library| library.id == preferred_library_id)
        {
            return Some(String::from(preferred_library_id));
        }
    }

    libraries.first().map(|library| library.id.clone())
}

fn resolve_default_collection_key(playlists: &[PlaylistHeader]) -> Option<String> {
    playlists
        .iter()
        .find(|playlist| playlist.system_key.as_deref() == Some(SYSTEM_PLAYLIST_ALL_TRACKS_KEY))
        .map(|playlist| format!("{PLAYLIST_COLLECTION_PREFIX}{}", playlist.id))
        .or_else(|| {
            playlists
                .first()
                .map(|playlist| format!("{PLAYLIST_COLLECTION_PREFIX}{}", playlist.id))
        })
        .or_else(|| {
            Some(format!(
                "{VIEW_COLLECTION_PREFIX}{SMART_VIEW_RECENT_IMPORTS}"
            ))
        })
}

fn resolve_active_collection_key(
    preferred_collection_ref: Option<&str>,
    playlists: &[PlaylistHeader],
    default_collection_key: Option<&str>,
) -> Option<String> {
    match preferred_collection_ref.map(parse_collection_ref) {
        Some(CollectionRefKind::Playlist(playlist_id))
            if playlists.iter().any(|playlist| playlist.id == playlist_id) =>
        {
            Some(String::from(preferred_collection_ref.unwrap_or_default()))
        }
        Some(CollectionRefKind::View(view_key)) if is_known_smart_view_key(view_key) => {
            Some(String::from(preferred_collection_ref.unwrap_or_default()))
        }
        _ => default_collection_key.map(String::from),
    }
}

fn parse_collection_ref(collection_ref: &str) -> CollectionRefKind<'_> {
    if let Some(playlist_id) = collection_ref.strip_prefix(PLAYLIST_COLLECTION_PREFIX) {
        if !playlist_id.trim().is_empty() {
            return CollectionRefKind::Playlist(playlist_id);
        }
    }

    if let Some(view_key) = collection_ref.strip_prefix(VIEW_COLLECTION_PREFIX) {
        if !view_key.trim().is_empty() {
            return CollectionRefKind::View(view_key);
        }
    }

    CollectionRefKind::Invalid
}

fn is_known_smart_view_key(view_key: &str) -> bool {
    matches!(
        view_key,
        SMART_VIEW_RECENT_IMPORTS
            | SMART_VIEW_RECENTLY_PLAYED
            | SMART_VIEW_FAVORITES
            | SMART_VIEW_CURRENT_QUEUE
            | SMART_VIEW_ALBUMS
            | SMART_VIEW_ARTISTS
    )
}

include!("navigation/collection.rs");

include!("navigation/recently_played.rs");

include!("navigation/collections.rs");

include!("navigation/track_projection.rs");

include!("navigation/groups.rs");

#[cfg(test)]
mod tests;
