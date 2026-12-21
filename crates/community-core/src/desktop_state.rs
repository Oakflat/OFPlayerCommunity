use crate::{
    app_paths,
    artwork_store::resolve_stored_track_artwork,
    catalog_db::*,
    db_helpers::*,
    diagnostics::{
        build_diagnostic_step_profile, build_process_resource_diagnostics,
        capture_process_resource_snapshot,
    },
    navigation::{
        build_sortable_track_cache_from_records, create_navigation_request_from_preferences,
        load_sortable_track_cache_from_connection, query_collection_tracks_from_connection,
        resolve_navigation_summary_from_connection,
    },
    playback::{PlaybackSnapshot, PlaybackStatus},
    schema::initialize_schema,
    session_ops::{
        apply_session_playback_state, build_queue_from_catalog, load_all_catalog_track_ids,
        load_session_snapshot_from_connection, normalize_session_queue_track_ids,
        reset_session_playback_state, resolve_adjacent_session_track_id,
        save_session_snapshot_to_connection, touch_session_snapshot, SESSION_PLAYBACK_STATUS_IDLE,
        SESSION_PLAYBACK_STATUS_PAUSED, SESSION_PLAYBACK_STATUS_PLAYING, SESSION_STATE_KEY,
    },
    sorting::{QueryTracksResult, SortableTrack},
    storage, storage_maintenance,
};
use chrono::{DateTime, Duration, NaiveDate, Utc};
use rusqlite::{params, Connection, OptionalExtension, Transaction};
use serde_json::{json, Value};
use std::{
    cell::{Cell, RefCell},
    collections::{BTreeMap, HashMap, HashSet},
    path::{Path, PathBuf},
    time::Instant,
};

const DATABASE_FILE_NAME: &str = "ofplayer-desktop.sqlite3";
const PREFERENCES_STATE_KEY: &str = "preferences";
pub(crate) const REVISION_CATALOG_STATE_KEY: &str = "revision.catalog";
pub(crate) const REVISION_NAVIGATION_STATE_KEY: &str = "revision.navigation";
const REVISION_HISTORY_STATE_KEY: &str = "revision.history";
const REVISION_PREFERENCES_STATE_KEY: &str = "revision.preferences";
const REVISION_SESSION_STATE_KEY: &str = "revision.session";
const LEGACY_SNAPSHOT_CATALOG_STATE_KEY: &str = "snapshot.catalog";
const EXTERNAL_LIBRARY_CONNECTIONS_STATE_KEY: &str = "externalLibraries.connections";
const DELETED_IMPORT_PATHS_STATE_KEY: &str = "deletedImportPaths";
const DESKTOP_BOOTSTRAP_MANIFEST_VERSION: &str = "desktop-bootstrap-v1";
use crate::desktop_types::*;

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum TrackArtworkSnapshotMode {
    All,
    AlbumCovers,
    None,
}

#[derive(Default)]
pub struct DesktopStateStore {
    database_path: Option<PathBuf>,
    catalog_consistency_checked: Cell<bool>,
    track_query_cache: RefCell<Option<HashMap<String, SortableTrack>>>,
    browse_cache: RefCell<crate::browse_cache::BrowseCache>,
}

fn playback_status_key(status: PlaybackStatus) -> &'static str {
    match status {
        PlaybackStatus::Idle => SESSION_PLAYBACK_STATUS_IDLE,
        PlaybackStatus::Paused => SESSION_PLAYBACK_STATUS_PAUSED,
        PlaybackStatus::Playing => SESSION_PLAYBACK_STATUS_PLAYING,
    }
}

fn parse_track_artwork_snapshot_mode(value: Option<&str>) -> TrackArtworkSnapshotMode {
    match value.map(str::trim).map(str::to_ascii_lowercase).as_deref() {
        Some("none") => TrackArtworkSnapshotMode::None,
        Some("album-covers") => TrackArtworkSnapshotMode::AlbumCovers,
        _ => TrackArtworkSnapshotMode::All,
    }
}

fn apply_track_artwork_snapshot_mode(
    connection: &Connection,
    tracks: Vec<Value>,
    mode: TrackArtworkSnapshotMode,
) -> Result<Vec<Value>, String> {
    match mode {
        TrackArtworkSnapshotMode::All => tracks
            .into_iter()
            .map(|track| attach_track_artwork(connection, track))
            .collect(),
        TrackArtworkSnapshotMode::None => Ok(tracks.into_iter().map(strip_track_artwork).collect()),
        TrackArtworkSnapshotMode::AlbumCovers => {
            let mut retained_album_keys = HashSet::new();

            tracks
                .into_iter()
                .map(|track| {
                    if retained_album_keys.insert(track_album_artwork_key(&track)) {
                        attach_track_artwork(connection, track)
                    } else {
                        Ok(strip_track_artwork(track))
                    }
                })
                .collect()
        }
    }
}

fn track_album_artwork_key(track: &Value) -> String {
    let library = normalized_artwork_key_field(track, "libraryId")
        .unwrap_or_else(|| String::from("<unknown-library>"));
    let album = normalized_artwork_key_field(track, "album")
        .unwrap_or_else(|| String::from("<unknown-album>"));
    let artist = normalized_artwork_key_field(track, "albumArtist")
        .or_else(|| normalized_artwork_key_field(track, "artist"))
        .unwrap_or_else(|| String::from("<unknown-artist>"));

    format!("{library}\u{1f}{album}\u{1f}{artist}")
}

fn normalized_artwork_key_field(track: &Value, field: &str) -> Option<String> {
    optional_text_field(track, field).map(|value| value.to_ascii_lowercase())
}

fn strip_track_artwork(mut track: Value) -> Value {
    if let Some(track_object) = track.as_object_mut() {
        track_object.insert(String::from("artwork"), Value::String(String::new()));
    }

    track
}

impl DesktopStateStore {
    pub fn initialize(&mut self) -> Result<(), String> {
        if self.database_path.is_some() {
            return Ok(());
        }

        let data_dir = app_paths::state_dir()?;
        let database_path = data_dir.join(DATABASE_FILE_NAME);
        let connection = open_connection(&database_path)?;
        initialize_schema(&connection)?;
        clear_legacy_catalog_snapshot_cache(&connection)?;
        self.database_path = Some(database_path);
        self.catalog_consistency_checked.set(false);
        self.track_query_cache.borrow_mut().take();
        self.browse_cache.borrow_mut().clear();
        Ok(())
    }

    fn load_json(&self, key: &str) -> Result<Option<Value>, String> {
        let connection = self.connection()?;
        load_json_from_connection(&connection, key)
    }

    fn save_json(&self, key: &str, value: &Value) -> Result<(), String> {
        let connection = self.connection()?;
        save_json_to_connection(&connection, key, value)
    }

    fn load_bootstrap_manifest(
        &self,
        revisions: &DesktopStateRevisions,
    ) -> DesktopBootstrapManifest {
        DesktopBootstrapManifest {
            version: String::from(DESKTOP_BOOTSTRAP_MANIFEST_VERSION),
            generated_at: current_iso_timestamp(),
            revisions: revisions.clone(),
            catalog_consistency_checked: self.catalog_consistency_checked.get(),
            track_query_cache_ready: self.track_query_cache.borrow().is_some(),
        }
    }

    fn connection(&self) -> Result<Connection, String> {
        let path = self.database_path.as_ref().ok_or_else(|| {
            String::from("Desktop state database was accessed before initialization completed.")
        })?;

        open_connection(path)
    }

    /// A long-lived connection for background index work (image rendering) that
    /// must not run on the UI thread's short-lived per-call connections. WAL and a
    /// busy timeout are inherited from the standard open path.
    pub fn open_index_connection(
        &self,
    ) -> Result<std::sync::Arc<std::sync::Mutex<Connection>>, String> {
        Ok(std::sync::Arc::new(std::sync::Mutex::new(
            self.connection()?,
        )))
    }

    fn ensure_catalog_consistency_ready(
        &mut self,
        connection: &mut Connection,
    ) -> Result<(), String> {
        if self.catalog_consistency_checked.get() {
            return Ok(());
        }

        ensure_catalog_shell_consistency(connection)?;
        self.catalog_consistency_checked.set(true);
        Ok(())
    }

    fn invalidate_track_query_cache(&self) {
        self.track_query_cache.borrow_mut().take();
        self.browse_cache.borrow_mut().clear();
    }

    /// The import worker commits through a separate store. Drop only local
    /// projections; the worker already advanced the persisted revisions.
    pub(crate) fn invalidate_after_background_import(&self) {
        self.catalog_consistency_checked.set(false);
        self.invalidate_track_query_cache();
    }

    fn mark_catalog_structure_changed(&self) -> Result<(), String> {
        self.catalog_consistency_checked.set(false);
        self.invalidate_track_query_cache();
        self.bump_state_revisions(&[REVISION_CATALOG_STATE_KEY, REVISION_NAVIGATION_STATE_KEY])?;
        Ok(())
    }

    fn mark_history_changed(&self) -> Result<(), String> {
        self.bump_state_revisions(&[REVISION_HISTORY_STATE_KEY, REVISION_NAVIGATION_STATE_KEY])?;
        Ok(())
    }

    fn mark_preferences_changed(&self) -> Result<(), String> {
        self.bump_state_revisions(&[
            REVISION_PREFERENCES_STATE_KEY,
            REVISION_NAVIGATION_STATE_KEY,
        ])?;
        Ok(())
    }

    fn mark_session_changed(&self) -> Result<(), String> {
        self.bump_state_revisions(&[REVISION_SESSION_STATE_KEY, REVISION_NAVIGATION_STATE_KEY])?;
        Ok(())
    }

    fn bump_state_revisions(&self, keys: &[&str]) -> Result<(), String> {
        if keys.is_empty() {
            return Ok(());
        }

        let connection = self.connection()?;
        bump_state_revisions_in_connection(&connection, keys)
    }
}

fn load_state_revisions_from_connection(
    connection: &Connection,
) -> Result<DesktopStateRevisions, String> {
    Ok(DesktopStateRevisions {
        catalog: load_state_revision_from_connection(connection, REVISION_CATALOG_STATE_KEY)?,
        navigation: load_state_revision_from_connection(connection, REVISION_NAVIGATION_STATE_KEY)?,
        history: load_state_revision_from_connection(connection, REVISION_HISTORY_STATE_KEY)?,
        preferences: load_state_revision_from_connection(
            connection,
            REVISION_PREFERENCES_STATE_KEY,
        )?,
        session: load_state_revision_from_connection(connection, REVISION_SESSION_STATE_KEY)?,
    })
}

fn load_state_revision_from_connection(connection: &Connection, key: &str) -> Result<u64, String> {
    Ok(load_json_from_connection(connection, key)?
        .and_then(|value| value.as_u64())
        .unwrap_or(0))
}

fn clear_legacy_catalog_snapshot_cache(connection: &Connection) -> Result<(), String> {
    connection
        .execute(
            "DELETE FROM app_state WHERE key = ?1",
            [LEGACY_SNAPSHOT_CATALOG_STATE_KEY],
        )
        .map_err(|error| format!("Failed to clear legacy catalog snapshot cache: {error}"))?;
    Ok(())
}

pub(crate) fn bump_state_revisions_in_connection(
    connection: &Connection,
    keys: &[&str],
) -> Result<(), String> {
    let mut seen_keys = HashSet::new();

    for key in keys {
        if !seen_keys.insert(*key) {
            continue;
        }

        let next_revision = load_state_revision_from_connection(connection, key)? + 1;
        save_json_to_connection(connection, key, &Value::from(next_revision))?;
    }

    Ok(())
}

fn open_connection(path: &Path) -> Result<Connection, String> {
    let connection = Connection::open(path).map_err(|error| {
        format!(
            "Failed to open desktop state database '{}': {error}",
            path.display()
        )
    })?;

    connection
        .pragma_update(None, "journal_mode", "WAL")
        .map_err(|error| {
            format!("Failed to enable WAL mode for desktop state database: {error}")
        })?;
    // N1: the import worker opens a second connection on the same root; a busy
    // timeout keeps concurrent writes (playback session vs import commit) from
    // failing with SQLITE_BUSY instead of serializing briefly.
    connection
        .busy_timeout(std::time::Duration::from_millis(5_000))
        .map_err(|error| format!("Failed to set the desktop state busy timeout: {error}"))?;
    connection
        .pragma_update(None, "foreign_keys", "ON")
        .map_err(|error| {
            format!("Failed to enable foreign keys for desktop state database: {error}")
        })?;

    connection
        .execute_batch("PRAGMA temp_store=MEMORY; PRAGMA cache_size=-64000;")
        .map_err(|error| format!("Failed to configure desktop state SQLite: {error}"))?;
    let _ = connection.pragma_update(None, "mmap_size", 268_435_456);

    Ok(connection)
}

include!("desktop_state/preferences.rs");

include!("desktop_state/session_playback.rs");

include!("desktop_state/catalog.rs");

include!("desktop_state/import.rs");

include!("desktop_state/local_files.rs");

include!("desktop_state/library_management.rs");

include!("desktop_state/playlist_membership.rs");

include!("desktop_state/bootstrap.rs");

include!("desktop_state/listening_history.rs");

include!("desktop_state/listening_statistics.rs");

include!("desktop_state/listening_rankings.rs");

include!("desktop_state/history_storage.rs");

include!("desktop_state/import_paths.rs");

impl DesktopStateStore {
    pub fn frontend_load_json(&self, key: &str) -> Result<Option<Value>, String> {
        self.load_json(key)
    }
    pub fn frontend_save_json(&self, key: &str, value: &Value) -> Result<(), String> {
        self.save_json(key, value)
    }
    pub fn frontend_edit_queue(
        &self,
        action: crate::session_ops::QueueEdit,
        ids: &[String],
        expected: u64,
        anchor: Option<&str>,
    ) -> Result<(SessionStateSnapshot, Vec<String>), String> {
        let connection = self.connection()?;
        let mut session = self.load_session_snapshot()?;
        if session.queue_revision != expected || session.current_track_id.as_deref() != anchor {
            return Err("OFPLAYER_QUEUE_CHANGED".into());
        }
        let known = crate::session_ops::load_all_catalog_track_ids(&connection)?;
        if ids.iter().any(|id| !known.contains(id)) {
            return Err("Unknown queue track".into());
        }
        let edited = crate::session_ops::edit_queue(&mut session, action, ids);
        crate::session_ops::save_session_snapshot_to_connection(&connection, &mut session)?;
        self.mark_session_changed()?;
        Ok((session, edited))
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::{env, fs};
    use uuid::Uuid;

    fn temp_store(label: &str) -> (DesktopStateStore, PathBuf) {
        let root = env::temp_dir().join(format!("ofplayer-state-{label}-{}", Uuid::new_v4()));
        fs::create_dir_all(&root).expect("test state root should be created");
        let database_path = root.join("desktop-state.sqlite3");
        let connection = open_connection(&database_path).expect("test database should open");
        initialize_schema(&connection).expect("test schema should initialize");
        drop(connection);

        (
            DesktopStateStore {
                database_path: Some(database_path),
                catalog_consistency_checked: Cell::new(false),
                track_query_cache: RefCell::new(None),
                browse_cache: Default::default(),
            },
            root,
        )
    }

    fn cleanup(root: &Path) {
        let _ = fs::remove_dir_all(root);
    }

    fn prepared_indexed_track(id: &str, library_id: &str, source_path: &Path) -> Value {
        let file_name = source_path
            .file_name()
            .map(|name| name.to_string_lossy().to_string())
            .unwrap_or_else(|| String::from("track.mp3"));
        let title = source_path
            .file_stem()
            .map(|name| name.to_string_lossy().to_string())
            .unwrap_or_else(|| String::from("Track"));
        let source_path = source_path.to_string_lossy().to_string();

        json!({
            "id": id,
            "libraryId": library_id,
            "libraryOrder": 0,
            "isFavorite": false,
            "title": title,
            "artist": "",
            "albumArtist": "",
            "album": "",
            "genre": "",
            "year": 0,
            "trackNumber": 0,
            "trackTotal": 0,
            "discNumber": 0,
            "discTotal": 0,
            "composer": "",
            "lyricist": "",
            "comment": "",
            "displayTitle": title,
            "fileName": file_name,
            "fileSize": 1,
            "size": 1,
            "duration": 1.0,
            "format": "MP3",
            "bitrate": 0,
            "sampleRate": 0,
            "bitDepth": 0,
            "artwork": "",
            "mimeType": "audio/mpeg",
            "importedAt": "2026-01-01T00:00:00Z",
            "metadataVersion": 1,
            "source": {
                "kind": "native-file",
                "path": source_path,
                "originPath": source_path,
                "indexed": true
            }
        })
    }

    fn deleted_import_path_keys(store: &DesktopStateStore) -> HashSet<String> {
        let mut connection = store.connection().expect("test database should connect");
        let transaction = connection
            .transaction()
            .expect("test deleted import path transaction should open");
        let keys = load_deleted_import_path_keys(&transaction)
            .expect("deleted import path tombstones should load");

        transaction
            .commit()
            .expect("test deleted import path transaction should commit");
        keys
    }

    #[test]
    fn manual_import_filter_can_recover_deleted_source_tombstones() {
        let (store, root) = temp_store("manual-import-tombstone-recovery");
        let music_root = root.join("music");
        fs::create_dir_all(&music_root).expect("music root should be created");
        let source_path = music_root.join("silksong.flac");
        fs::write(&source_path, b"source").expect("source file should be writable");
        let source_path_text = source_path.to_string_lossy().to_string();

        let library = store
            .create_library(&LibraryCreateRequest {
                name: String::from("Library"),
            })
            .expect("library should be created")
            .library;
        let library_id = required_text_field(&library, "id", "test library").unwrap();

        store
            .import_library_prepared_tracks(&LibraryPreparedTrackImportRequest {
                library_id: library_id.clone(),
                tracks: vec![prepared_indexed_track(
                    "deleted-track",
                    &library_id,
                    &source_path,
                )],
            })
            .expect("indexed track should import");
        store
            .delete_track_from_library(&TrackDeleteRequest {
                track_id: String::from("deleted-track"),
            })
            .expect("track should delete from the library");

        let deleted_keys = deleted_import_path_keys(&store);
        assert!(deleted_keys.contains(&normalize_import_path(&source_path_text)));

        let candidate_file = LibraryImportFileInput {
            source_path: source_path_text.clone(),
            file_name: Some(String::from("silksong.flac")),
            original_path: None,
        };
        let automatic_candidates = store
            .filter_library_import_candidates(&LibraryImportCandidatesRequest {
                library_id: library_id.clone(),
                files: vec![candidate_file.clone()],
                respect_deleted_import_paths: Some(true),
            })
            .expect("automatic candidate filter should run");

        assert!(automatic_candidates.is_empty());

        let manual_candidates = store
            .filter_library_import_candidates(&LibraryImportCandidatesRequest {
                library_id: library_id.clone(),
                files: vec![candidate_file],
                respect_deleted_import_paths: Some(false),
            })
            .expect("manual candidate filter should run");

        assert_eq!(manual_candidates.len(), 1);
        assert_eq!(manual_candidates[0].source_path, source_path_text);

        let mut recovered_track =
            prepared_indexed_track("recovered-track", "unused-library-id", &source_path);
        recovered_track
            .as_object_mut()
            .expect("prepared track should be an object")
            .insert(
                String::from("artwork"),
                Value::String(String::from("https://example.test/recovered-cover.jpg")),
            );

        store
            .import_library_prepared_tracks(&LibraryPreparedTrackImportRequest {
                library_id,
                tracks: vec![recovered_track],
            })
            .expect("manual recovery import should persist");

        let cleared_keys = deleted_import_path_keys(&store);
        assert!(!cleared_keys.contains(&normalize_import_path(&source_path_text)));
        let recovered_track = store
            .get_track("recovered-track", true)
            .unwrap()
            .expect("recovered track should exist");
        assert_eq!(
            optional_text_field(&recovered_track, "artwork").as_deref(),
            Some("https://example.test/recovered-cover.jpg")
        );

        cleanup(&root);
    }

    #[test]
    fn local_index_invalidation_removes_deleted_sources_and_playlist_relations() {
        let (store, root) = temp_store("local-index-invalidation");
        let music_root = root.join("music");
        fs::create_dir_all(&music_root).expect("music root should be created");
        let present_path = music_root.join("present.mp3");
        let missing_path = music_root.join("missing.mp3");
        fs::write(&present_path, b"present").expect("present source should be writable");

        let library = store
            .create_library(&LibraryCreateRequest {
                name: String::from("Library"),
            })
            .expect("library should be created")
            .library;
        let library_id = required_text_field(&library, "id", "test library").unwrap();
        let playlist = store
            .create_playlist(&PlaylistCreateRequest {
                library_id: library_id.clone(),
                name: String::from("Pinned"),
            })
            .expect("playlist should be created");
        let playlist_id = required_text_field(&playlist, "id", "test playlist").unwrap();

        store
            .import_library_prepared_tracks(&LibraryPreparedTrackImportRequest {
                library_id: library_id.clone(),
                tracks: vec![
                    prepared_indexed_track("present-track", &library_id, &present_path),
                    prepared_indexed_track("missing-track", &library_id, &missing_path),
                ],
            })
            .expect("indexed tracks should import");
        store
            .add_track_to_playlist(&PlaylistTrackMutationRequest {
                playlist_id,
                track_id: String::from("missing-track"),
                index: None,
            })
            .expect("playlist relation should be created");

        let result = store
            .invalidate_missing_local_indexed_tracks(&LocalIndexInvalidationRequest {
                library_id: library_id.clone(),
                directories: vec![music_root.to_string_lossy().to_string()],
                discovered_paths: vec![present_path.to_string_lossy().to_string()],
            })
            .expect("missing indexed source should invalidate");

        assert_eq!(result.invalidated_track_ids, vec!["missing-track"]);
        assert_eq!(result.invalidated_relation_ids.len(), 1);
        assert_eq!(result.reordered_tracks.len(), 1);
        assert_eq!(
            required_text_field(&result.reordered_tracks[0], "id", "remaining track").unwrap(),
            "present-track"
        );
        assert!(store.get_track("missing-track", false).unwrap().is_none());
        assert!(store.get_track("present-track", false).unwrap().is_some());

        cleanup(&root);
    }

    #[test]
    fn album_artwork_snapshot_key_is_scoped_per_library() {
        let first_library_track = json!({
            "libraryId": "library-a",
            "album": "Shared Album",
            "albumArtist": "Shared Artist",
            "artist": "Track Artist"
        });
        let second_library_track = json!({
            "libraryId": "library-b",
            "album": "Shared Album",
            "albumArtist": "Shared Artist",
            "artist": "Track Artist"
        });

        assert_ne!(
            track_album_artwork_key(&first_library_track),
            track_album_artwork_key(&second_library_track)
        );
    }
}
