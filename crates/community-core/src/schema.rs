use crate::{
    artwork_store::store_track_artwork,
    db_helpers::{
        current_unix_timestamp, deserialize_value, load_json_from_connection,
        optional_number_as_f64, optional_number_as_u64, optional_text_field, saturating_u64_to_i64,
        save_json_to_connection, serialize_value,
    },
};
use rusqlite::{params, Connection, OptionalExtension, Transaction, TransactionBehavior};
use serde_json::{Map, Value};
use std::{collections::HashSet, path::PathBuf};

const TRACK_PROJECTION_SCHEMA_STATE_KEY: &str = "schema.trackProjection";
const TRACK_PROJECTION_SCHEMA_VERSION: &str = "track-projection-v2";
const TRACK_QUERY_PROJECTION_SCHEMA_STATE_KEY: &str = "schema.trackQueryProjection";
const TRACK_QUERY_PROJECTION_SCHEMA_VERSION: &str = "track-query-projection-v3";
const TRACK_ARTWORK_SCHEMA_STATE_KEY: &str = "schema.trackArtwork";
const TRACK_ARTWORK_SCHEMA_VERSION: &str = "track-artwork-v2";
const ARTWORK_THUMBNAIL_INDEX_SCHEMA_STATE_KEY: &str = "schema.artworkThumbnailIndex";
const ARTWORK_THUMBNAIL_INDEX_SCHEMA_VERSION: &str = "artwork-thumbnail-index-v1";
const PLAYBACK_HISTORY_LATEST_SCHEMA_STATE_KEY: &str = "schema.playbackHistoryLatest";
const PLAYBACK_HISTORY_LATEST_SCHEMA_VERSION: &str = "playback-history-latest-v1";
const EXTERNAL_SOURCE_INDEX_SCHEMA_STATE_KEY: &str = "schema.externalSourceIndex";
const EXTERNAL_SOURCE_INDEX_SCHEMA_VERSION: &str = "external-source-index-v1";
const LOCAL_SOURCE_INDEX_SCHEMA_STATE_KEY: &str = "schema.localSourceIndex";
const LOCAL_SOURCE_INDEX_SCHEMA_VERSION: &str = "local-source-index-v1";

#[derive(Debug, Clone, Default)]
pub(crate) struct TrackProjection {
    pub(crate) artist: String,
    pub(crate) album_artist: String,
    pub(crate) album: String,
    pub(crate) genre: String,
    pub(crate) composer: String,
    pub(crate) lyricist: String,
    pub(crate) comment: String,
    pub(crate) duration: f64,
    pub(crate) file_size: i64,
    pub(crate) bitrate: i64,
    pub(crate) sample_rate: i64,
    pub(crate) bit_depth: i64,
}

pub(crate) fn initialize_schema(connection: &Connection) -> Result<(), String> {
    crate::file_tracking::backup_before_schema(connection)?;
    connection
        .execute_batch(
            "
            CREATE TABLE IF NOT EXISTS app_state (
              key TEXT PRIMARY KEY NOT NULL,
              value_json TEXT NOT NULL,
              updated_at INTEGER NOT NULL
            );

            CREATE TABLE IF NOT EXISTS libraries (
              id TEXT PRIMARY KEY NOT NULL,
              order_index INTEGER NOT NULL,
              created_at_text TEXT NOT NULL,
              payload_json TEXT NOT NULL,
              updated_at INTEGER NOT NULL
            );
            CREATE INDEX IF NOT EXISTS idx_libraries_order
              ON libraries(order_index, created_at_text, id);

            CREATE TABLE IF NOT EXISTS playlists (
              id TEXT PRIMARY KEY NOT NULL,
              library_id TEXT NOT NULL,
              order_index INTEGER NOT NULL,
              kind TEXT NOT NULL,
              system_key TEXT,
              created_at_text TEXT NOT NULL,
              payload_json TEXT NOT NULL,
              updated_at INTEGER NOT NULL
            );
            CREATE INDEX IF NOT EXISTS idx_playlists_library_order
              ON playlists(library_id, order_index, created_at_text, id);
            CREATE INDEX IF NOT EXISTS idx_playlists_library_kind
              ON playlists(library_id, kind);
            CREATE INDEX IF NOT EXISTS idx_playlists_system_key
              ON playlists(system_key);

            CREATE TABLE IF NOT EXISTS playlist_track_relations (
              id TEXT PRIMARY KEY NOT NULL,
              playlist_id TEXT NOT NULL,
              track_id TEXT NOT NULL,
              order_index INTEGER NOT NULL,
              added_at_text TEXT NOT NULL,
              payload_json TEXT NOT NULL,
              updated_at INTEGER NOT NULL
            );
            CREATE INDEX IF NOT EXISTS idx_playlist_track_relations_playlist_order
              ON playlist_track_relations(playlist_id, order_index, added_at_text, id);
            CREATE INDEX IF NOT EXISTS idx_playlist_track_relations_track
              ON playlist_track_relations(track_id);

            CREATE TABLE IF NOT EXISTS tracks (
              id TEXT PRIMARY KEY NOT NULL,
              library_id TEXT NOT NULL,
              library_order INTEGER NOT NULL,
              imported_at_text TEXT NOT NULL,
              is_favorite INTEGER NOT NULL,
              title TEXT NOT NULL,
              display_title TEXT NOT NULL,
              artist TEXT NOT NULL DEFAULT '',
              album_artist TEXT NOT NULL DEFAULT '',
              album TEXT NOT NULL DEFAULT '',
              genre TEXT NOT NULL DEFAULT '',
              composer TEXT NOT NULL DEFAULT '',
              lyricist TEXT NOT NULL DEFAULT '',
              comment TEXT NOT NULL DEFAULT '',
              file_name TEXT NOT NULL,
              format TEXT NOT NULL,
              duration REAL NOT NULL DEFAULT 0,
              file_size INTEGER NOT NULL DEFAULT 0,
              bitrate INTEGER NOT NULL DEFAULT 0,
              sample_rate INTEGER NOT NULL DEFAULT 0,
              bit_depth INTEGER NOT NULL DEFAULT 0,
              payload_json TEXT NOT NULL,
              updated_at INTEGER NOT NULL
            );
            CREATE INDEX IF NOT EXISTS idx_tracks_library_order
              ON tracks(library_id, library_order, imported_at_text, id);
            CREATE INDEX IF NOT EXISTS idx_tracks_imported_at
              ON tracks(imported_at_text, id);
            CREATE INDEX IF NOT EXISTS idx_tracks_library_imported_at
              ON tracks(library_id, imported_at_text DESC, id DESC);
            CREATE INDEX IF NOT EXISTS idx_tracks_favorite
              ON tracks(is_favorite, imported_at_text, id);
            CREATE INDEX IF NOT EXISTS idx_tracks_library_favorite
              ON tracks(library_id, is_favorite, library_order, imported_at_text, id);

            CREATE TABLE IF NOT EXISTS local_file_tracking (
              track_id TEXT PRIMARY KEY NOT NULL,
              source_path TEXT NOT NULL,
              byte_length INTEGER NOT NULL,
              modified_ns TEXT NOT NULL,
              sha256 TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS idx_local_file_tracking_content
              ON local_file_tracking(byte_length, sha256);
            CREATE TRIGGER IF NOT EXISTS delete_local_file_tracking
              AFTER DELETE ON tracks BEGIN
                DELETE FROM local_file_tracking WHERE track_id = OLD.id;
              END;

            CREATE TABLE IF NOT EXISTS track_artwork (
              track_id TEXT PRIMARY KEY NOT NULL,
              artwork_text TEXT NOT NULL,
              artwork_path TEXT NOT NULL DEFAULT '',
              mime_type TEXT NOT NULL DEFAULT '',
              content_hash TEXT NOT NULL DEFAULT '',
              byte_length INTEGER NOT NULL DEFAULT 0,
              updated_at INTEGER NOT NULL
            );

            -- One row per distinct cover image, not per track. Every track in an
            -- album points at the same content_hash, so the rendered thumbnail is
            -- derived once and reused for the whole album and every later session.
            CREATE TABLE IF NOT EXISTS artwork_thumbnail (
              content_hash TEXT PRIMARY KEY NOT NULL,
              artwork_path TEXT NOT NULL DEFAULT '',
              thumbnail_bytes BLOB,
              byte_length INTEGER NOT NULL DEFAULT 0,
              created_at INTEGER NOT NULL,
              updated_at INTEGER NOT NULL
            );

            CREATE TABLE IF NOT EXISTS playback_history (
              id TEXT PRIMARY KEY NOT NULL,
              track_id TEXT,
              recorded_at_text TEXT NOT NULL,
              payload_json TEXT NOT NULL,
              updated_at INTEGER NOT NULL
            );
            CREATE INDEX IF NOT EXISTS idx_playback_history_recorded_at
              ON playback_history(recorded_at_text DESC, id DESC);
            CREATE INDEX IF NOT EXISTS idx_playback_history_track_recorded_at
              ON playback_history(track_id, recorded_at_text DESC, id DESC);

            CREATE TABLE IF NOT EXISTS playback_history_latest (
              track_id TEXT PRIMARY KEY NOT NULL,
              latest_history_id TEXT NOT NULL,
              recorded_at_text TEXT NOT NULL,
              updated_at INTEGER NOT NULL
            );
            CREATE INDEX IF NOT EXISTS idx_playback_history_latest_recorded_at
              ON playback_history_latest(recorded_at_text DESC, latest_history_id DESC, track_id);
            ",
        )
        .map_err(|error| format!("Failed to initialize desktop state schema: {error}"))?;

    ensure_playback_history_latest_schema(connection)?;
    ensure_track_artwork_schema(connection)?;
    ensure_artwork_thumbnail_index_schema(connection)?;
    ensure_track_projection_schema(connection)?;
    connection
        .execute(
            "CREATE INDEX IF NOT EXISTS idx_tracks_local_content_size
           ON tracks(file_size,id)
           WHERE json_extract(payload_json,'$.source.kind')='native-file'
             AND json_extract(payload_json,'$.source.indexed')=1",
            [],
        )
        .map_err(|e| format!("Failed to create local content candidate index: {e}"))?;
    ensure_track_query_projection_schema(connection)?;
    crate::catalog_browse::initialize(connection)?;
    crate::browse_cache::initialize(connection)?;
    connection.execute_batch("CREATE INDEX IF NOT EXISTS idx_tracks_missing_artist_credits
        ON tracks(library_id) WHERE CASE WHEN json_valid(payload_json) THEN json_type(payload_json,'$.artists') IS NULL ELSE 0 END;")
        .map_err(|error| format!("Failed to initialize artist metadata candidate index: {error}"))?;
    ensure_external_source_index_schema(connection)?;
    ensure_local_source_index_schema(connection)
}

fn ensure_external_source_index_schema(connection: &Connection) -> Result<(), String> {
    let current_version =
        load_json_from_connection(connection, EXTERNAL_SOURCE_INDEX_SCHEMA_STATE_KEY)?
            .and_then(|value| value.as_str().map(String::from));

    if current_version.as_deref() == Some(EXTERNAL_SOURCE_INDEX_SCHEMA_VERSION) {
        return Ok(());
    }

    let payload_rows = {
        let mut statement = connection
            .prepare("SELECT id, payload_json FROM tracks")
            .map_err(|error| {
                format!("Failed to prepare external source index migration: {error}")
            })?;
        let rows = statement
            .query_map([], |row| {
                Ok((row.get::<_, String>(0)?, row.get::<_, String>(1)?))
            })
            .map_err(|error| format!("Failed to query external source index migration: {error}"))?;
        let mut payload_rows = Vec::new();

        for row in rows {
            payload_rows.push(row.map_err(|error| {
                format!("Failed to read external source index migration row: {error}")
            })?);
        }

        payload_rows
    };

    connection
        .execute_batch("BEGIN IMMEDIATE TRANSACTION")
        .map_err(|error| format!("Failed to begin external source index migration: {error}"))?;

    let migration_result = (|| {
        let mut statement = connection
            .prepare(
                "UPDATE tracks
                 SET payload_json = ?2,
                     updated_at = ?3
                 WHERE id = ?1",
            )
            .map_err(|error| format!("Failed to prepare external source index update: {error}"))?;
        let updated_at = current_unix_timestamp();

        for (track_id, payload_json) in payload_rows {
            let mut record = deserialize_value(&payload_json, "external source index migration")?;

            if !migrate_external_cache_source_to_index(&mut record) {
                continue;
            }

            let migrated_payload = serialize_value(&record, "external source index migration")?;
            statement
                .execute(params![track_id.as_str(), migrated_payload, updated_at])
                .map_err(|error| {
                    format!("Failed to migrate external source index '{track_id}': {error}")
                })?;
        }

        save_json_to_connection(
            connection,
            EXTERNAL_SOURCE_INDEX_SCHEMA_STATE_KEY,
            &Value::String(String::from(EXTERNAL_SOURCE_INDEX_SCHEMA_VERSION)),
        )
    })();

    if let Err(error) = migration_result {
        let _ = connection.execute_batch("ROLLBACK");
        return Err(error);
    }

    connection
        .execute_batch("COMMIT")
        .map_err(|error| format!("Failed to commit external source index migration: {error}"))?;

    Ok(())
}

fn migrate_external_cache_source_to_index(record: &mut Value) -> bool {
    let Some(source) = record.get_mut("source").and_then(Value::as_object_mut) else {
        return false;
    };

    if source_text(source, "kind") != "external-cache" {
        return false;
    }

    let provider = source_text(source, "provider");
    let remote_id = source_text(source, "remoteId");
    let origin_path = source_text(source, "originPath");
    let url = source_text(source, "url");
    let path = source_text(source, "path");
    let indexed_path = [
        origin_path.as_str(),
        url.as_str(),
        remote_id.as_str(),
        path.as_str(),
    ]
    .into_iter()
    .map(str::trim)
    .find(|value| !value.is_empty() && !looks_like_external_cache_path(value))
    .unwrap_or_default()
    .to_string();

    if indexed_path.is_empty() && remote_id.is_empty() {
        return false;
    }

    let indexed_kind = match provider.as_str() {
        "webdav" => "webdav",
        "subsonic" | "navidrome" => "subsonic",
        _ => "external-index",
    };

    source.insert(
        String::from("kind"),
        Value::String(String::from(indexed_kind)),
    );
    source.insert(String::from("path"), Value::String(indexed_path));
    source.insert(String::from("url"), Value::String(String::new()));
    source.insert(String::from("persistUrl"), Value::Bool(false));
    source.remove("transient");
    source.remove("deleteOnRelease");

    true
}

fn ensure_local_source_index_schema(connection: &Connection) -> Result<(), String> {
    let current_version =
        load_json_from_connection(connection, LOCAL_SOURCE_INDEX_SCHEMA_STATE_KEY)?
            .and_then(|value| value.as_str().map(String::from));

    if current_version.as_deref() == Some(LOCAL_SOURCE_INDEX_SCHEMA_VERSION) {
        return Ok(());
    }

    let payload_rows = {
        let mut statement = connection
            .prepare("SELECT id, payload_json FROM tracks")
            .map_err(|error| format!("Failed to prepare local source index migration: {error}"))?;
        let rows = statement
            .query_map([], |row| {
                Ok((row.get::<_, String>(0)?, row.get::<_, String>(1)?))
            })
            .map_err(|error| format!("Failed to query local source index migration: {error}"))?;
        let mut payload_rows = Vec::new();

        for row in rows {
            payload_rows.push(row.map_err(|error| {
                format!("Failed to read local source index migration row: {error}")
            })?);
        }

        payload_rows
    };

    connection
        .execute_batch("BEGIN IMMEDIATE TRANSACTION")
        .map_err(|error| format!("Failed to begin local source index migration: {error}"))?;

    let migration_result = (|| {
        let mut statement = connection
            .prepare(
                "UPDATE tracks
                 SET payload_json = ?2,
                     updated_at = ?3
                 WHERE id = ?1",
            )
            .map_err(|error| format!("Failed to prepare local source index update: {error}"))?;
        let updated_at = current_unix_timestamp();

        for (track_id, payload_json) in payload_rows {
            let mut record = deserialize_value(&payload_json, "local source index migration")?;

            if !migrate_local_native_source_to_index(&mut record) {
                continue;
            }

            let migrated_payload = serialize_value(&record, "local source index migration")?;
            statement
                .execute(params![track_id.as_str(), migrated_payload, updated_at])
                .map_err(|error| {
                    format!("Failed to migrate local source index '{track_id}': {error}")
                })?;
        }

        save_json_to_connection(
            connection,
            LOCAL_SOURCE_INDEX_SCHEMA_STATE_KEY,
            &Value::String(String::from(LOCAL_SOURCE_INDEX_SCHEMA_VERSION)),
        )
    })();

    if let Err(error) = migration_result {
        let _ = connection.execute_batch("ROLLBACK");
        return Err(error);
    }

    connection
        .execute_batch("COMMIT")
        .map_err(|error| format!("Failed to commit local source index migration: {error}"))?;

    Ok(())
}

fn migrate_local_native_source_to_index(record: &mut Value) -> bool {
    let Some(source) = record.get_mut("source").and_then(Value::as_object_mut) else {
        return false;
    };

    if source_text(source, "kind") != "native-file" {
        return false;
    }

    let path = source_text(source, "path");
    let origin_path = source_text(source, "originPath");

    if origin_path.is_empty()
        || normalize_path_text(&origin_path) == normalize_path_text(&path)
        || !PathBuf::from(&origin_path).is_file()
    {
        if !path.is_empty() && PathBuf::from(&path).is_file() {
            source.insert(String::from("indexed"), Value::Bool(true));
            return true;
        }

        return false;
    }

    source.insert(String::from("path"), Value::String(origin_path.clone()));
    source.insert(String::from("originPath"), Value::String(origin_path));
    source.insert(String::from("indexed"), Value::Bool(true));

    true
}

fn source_text(source: &Map<String, Value>, field: &str) -> String {
    source
        .get(field)
        .and_then(Value::as_str)
        .map(str::trim)
        .filter(|value| !value.is_empty())
        .unwrap_or_default()
        .to_string()
}

fn normalize_path_text(value: &str) -> String {
    value.trim().replace('/', "\\").to_ascii_lowercase()
}

fn looks_like_external_cache_path(value: &str) -> bool {
    let normalized = value.replace('\\', "/").to_ascii_lowercase();

    normalized.contains("/cache/external-sources/")
        || normalized.contains("/ofplayer/cache/external-sources/")
        || normalized.contains("/ofplayer/cache/external-transient/")
}

fn ensure_track_artwork_schema(connection: &Connection) -> Result<(), String> {
    connection
        .execute_batch(
            "
            CREATE TABLE IF NOT EXISTS track_artwork (
              track_id TEXT PRIMARY KEY NOT NULL,
              artwork_text TEXT NOT NULL,
              artwork_path TEXT NOT NULL DEFAULT '',
              mime_type TEXT NOT NULL DEFAULT '',
              content_hash TEXT NOT NULL DEFAULT '',
              byte_length INTEGER NOT NULL DEFAULT 0,
              updated_at INTEGER NOT NULL
            );

            DROP TRIGGER IF EXISTS trg_tracks_artwork_delete;
            CREATE TRIGGER trg_tracks_artwork_delete
            AFTER DELETE ON tracks
            BEGIN
              DELETE FROM track_artwork WHERE track_id = OLD.id;
            END;
            ",
        )
        .map_err(|error| format!("Failed to initialize desktop track artwork schema: {error}"))?;
    ensure_track_artwork_columns(connection)?;

    let current_version = load_json_from_connection(connection, TRACK_ARTWORK_SCHEMA_STATE_KEY)?
        .and_then(|value| value.as_str().map(String::from));

    if current_version.as_deref() == Some(TRACK_ARTWORK_SCHEMA_VERSION) {
        return Ok(());
    }

    split_track_artwork_from_payloads(connection)?;
    move_track_artwork_text_to_assets(connection)?;
    save_json_to_connection(
        connection,
        TRACK_ARTWORK_SCHEMA_STATE_KEY,
        &Value::String(String::from(TRACK_ARTWORK_SCHEMA_VERSION)),
    )
}

fn ensure_track_artwork_columns(connection: &Connection) -> Result<(), String> {
    let existing_columns = load_table_column_names(connection, "track_artwork")?;

    for (column_name, column_definition) in [
        ("artwork_path", "TEXT NOT NULL DEFAULT ''"),
        ("mime_type", "TEXT NOT NULL DEFAULT ''"),
        ("content_hash", "TEXT NOT NULL DEFAULT ''"),
    ] {
        if existing_columns.contains(column_name) {
            continue;
        }

        let statement =
            format!("ALTER TABLE track_artwork ADD COLUMN {column_name} {column_definition}");
        connection
            .execute(&statement, [])
            .map_err(|error| format!("Failed to add track_artwork.{column_name}: {error}"))?;
    }

    connection
        .execute(
            "CREATE INDEX IF NOT EXISTS idx_track_artwork_content_hash
              ON track_artwork(content_hash)",
            [],
        )
        .map_err(|error| {
            format!("Failed to create desktop track artwork content hash index: {error}")
        })?;

    Ok(())
}

fn split_track_artwork_from_payloads(connection: &Connection) -> Result<(), String> {
    let payload_rows = {
        let mut statement = connection
            .prepare("SELECT id, payload_json FROM tracks")
            .map_err(|error| {
                format!("Failed to prepare desktop track artwork migration: {error}")
            })?;
        let rows = statement
            .query_map([], |row| {
                Ok((row.get::<_, String>(0)?, row.get::<_, String>(1)?))
            })
            .map_err(|error| format!("Failed to query desktop track artwork migration: {error}"))?;
        let mut payload_rows = Vec::new();

        for row in rows {
            payload_rows.push(row.map_err(|error| {
                format!("Failed to read desktop track artwork migration row: {error}")
            })?);
        }

        payload_rows
    };

    if payload_rows.is_empty() {
        return Ok(());
    }

    connection
        .execute_batch("BEGIN IMMEDIATE TRANSACTION")
        .map_err(|error| format!("Failed to begin desktop track artwork migration: {error}"))?;

    // Artwork moves into the shared per-image index before the transaction opens,
    // because rendering a thumbnail reads the asset file. Re-importing an album
    // therefore re-derives its thumbnail at most once.
    let mut extracted_artwork = Vec::with_capacity(payload_rows.len());

    for (track_id, payload_json) in payload_rows {
        let mut record = deserialize_value(&payload_json, "desktop track artwork migration")?;
        let artwork = optional_text_field(&record, "artwork")
            .map(|value| value.trim().to_string())
            .unwrap_or_default();

        if artwork.is_empty() {
            continue;
        }

        if let Some(record_object) = record.as_object_mut() {
            record_object.insert(String::from("artwork"), Value::String(String::new()));
        }

        let stored_artwork = store_track_artwork(connection, &artwork)?;
        let stripped_payload = serialize_value(&record, "desktop track artwork migration")?;
        extracted_artwork.push((track_id, stored_artwork, stripped_payload));
    }

    let migration_result = (|| {
        let mut update_track = connection
            .prepare(
                "UPDATE tracks
                 SET payload_json = ?2,
                     updated_at = ?3
                 WHERE id = ?1",
            )
            .map_err(|error| {
                format!("Failed to prepare desktop track artwork payload update: {error}")
            })?;
        let mut upsert_artwork = connection
            .prepare(
                "INSERT INTO track_artwork
                   (track_id, artwork_text, artwork_path, mime_type, content_hash, byte_length, updated_at)
                 VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7)
                 ON CONFLICT(track_id) DO UPDATE SET
                   artwork_text = excluded.artwork_text,
                   artwork_path = excluded.artwork_path,
                   mime_type = excluded.mime_type,
                   content_hash = excluded.content_hash,
                   byte_length = excluded.byte_length,
                   updated_at = excluded.updated_at",
            )
            .map_err(|error| format!("Failed to prepare desktop track artwork upsert: {error}"))?;

        for (track_id, stored_artwork, stripped_payload) in extracted_artwork {
            let Some(stored_artwork) = stored_artwork else {
                continue;
            };
            let updated_at = current_unix_timestamp();

            upsert_artwork
                .execute(params![
                    track_id.as_str(),
                    stored_artwork.artwork_text,
                    stored_artwork.artwork_path,
                    stored_artwork.mime_type,
                    stored_artwork.content_hash,
                    stored_artwork.byte_length,
                    updated_at,
                ])
                .map_err(|error| {
                    format!("Failed to migrate desktop track artwork '{track_id}': {error}")
                })?;
            update_track
                .execute(params![track_id.as_str(), stripped_payload, updated_at])
                .map_err(|error| {
                    format!("Failed to strip desktop track payload artwork '{track_id}': {error}")
                })?;
        }

        Ok(())
    })();

    if let Err(error) = migration_result {
        let _ = connection.execute_batch("ROLLBACK");
        return Err(error);
    }

    connection
        .execute_batch("COMMIT")
        .map_err(|error| format!("Failed to commit desktop track artwork migration: {error}"))?;

    Ok(())
}

fn move_track_artwork_text_to_assets(connection: &Connection) -> Result<(), String> {
    let artwork_rows = {
        let mut statement = connection
            .prepare(
                "SELECT track_id, artwork_text
                 FROM track_artwork
                 WHERE trim(artwork_text) <> ''
                   AND (artwork_path IS NULL OR trim(artwork_path) = '')",
            )
            .map_err(|error| {
                format!("Failed to prepare desktop track artwork asset migration: {error}")
            })?;
        let rows = statement
            .query_map([], |row| {
                Ok((row.get::<_, String>(0)?, row.get::<_, String>(1)?))
            })
            .map_err(|error| {
                format!("Failed to query desktop track artwork asset migration: {error}")
            })?;
        let mut artwork_rows = Vec::new();

        for row in rows {
            artwork_rows.push(row.map_err(|error| {
                format!("Failed to read desktop track artwork asset migration row: {error}")
            })?);
        }

        artwork_rows
    };

    if artwork_rows.is_empty() {
        return Ok(());
    }

    // Assets are written and indexed before the transaction opens; the thumbnail
    // derivation reads the asset file, which must not happen under a write lock.
    let mut moved_artwork = Vec::with_capacity(artwork_rows.len());

    for (track_id, artwork) in artwork_rows {
        let Some(stored_artwork) = store_track_artwork(connection, &artwork)? else {
            continue;
        };

        if stored_artwork.artwork_path.is_empty() {
            continue;
        }

        moved_artwork.push((track_id, stored_artwork));
    }

    if moved_artwork.is_empty() {
        return Ok(());
    }

    connection
        .execute_batch("BEGIN IMMEDIATE TRANSACTION")
        .map_err(|error| {
            format!("Failed to begin desktop track artwork asset migration: {error}")
        })?;

    let mut migrated_count = 0usize;
    let migration_result = (|| {
        let mut update_artwork = connection
            .prepare(
                "UPDATE track_artwork
                 SET artwork_text = ?2,
                     artwork_path = ?3,
                     mime_type = ?4,
                     content_hash = ?5,
                     byte_length = ?6,
                     updated_at = ?7
                 WHERE track_id = ?1",
            )
            .map_err(|error| {
                format!("Failed to prepare desktop track artwork asset update: {error}")
            })?;

        for (track_id, stored_artwork) in moved_artwork {
            update_artwork
                .execute(params![
                    track_id.as_str(),
                    stored_artwork.artwork_text,
                    stored_artwork.artwork_path,
                    stored_artwork.mime_type,
                    stored_artwork.content_hash,
                    stored_artwork.byte_length,
                    current_unix_timestamp(),
                ])
                .map_err(|error| {
                    format!("Failed to migrate desktop track artwork asset '{track_id}': {error}")
                })?;
            migrated_count += 1;
        }

        Ok(())
    })();

    if let Err(error) = migration_result {
        let _ = connection.execute_batch("ROLLBACK");
        return Err(error);
    }

    connection.execute_batch("COMMIT").map_err(|error| {
        format!("Failed to commit desktop track artwork asset migration: {error}")
    })?;

    if migrated_count > 0 {
        compact_database_after_artwork_asset_migration(connection)?;
    }

    Ok(())
}

fn compact_database_after_artwork_asset_migration(connection: &Connection) -> Result<(), String> {
    connection
        .execute_batch("PRAGMA wal_checkpoint(TRUNCATE); VACUUM; PRAGMA wal_checkpoint(TRUNCATE);")
        .map_err(|error| {
            format!("Failed to compact desktop database after artwork asset migration: {error}")
        })
}

/// Registers every distinct cover image already present in the catalog. The
/// rendered bytes stay NULL until the image is actually requested, so opening a
/// large library does not decode every album cover up front. A NULL value means
/// "derive on first use"; the row itself is what makes that derivation happen
/// once rather than once per track.
fn ensure_artwork_thumbnail_index_schema(connection: &Connection) -> Result<(), String> {
    let current_version =
        load_json_from_connection(connection, ARTWORK_THUMBNAIL_INDEX_SCHEMA_STATE_KEY)?
            .and_then(|value| value.as_str().map(String::from));

    if current_version.as_deref() == Some(ARTWORK_THUMBNAIL_INDEX_SCHEMA_VERSION) {
        return Ok(());
    }

    let registered = register_indexed_artwork_images(connection)?;
    save_json_to_connection(
        connection,
        ARTWORK_THUMBNAIL_INDEX_SCHEMA_STATE_KEY,
        &Value::String(String::from(ARTWORK_THUMBNAIL_INDEX_SCHEMA_VERSION)),
    )?;

    if registered > 0 {
        eprintln!("artwork-thumbnail-index registered={registered}");
    }

    Ok(())
}

fn register_indexed_artwork_images(connection: &Connection) -> Result<usize, String> {
    let rows = {
        let mut statement = connection
            .prepare(
                "SELECT artwork.content_hash,
                        COALESCE(artwork.artwork_path, ''),
                        COALESCE(artwork.byte_length, 0),
                        artwork.updated_at
                   FROM track_artwork artwork
                   LEFT JOIN artwork_thumbnail thumbnail
                     ON thumbnail.content_hash = artwork.content_hash
                  WHERE trim(artwork.content_hash) <> ''
                    AND thumbnail.content_hash IS NULL
                  GROUP BY artwork.content_hash",
            )
            .map_err(|error| {
                format!("Failed to prepare the desktop artwork thumbnail index: {error}")
            })?;
        let mapped = statement
            .query_map([], |row| {
                Ok((
                    row.get::<_, String>(0)?,
                    row.get::<_, String>(1)?,
                    row.get::<_, i64>(2)?,
                    row.get::<_, i64>(3)?,
                ))
            })
            .map_err(|error| {
                format!("Failed to query the desktop artwork thumbnail index: {error}")
            })?;
        let mut rows = Vec::new();

        for row in mapped {
            rows.push(row.map_err(|error| {
                format!("Failed to read a desktop artwork thumbnail index row: {error}")
            })?);
        }

        rows
    };

    if rows.is_empty() {
        return Ok(0);
    }

    connection
        .execute_batch("BEGIN IMMEDIATE TRANSACTION")
        .map_err(|error| {
            format!("Failed to begin the desktop artwork thumbnail index migration: {error}")
        })?;

    let mut registered = 0usize;
    let migration_result = (|| {
        let mut statement = connection
            .prepare(
                "INSERT INTO artwork_thumbnail
                   (content_hash, artwork_path, thumbnail_bytes, byte_length, created_at, updated_at)
                 VALUES (?1, ?2, NULL, ?3, ?4, ?4)
                 ON CONFLICT(content_hash) DO NOTHING",
            )
            .map_err(|error| {
                format!("Failed to prepare the desktop artwork thumbnail registration: {error}")
            })?;

        for (content_hash, artwork_path, byte_length, updated_at) in rows {
            registered += statement
                .execute(params![content_hash, artwork_path, byte_length, updated_at])
                .map_err(|error| {
                    format!("Failed to register desktop artwork '{content_hash}': {error}")
                })?;
        }

        Ok(())
    })();

    if let Err(error) = migration_result {
        let _ = connection.execute_batch("ROLLBACK");
        return Err(error);
    }

    connection.execute_batch("COMMIT").map_err(|error| {
        format!("Failed to commit the desktop artwork thumbnail index migration: {error}")
    })?;

    Ok(registered)
}

fn ensure_playback_history_latest_schema(connection: &Connection) -> Result<(), String> {
    let current_version =
        load_json_from_connection(connection, PLAYBACK_HISTORY_LATEST_SCHEMA_STATE_KEY)?
            .and_then(|value| value.as_str().map(String::from));

    if current_version.as_deref() == Some(PLAYBACK_HISTORY_LATEST_SCHEMA_VERSION) {
        return Ok(());
    }

    // The projection rebuild and its schema marker must land together or not at all.
    // Everything below runs inside one transaction that commits only after the marker
    // write: dropping the guard rolls the DELETE/INSERT back to the exact previous
    // projection and marker, and leaves the connection usable for an immediate retry.
    // Production initializes on a fresh connection outside any caller transaction, so a
    // plain BEGIN is sufficient; if a caller transaction is already open this fails
    // before touching any data and that outer transaction stays usable.
    let transaction = connection.unchecked_transaction().map_err(|error| {
        format!("Failed to begin desktop playback history latest schema transaction: {error}")
    })?;

    let rebuild_result = (|| {
        transaction
            .execute("DELETE FROM playback_history_latest", [])
            .map_err(|error| {
                format!("Failed to clear desktop playback history latest projection: {error}")
            })?;
        transaction
            .execute(
                "INSERT OR REPLACE INTO playback_history_latest
                   (track_id, latest_history_id, recorded_at_text, updated_at)
                 SELECT history.track_id,
                        history.id,
                        history.recorded_at_text,
                        history.updated_at
                 FROM playback_history history
                 INNER JOIN (
                   SELECT track_id,
                          MAX(recorded_at_text || char(31) || id) AS latest_key
                   FROM playback_history
                   WHERE track_id IS NOT NULL
                     AND trim(track_id) <> ''
                     AND COALESCE(json_extract(payload_json, '$.type'), 'played') = 'played'
                   GROUP BY track_id
                 ) latest
                   ON latest.track_id = history.track_id
                  AND latest.latest_key = history.recorded_at_text || char(31) || history.id",
                [],
            )
            .map_err(|error| {
                format!("Failed to rebuild desktop playback history latest projection: {error}")
            })?;

        save_json_to_connection(
            &transaction,
            PLAYBACK_HISTORY_LATEST_SCHEMA_STATE_KEY,
            &Value::from(PLAYBACK_HISTORY_LATEST_SCHEMA_VERSION),
        )
    })();

    if let Err(error) = rebuild_result {
        drop(transaction);
        return Err(error);
    }

    transaction.commit().map_err(|error| {
        format!("Failed to commit desktop playback history latest schema migration: {error}")
    })
}

pub(crate) fn build_track_projection(record: &Value) -> TrackProjection {
    TrackProjection {
        artist: optional_text_field(record, "artist").unwrap_or_default(),
        album_artist: optional_text_field(record, "albumArtist").unwrap_or_default(),
        album: optional_text_field(record, "album").unwrap_or_default(),
        genre: optional_text_field(record, "genre").unwrap_or_default(),
        composer: optional_text_field(record, "composer").unwrap_or_default(),
        lyricist: optional_text_field(record, "lyricist").unwrap_or_default(),
        comment: optional_text_field(record, "comment").unwrap_or_default(),
        duration: optional_number_as_f64(record, "duration").unwrap_or_default(),
        file_size: optional_number_as_u64(record, "fileSize")
            .or_else(|| optional_number_as_u64(record, "size"))
            .map(saturating_u64_to_i64)
            .unwrap_or_default(),
        bitrate: optional_number_as_u64(record, "bitrate")
            .map(saturating_u64_to_i64)
            .unwrap_or_default(),
        sample_rate: optional_number_as_u64(record, "sampleRate")
            .map(saturating_u64_to_i64)
            .unwrap_or_default(),
        bit_depth: optional_number_as_u64(record, "bitDepth")
            .map(saturating_u64_to_i64)
            .unwrap_or_default(),
    }
}

fn ensure_track_projection_schema(connection: &Connection) -> Result<(), String> {
    let existing_columns = load_table_column_names(connection, "tracks")?;
    let mut added_projection_column = false;

    for (column_name, column_definition) in [
        ("artist", "TEXT NOT NULL DEFAULT ''"),
        ("album_artist", "TEXT NOT NULL DEFAULT ''"),
        ("album", "TEXT NOT NULL DEFAULT ''"),
        ("genre", "TEXT NOT NULL DEFAULT ''"),
        ("composer", "TEXT NOT NULL DEFAULT ''"),
        ("lyricist", "TEXT NOT NULL DEFAULT ''"),
        ("comment", "TEXT NOT NULL DEFAULT ''"),
        ("duration", "REAL NOT NULL DEFAULT 0"),
        ("file_size", "INTEGER NOT NULL DEFAULT 0"),
        ("bitrate", "INTEGER NOT NULL DEFAULT 0"),
        ("sample_rate", "INTEGER NOT NULL DEFAULT 0"),
        ("bit_depth", "INTEGER NOT NULL DEFAULT 0"),
    ] {
        if existing_columns.contains(column_name) {
            continue;
        }

        let statement = format!("ALTER TABLE tracks ADD COLUMN {column_name} {column_definition}");
        connection
            .execute(&statement, [])
            .map_err(|error| format!("Failed to add tracks.{column_name}: {error}"))?;
        added_projection_column = true;
    }

    let projection_schema_version =
        load_json_from_connection(connection, TRACK_PROJECTION_SCHEMA_STATE_KEY)?
            .and_then(|value| value.as_str().map(String::from));

    if added_projection_column
        || projection_schema_version.as_deref() != Some(TRACK_PROJECTION_SCHEMA_VERSION)
    {
        backfill_track_projection_columns(connection)?;
    }

    connection
        .execute(
            "CREATE INDEX IF NOT EXISTS idx_tracks_library_album_group
               ON tracks(library_id, album, album_artist, artist)",
            [],
        )
        .map_err(|error| format!("Failed to create idx_tracks_library_album_group: {error}"))?;

    connection
        .execute(
            "CREATE INDEX IF NOT EXISTS idx_tracks_library_artist_group
               ON tracks(library_id, artist, album_artist)",
            [],
        )
        .map_err(|error| format!("Failed to create idx_tracks_library_artist_group: {error}"))?;

    Ok(())
}

fn ensure_track_query_projection_schema(connection: &Connection) -> Result<(), String> {
    connection
        .execute_batch(
            "
            CREATE TABLE IF NOT EXISTS track_query_projection (
              id TEXT PRIMARY KEY NOT NULL,
              library_id TEXT NOT NULL,
              display_title TEXT NOT NULL,
              title TEXT NOT NULL,
              artist TEXT NOT NULL,
              album_artist TEXT NOT NULL,
              album TEXT NOT NULL,
              genre TEXT NOT NULL,
              composer TEXT NOT NULL,
              lyricist TEXT NOT NULL,
              comment TEXT NOT NULL,
              file_name TEXT NOT NULL,
              format TEXT NOT NULL,
              duration REAL NOT NULL,
              file_size INTEGER NOT NULL,
              bitrate INTEGER NOT NULL,
              sample_rate INTEGER NOT NULL,
              bit_depth INTEGER NOT NULL,
              is_favorite INTEGER NOT NULL
            ) WITHOUT ROWID;
            ",
        )
        .map_err(|error| format!("Failed to initialize desktop track query projection: {error}"))?;
    ensure_track_query_projection_triggers(connection)?;

    let projection_schema_version =
        load_json_from_connection(connection, TRACK_QUERY_PROJECTION_SCHEMA_STATE_KEY)?
            .and_then(|value| value.as_str().map(String::from));
    let track_count = count_rows(connection, "tracks")?;
    let projection_count = count_rows(connection, "track_query_projection")?;

    if projection_schema_version.as_deref() != Some(TRACK_QUERY_PROJECTION_SCHEMA_VERSION)
        || projection_count != track_count
    {
        // The rebuild and its version marker land in one RAII transaction, so a failure
        // anywhere in the sequence (including the marker write) rolls the DELETE/INSERT back
        // instead of publishing a projection without its matching version marker.
        rebuild_track_query_projection(connection)?;
    }

    connection
        .execute("DROP INDEX IF EXISTS idx_tracks_sortable_projection", [])
        .map_err(|error| {
            format!("Failed to drop legacy desktop track projection index: {error}")
        })?;

    Ok(())
}

fn ensure_track_query_projection_triggers(connection: &Connection) -> Result<(), String> {
    connection
        .execute_batch(
            "
            DROP TRIGGER IF EXISTS trg_tracks_query_projection_insert;
            DROP TRIGGER IF EXISTS trg_tracks_query_projection_update;
            DROP TRIGGER IF EXISTS trg_tracks_query_projection_delete;

            CREATE TRIGGER trg_tracks_query_projection_insert
            AFTER INSERT ON tracks
            BEGIN
              DELETE FROM track_query_projection WHERE id = NEW.id;
              INSERT INTO track_query_projection
                (id, library_id, display_title, title, artist, album_artist, album, genre,
                 composer, lyricist, comment, file_name, format, duration, file_size, bitrate,
                 sample_rate, bit_depth, is_favorite)
              VALUES
                (NEW.id, NEW.library_id, NEW.display_title, NEW.title, NEW.artist,
                 NEW.album_artist, NEW.album, NEW.genre, NEW.composer, NEW.lyricist,
                 NEW.comment, NEW.file_name, NEW.format, NEW.duration, NEW.file_size,
                 NEW.bitrate, NEW.sample_rate, NEW.bit_depth, NEW.is_favorite);
            END;

            CREATE TRIGGER trg_tracks_query_projection_update
            AFTER UPDATE ON tracks
            BEGIN
              UPDATE track_query_projection
              SET library_id = NEW.library_id,
                  display_title = NEW.display_title,
                  title = NEW.title,
                  artist = NEW.artist,
                  album_artist = NEW.album_artist,
                  album = NEW.album,
                  genre = NEW.genre,
                  composer = NEW.composer,
                  lyricist = NEW.lyricist,
                  comment = NEW.comment,
                  file_name = NEW.file_name,
                  format = NEW.format,
                  duration = NEW.duration,
                  file_size = NEW.file_size,
                  bitrate = NEW.bitrate,
                  sample_rate = NEW.sample_rate,
                  bit_depth = NEW.bit_depth,
                  is_favorite = NEW.is_favorite
              WHERE id = NEW.id;

              INSERT INTO track_query_projection
                (id, library_id, display_title, title, artist, album_artist, album, genre,
                 composer, lyricist, comment, file_name, format, duration, file_size, bitrate,
                 sample_rate, bit_depth, is_favorite)
              SELECT
                NEW.id, NEW.library_id, NEW.display_title, NEW.title, NEW.artist,
                 NEW.album_artist, NEW.album, NEW.genre, NEW.composer, NEW.lyricist,
                 NEW.comment, NEW.file_name, NEW.format, NEW.duration, NEW.file_size,
                 NEW.bitrate, NEW.sample_rate, NEW.bit_depth, NEW.is_favorite
              WHERE NOT EXISTS (
                SELECT 1 FROM track_query_projection WHERE id = NEW.id
              );
            END;

            CREATE TRIGGER trg_tracks_query_projection_delete
            AFTER DELETE ON tracks
            BEGIN
              DELETE FROM track_query_projection WHERE id = OLD.id;
            END;
            ",
        )
        .map_err(|error| {
            format!("Failed to refresh desktop track query projection triggers: {error}")
        })
}

fn count_rows(connection: &Connection, table_name: &str) -> Result<i64, String> {
    connection
        .query_row(&format!("SELECT COUNT(*) FROM {table_name}"), [], |row| {
            row.get::<_, i64>(0)
        })
        .map_err(|error| format!("Failed to count {table_name} rows: {error}"))
}

fn index_exists(connection: &Connection, index_name: &str) -> Result<bool, String> {
    let exists = connection
        .query_row(
            "SELECT 1 FROM sqlite_master WHERE type = 'index' AND name = ?1",
            [index_name],
            |_row| Ok(true),
        )
        .optional()
        .map_err(|error| format!("Failed to inspect index {index_name}: {error}"))?
        .unwrap_or(false);

    Ok(exists)
}

fn rebuild_track_query_projection(connection: &Connection) -> Result<(), String> {
    let source_table = if index_exists(connection, "idx_tracks_sortable_projection")? {
        "tracks INDEXED BY idx_tracks_sortable_projection"
    } else {
        "tracks"
    };

    // One RAII transaction covers the projection rebuild and its app_state version marker.
    // Dropping it rolls the DELETE plus INSERT back to the previous projection and marker,
    // including when the marker write itself fails, so a projection is never published
    // without its matching version. Production initializes outside any caller transaction,
    // so BEGIN IMMEDIATE preserves the previous refusal to nest: when a caller transaction
    // is already open this fails before touching any data and that transaction stays usable.
    let transaction = Transaction::new_unchecked(connection, TransactionBehavior::Immediate)
        .map_err(|error| {
            format!("Failed to begin desktop track query projection rebuild: {error}")
        })?;

    let rebuild_result = (|| {
        transaction
            .execute_batch(&format!(
                "
                DELETE FROM track_query_projection;
                INSERT INTO track_query_projection
                  (id, library_id, display_title, title, artist, album_artist, album, genre,
                   composer, lyricist, comment, file_name, format, duration, file_size, bitrate,
                   sample_rate, bit_depth, is_favorite)
                SELECT id, library_id, display_title, title, artist, album_artist, album, genre,
                       composer, lyricist, comment, file_name, format, duration, file_size,
                       bitrate, sample_rate, bit_depth, is_favorite
                FROM {source_table};
                "
            ))
            .map_err(|error| {
                format!("Failed to rebuild desktop track query projection: {error}")
            })?;

        save_json_to_connection(
            &transaction,
            TRACK_QUERY_PROJECTION_SCHEMA_STATE_KEY,
            &Value::String(String::from(TRACK_QUERY_PROJECTION_SCHEMA_VERSION)),
        )
    })();

    if let Err(error) = rebuild_result {
        drop(transaction);
        return Err(error);
    }

    transaction.commit().map_err(|error| {
        format!("Failed to commit desktop track query projection rebuild: {error}")
    })
}

fn load_table_column_names(
    connection: &Connection,
    table_name: &str,
) -> Result<HashSet<String>, String> {
    let mut statement = connection
        .prepare(&format!("PRAGMA table_info({table_name})"))
        .map_err(|error| format!("Failed to inspect {table_name} schema: {error}"))?;
    let rows = statement
        .query_map([], |row| row.get::<_, String>(1))
        .map_err(|error| format!("Failed to query {table_name} schema: {error}"))?;
    let mut column_names = HashSet::new();

    for row in rows {
        column_names.insert(
            row.map_err(|error| format!("Failed to read {table_name} schema row: {error}"))?,
        );
    }

    Ok(column_names)
}

/// Backfill the `tracks` projection columns from each row's canonical
/// `payload_json`.
///
/// `build_track_projection` is the single conversion authority for these
/// columns, so a migrated row stores exactly what a normal catalog write would
/// have stored: JSON strings are kept verbatim (no trimming), every other JSON
/// type becomes an empty text column, `duration` is the optional-number f64,
/// `file_size` falls back from `fileSize` to `size`, the unsigned columns reject
/// negative/fractional/string/boolean values and a `u64` above `i64::MAX`
/// saturates to `i64::MAX`. The raw payload bytes, `updated_at` and every
/// non-projection column are left untouched.
///
/// The column updates, the projection version marker write and the
/// invalidation of the dependent query projection all land in one RAII
/// transaction. Any failure drops that guard without committing, so SQLite rolls
/// the whole backfill back (rows and markers alike) and the same connection
/// stays retryable once the cause is fixed. A database without rows still
/// finishes its version marker instead of returning early.
fn backfill_track_projection_columns(connection: &Connection) -> Result<(), String> {
    // The migration owns an immediate transaction for rows and both markers.
    // It refuses to join a caller transaction, leaving that transaction usable.
    // The current-version fast path in ensure_track_projection_schema still works
    // inside a caller transaction without invoking this backfill.
    let transaction = Transaction::new_unchecked(connection, TransactionBehavior::Immediate)
        .map_err(|error| format!("Failed to begin desktop track projection backfill: {error}"))?;
    let backfill_result = (|| {
        // Keyset pagination over the ordered primary key keeps the migration's
        // Rust payload buffer bounded to a single batch instead of the
        // whole table. `id` is the stable primary key, so `id > ?1` pages never
        // skip or repeat a row; an empty id stays a perfectly valid first page and
        // non-sequential ids keep their order, because no string sentinel is used.
        const BACKFILL_BATCH_SIZE: usize = 512;
        let first_page_sql =
            format!("SELECT id, payload_json FROM tracks ORDER BY id LIMIT {BACKFILL_BATCH_SIZE}");
        let next_page_sql = format!(
            "SELECT id, payload_json FROM tracks WHERE id > ?1 ORDER BY id LIMIT {BACKFILL_BATCH_SIZE}"
        );
        let mut first_page = transaction.prepare(&first_page_sql).map_err(|error| {
            format!("Failed to prepare desktop track projection backfill: {error}")
        })?;
        let mut next_page = transaction.prepare(&next_page_sql).map_err(|error| {
            format!("Failed to prepare desktop track projection backfill: {error}")
        })?;
        let mut statement = transaction
            .prepare(
                "UPDATE tracks
                 SET artist = ?2,
                     album_artist = ?3,
                     album = ?4,
                     genre = ?5,
                     composer = ?6,
                     lyricist = ?7,
                     comment = ?8,
                     duration = ?9,
                     file_size = ?10,
                     bitrate = ?11,
                     sample_rate = ?12,
                     bit_depth = ?13
                 WHERE id = ?1 AND (
                     artist IS NOT ?2 OR
                     album_artist IS NOT ?3 OR
                     album IS NOT ?4 OR
                     genre IS NOT ?5 OR
                     composer IS NOT ?6 OR
                     lyricist IS NOT ?7 OR
                     comment IS NOT ?8 OR
                     duration IS NOT ?9 OR
                     file_size IS NOT ?10 OR
                     bitrate IS NOT ?11 OR
                     sample_rate IS NOT ?12 OR
                     bit_depth IS NOT ?13
                 )",
            )
            .map_err(|error| {
                format!("Failed to prepare desktop track projection update: {error}")
            })?;
        // Last `id` handed out by the previous page; `None` selects the first page.
        let mut last_id: Option<String> = None;
        // One reusable batch buffer: drained per page so its capacity is kept while
        // every processed payload is released immediately.
        let mut payload_rows: Vec<(String, String)> = Vec::with_capacity(BACKFILL_BATCH_SIZE);
        loop {
            {
                // The SELECT cursor lives in this nested scope, so it is finished and
                // dropped before the first UPDATE of the very same page runs.
                let mut rows = match last_id.as_deref() {
                    Some(last) => next_page.query([last]),
                    None => first_page.query([]),
                }
                .map_err(|error| {
                    format!("Failed to query desktop track projection backfill: {error}")
                })?;
                while let Some(row) = rows.next().map_err(|error| {
                    format!("Failed to read desktop track projection backfill row: {error}")
                })? {
                    let track_id = row.get::<_, String>(0).map_err(|error| {
                        format!("Failed to read desktop track projection backfill row: {error}")
                    })?;
                    let payload_json = row.get::<_, String>(1).map_err(|error| {
                        format!("Failed to read desktop track projection backfill row: {error}")
                    })?;
                    payload_rows.push((track_id, payload_json));
                }
            }
            if payload_rows.is_empty() {
                break;
            }
            // The batch is in primary-key order; its last id is the next page boundary.
            last_id = Some(payload_rows[payload_rows.len() - 1].0.clone());
            for (track_id, payload_json) in payload_rows.drain(..) {
                let record = deserialize_value(&payload_json, "desktop track projection backfill")?;
                let projection = build_track_projection(&record);
                // Modify only rows whose stored projection differs from the
                // canonical conversion. Already-canonical rows avoid writes and
                // sync triggers; they still incur parsing and predicate checks.
                statement
                    .execute(params![
                        track_id,
                        projection.artist,
                        projection.album_artist,
                        projection.album,
                        projection.genre,
                        projection.composer,
                        projection.lyricist,
                        projection.comment,
                        projection.duration,
                        projection.file_size,
                        projection.bitrate,
                        projection.sample_rate,
                        projection.bit_depth,
                    ])
                    .map_err(|error| {
                        format!("Failed to update desktop track projection '{track_id}': {error}")
                    })?;
            }
        }
        // The dependent read model must be rebuilt from the repaired columns even
        // when its row count already matches `tracks` and the sync triggers are
        // absent, so only its version marker is dropped here. Both projection
        // tables and the original payloads stay intact.
        transaction
            .execute(
                "DELETE FROM app_state WHERE key = ?1",
                [TRACK_QUERY_PROJECTION_SCHEMA_STATE_KEY],
            )
            .map_err(|error| {
                format!("Failed to invalidate desktop track query projection marker: {error}")
            })?;
        save_json_to_connection(
            &transaction,
            TRACK_PROJECTION_SCHEMA_STATE_KEY,
            &Value::String(String::from(TRACK_PROJECTION_SCHEMA_VERSION)),
        )
    })();
    if let Err(error) = backfill_result {
        drop(transaction);
        return Err(error);
    }
    transaction
        .commit()
        .map_err(|error| format!("Failed to commit desktop track projection backfill: {error}"))
}

#[cfg(test)]
mod tests {
    use super::*;
    use rusqlite::{params, Connection, OptionalExtension};
    use serde_json::json;
    use std::{env, fs};

    fn setup_connection() -> Connection {
        let connection = Connection::open_in_memory().expect("in-memory db should open");
        initialize_schema(&connection).expect("schema should initialize");
        connection
    }

    fn insert_track(connection: &Connection, id: &str) {
        connection
            .execute(
                "INSERT INTO tracks
                   (id, library_id, library_order, imported_at_text, is_favorite,
                    title, display_title, file_name, format, payload_json, updated_at)
                 VALUES (?1, 'library-a', 0, '2026-05-12T00:00:00Z', 0,
                         'Original title', 'Original title', 'track.mp3', 'MP3', '{}', 1)",
                [id],
            )
            .expect("track should insert");
    }

    #[test]
    fn track_artwork_schema_upgrades_v1_table_before_creating_index() {
        let connection = Connection::open_in_memory().expect("in-memory db should open");
        connection
            .execute_batch(
                "
                CREATE TABLE track_artwork (
                  track_id TEXT PRIMARY KEY NOT NULL,
                  artwork_text TEXT NOT NULL,
                  byte_length INTEGER NOT NULL DEFAULT 0,
                  updated_at INTEGER NOT NULL
                );
                ",
            )
            .expect("legacy artwork table should initialize");

        initialize_schema(&connection).expect("schema should upgrade legacy artwork table");

        let columns =
            load_table_column_names(&connection, "track_artwork").expect("columns should load");
        assert!(columns.contains("artwork_path"));
        assert!(columns.contains("mime_type"));
        assert!(columns.contains("content_hash"));
        assert!(index_exists(&connection, "idx_track_artwork_content_hash")
            .expect("index lookup should run"));
    }

    /// An existing library registers one index row per distinct cover image, not
    /// per track, and does so without rendering anything up front.
    #[test]
    fn artwork_thumbnail_index_registers_one_row_per_distinct_image() {
        let connection = setup_connection();
        insert_track(&connection, "track-a");
        insert_track(&connection, "track-b");
        insert_track(&connection, "track-c");

        // Two tracks of one album share a cover; the third has its own.
        for (track_id, digest, length) in [
            ("track-a", "0f1e2d3c4b5a6978", 4096_i64),
            ("track-b", "0f1e2d3c4b5a6978", 4096_i64),
            ("track-c", "1122334455667788", 2048_i64),
        ] {
            connection
                .execute(
                    "INSERT INTO track_artwork
                       (track_id, artwork_text, artwork_path, mime_type, content_hash, byte_length, updated_at)
                     VALUES (?1, '', ?2, 'image/jpeg', ?3, ?4, 1)",
                    params![
                        track_id,
                        format!("C:\\covers\\{digest}-{length}.jpg"),
                        digest,
                        length
                    ],
                )
                .expect("indexed artwork should insert");
        }

        connection
            .execute(
                "DELETE FROM app_state WHERE key = ?1",
                [ARTWORK_THUMBNAIL_INDEX_SCHEMA_STATE_KEY],
            )
            .expect("index state should reset");

        initialize_schema(&connection).expect("schema should register indexed artwork");

        let rows: Vec<(String, i64)> = {
            let mut statement = connection
                .prepare(
                    "SELECT content_hash, byte_length FROM artwork_thumbnail ORDER BY content_hash",
                )
                .expect("statement should prepare");
            let mapped = statement
                .query_map([], |row| Ok((row.get(0)?, row.get(1)?)))
                .expect("index rows should query");

            mapped
                .map(|row| row.expect("index row should read"))
                .collect()
        };

        assert_eq!(
            rows,
            vec![
                (String::from("0f1e2d3c4b5a6978"), 4096),
                (String::from("1122334455667788"), 2048),
            ]
        );

        let rendered: i64 = connection
            .query_row(
                "SELECT COUNT(*) FROM artwork_thumbnail WHERE thumbnail_bytes IS NOT NULL",
                [],
                |row| row.get(0),
            )
            .expect("rendered count should query");
        assert_eq!(rendered, 0, "opening a library must not render every cover");
    }

    #[test]
    fn track_artwork_migration_moves_artwork_out_of_payload_json() {
        let connection = setup_connection();
        let payload = json!({
            "id": "track-a",
            "libraryId": "library-a",
            "libraryOrder": 0,
            "importedAt": "2026-05-12T00:00:00Z",
            "isFavorite": false,
            "title": "Artwork track",
            "displayTitle": "Artwork track",
            "fileName": "track.flac",
            "format": "FLAC",
            "artwork": "https://example.test/cover.jpg",
        });

        connection
            .execute(
                "INSERT INTO tracks
                   (id, library_id, library_order, imported_at_text, is_favorite,
                    title, display_title, file_name, format, payload_json, updated_at)
                 VALUES ('track-a', 'library-a', 0, '2026-05-12T00:00:00Z', 0,
                         'Artwork track', 'Artwork track', 'track.flac', 'FLAC', ?1, 1)",
                [payload.to_string()],
            )
            .expect("legacy artwork track should insert");
        connection
            .execute(
                "DELETE FROM app_state WHERE key = ?1",
                [TRACK_ARTWORK_SCHEMA_STATE_KEY],
            )
            .expect("schema state should reset");

        initialize_schema(&connection).expect("schema should migrate artwork");

        let (stored_text, stored_path, stored_length): (String, String, i64) = connection
            .query_row(
                "SELECT artwork_text, artwork_path, byte_length FROM track_artwork WHERE track_id = 'track-a'",
                [],
                |row| Ok((row.get(0)?, row.get(1)?, row.get(2)?)),
            )
            .expect("artwork should move to asset side table");
        assert_eq!(stored_text, "https://example.test/cover.jpg");
        assert_eq!(stored_path, "");
        assert_eq!(stored_length, 30);

        let payload_json: String = connection
            .query_row(
                "SELECT payload_json FROM tracks WHERE id = 'track-a'",
                [],
                |row| row.get(0),
            )
            .expect("track payload should still exist");
        let migrated_payload =
            deserialize_value(&payload_json, "migrated track").expect("payload should decode");
        assert_eq!(
            optional_text_field(&migrated_payload, "artwork").as_deref(),
            Some("")
        );
    }

    #[test]
    fn external_source_index_migration_rewrites_legacy_cache_paths() {
        let connection = setup_connection();
        let track = json!({
            "id": "remote-track",
            "libraryId": "library",
            "libraryOrder": 0,
            "importedAt": "2026-05-16T00:00:00Z",
            "isFavorite": false,
            "title": "Remote Track",
            "displayTitle": "Remote Track",
            "fileName": "remote.flac",
            "format": "FLAC",
            "source": {
                "kind": "external-cache",
                "provider": "webdav",
                "connectionId": "connection",
                "remoteId": "https://dav.example.test/music/remote.flac",
                "path": "C:\\Users\\demo\\AppData\\Local\\OFPlayer\\cache\\external-sources\\webdav\\cached.flac",
                "originPath": "https://dav.example.test/music/remote.flac",
                "persistUrl": false
            }
        });

        connection
            .execute(
                "INSERT INTO tracks
                   (id, library_id, library_order, imported_at_text, is_favorite,
                    title, display_title, file_name, format, payload_json, updated_at)
                 VALUES ('remote-track', 'library', 0, '2026-05-16T00:00:00Z', 0,
                         'Remote Track', 'Remote Track', 'remote.flac', 'FLAC', ?1, 1)",
                [track.to_string()],
            )
            .expect("legacy remote track should insert");
        connection
            .execute(
                "DELETE FROM app_state WHERE key = ?1",
                [EXTERNAL_SOURCE_INDEX_SCHEMA_STATE_KEY],
            )
            .expect("schema state should reset");

        initialize_schema(&connection).expect("schema should migrate external source indexes");

        let payload_json: String = connection
            .query_row(
                "SELECT payload_json FROM tracks WHERE id = 'remote-track'",
                [],
                |row| row.get(0),
            )
            .expect("track payload should still exist");
        let migrated_payload = deserialize_value(&payload_json, "migrated remote track")
            .expect("payload should decode");
        let source = migrated_payload
            .get("source")
            .and_then(Value::as_object)
            .expect("source should exist");

        assert_eq!(source.get("kind").and_then(Value::as_str), Some("webdav"));
        assert_eq!(
            source.get("path").and_then(Value::as_str),
            Some("https://dav.example.test/music/remote.flac")
        );
        assert_eq!(source.get("url").and_then(Value::as_str), Some(""));
    }

    #[test]
    fn local_source_index_migration_prefers_existing_origin_path() {
        let connection = setup_connection();
        let fixture_dir =
            env::temp_dir().join(format!("ofplayer-local-index-{}", current_unix_timestamp()));
        fs::create_dir_all(&fixture_dir).expect("fixture dir should be created");
        let origin_path = fixture_dir.join("origin.flac");
        fs::write(&origin_path, b"audio").expect("origin fixture should be writable");
        let origin_path_text = origin_path.to_string_lossy().to_string();
        let track = json!({
            "id": "local-track",
            "libraryId": "library",
            "libraryOrder": 0,
            "importedAt": "2026-05-17T00:00:00Z",
            "isFavorite": false,
            "title": "Local Track",
            "displayTitle": "Local Track",
            "fileName": "origin.flac",
            "format": "FLAC",
            "source": {
                "kind": "native-file",
                "path": "C:\\Users\\demo\\Music\\OFPlayer Library\\libraries\\library\\origin.flac",
                "originPath": origin_path_text
            }
        });

        connection
            .execute(
                "INSERT INTO tracks
                   (id, library_id, library_order, imported_at_text, is_favorite,
                    title, display_title, file_name, format, payload_json, updated_at)
                 VALUES ('local-track', 'library', 0, '2026-05-17T00:00:00Z', 0,
                         'Local Track', 'Local Track', 'origin.flac', 'FLAC', ?1, 1)",
                [track.to_string()],
            )
            .expect("legacy local track should insert");
        connection
            .execute(
                "DELETE FROM app_state WHERE key = ?1",
                [LOCAL_SOURCE_INDEX_SCHEMA_STATE_KEY],
            )
            .expect("schema state should reset");

        initialize_schema(&connection).expect("schema should migrate local source indexes");

        let payload_json: String = connection
            .query_row(
                "SELECT payload_json FROM tracks WHERE id = 'local-track'",
                [],
                |row| row.get(0),
            )
            .expect("track payload should still exist");
        let migrated_payload = deserialize_value(&payload_json, "migrated local track")
            .expect("payload should decode");
        let source = migrated_payload
            .get("source")
            .and_then(Value::as_object)
            .expect("source should exist");

        assert_eq!(
            source.get("kind").and_then(Value::as_str),
            Some("native-file")
        );
        assert_eq!(
            source.get("path").and_then(Value::as_str),
            Some(origin_path_text.as_str())
        );
        assert_eq!(source.get("indexed").and_then(Value::as_bool), Some(true));

        let _ = fs::remove_dir_all(fixture_dir);
    }

    #[test]
    fn track_query_projection_tracks_insert_update_and_delete() {
        let connection = setup_connection();
        insert_track(&connection, "track-a");

        let inserted_title: String = connection
            .query_row(
                "SELECT title FROM track_query_projection WHERE id = 'track-a'",
                [],
                |row| row.get(0),
            )
            .expect("projection should insert");
        assert_eq!(inserted_title, "Original title");

        connection
            .execute(
                "UPDATE tracks SET title = ?2, display_title = ?2, is_favorite = 1 WHERE id = ?1",
                params!["track-a", "Updated title"],
            )
            .expect("track should update");
        let (updated_title, is_favorite): (String, i64) = connection
            .query_row(
                "SELECT title, is_favorite FROM track_query_projection WHERE id = 'track-a'",
                [],
                |row| Ok((row.get(0)?, row.get(1)?)),
            )
            .expect("projection should update");
        assert_eq!(updated_title, "Updated title");
        assert_eq!(is_favorite, 1);

        connection
            .execute("DELETE FROM tracks WHERE id = 'track-a'", [])
            .expect("track should delete");
        let projection_exists = connection
            .query_row(
                "SELECT 1 FROM track_query_projection WHERE id = 'track-a'",
                [],
                |_row| Ok(true),
            )
            .optional()
            .expect("projection lookup should run")
            .unwrap_or(false);
        assert!(!projection_exists);
    }

    #[test]
    fn track_query_projection_handles_track_upsert_conflict_update() {
        let connection = setup_connection();
        insert_track(&connection, "track-a");

        connection
            .execute(
                "INSERT INTO tracks
                   (id, library_id, library_order, imported_at_text, is_favorite,
                    title, display_title, artist, album_artist, album, genre, composer,
                    lyricist, comment, file_name, format, duration, file_size, bitrate,
                    sample_rate, bit_depth, payload_json, updated_at)
                 VALUES (?1, 'library-a', 1, '2026-05-12T00:00:00Z', 1,
                         ?2, ?2, '', '', '', '', '', '', '', 'track.mp3', 'MP3',
                         0, 0, 0, 0, 0, '{}', 2)
                 ON CONFLICT(id) DO UPDATE SET
                   library_id = excluded.library_id,
                   library_order = excluded.library_order,
                   imported_at_text = excluded.imported_at_text,
                   is_favorite = excluded.is_favorite,
                   title = excluded.title,
                   display_title = excluded.display_title,
                   artist = excluded.artist,
                   album_artist = excluded.album_artist,
                   album = excluded.album,
                   genre = excluded.genre,
                   composer = excluded.composer,
                   lyricist = excluded.lyricist,
                   comment = excluded.comment,
                   file_name = excluded.file_name,
                   format = excluded.format,
                   duration = excluded.duration,
                   file_size = excluded.file_size,
                   bitrate = excluded.bitrate,
                   sample_rate = excluded.sample_rate,
                   bit_depth = excluded.bit_depth,
                   payload_json = excluded.payload_json,
                   updated_at = excluded.updated_at",
                params!["track-a", "Upserted title"],
            )
            .expect("track upsert conflict update should refresh the projection");

        let (updated_title, is_favorite): (String, i64) = connection
            .query_row(
                "SELECT title, is_favorite FROM track_query_projection WHERE id = 'track-a'",
                [],
                |row| Ok((row.get(0)?, row.get(1)?)),
            )
            .expect("projection should update after upsert");
        assert_eq!(updated_title, "Upserted title");
        assert_eq!(is_favorite, 1);
    }

    #[test]
    fn track_query_projection_refreshes_legacy_update_trigger() {
        let connection = setup_connection();
        connection
            .execute_batch(
                "
                DROP TRIGGER IF EXISTS trg_tracks_query_projection_update;
                CREATE TRIGGER trg_tracks_query_projection_update
                AFTER UPDATE ON tracks
                BEGIN
                  INSERT INTO track_query_projection
                    (id, library_id, display_title, title, artist, album_artist, album, genre,
                     composer, lyricist, comment, file_name, format, duration, file_size, bitrate,
                     sample_rate, bit_depth, is_favorite)
                  VALUES
                    (NEW.id, NEW.library_id, NEW.display_title, NEW.title, NEW.artist,
                     NEW.album_artist, NEW.album, NEW.genre, NEW.composer, NEW.lyricist,
                     NEW.comment, NEW.file_name, NEW.format, NEW.duration, NEW.file_size,
                     NEW.bitrate, NEW.sample_rate, NEW.bit_depth, NEW.is_favorite);
                END;
                ",
            )
            .expect("legacy update trigger should install");
        insert_track(&connection, "track-a");

        let legacy_update_error = connection
            .execute(
                "UPDATE tracks SET title = ?2, display_title = ?2 WHERE id = ?1",
                params!["track-a", "Legacy trigger update"],
            )
            .expect_err("legacy update trigger should violate projection id uniqueness");
        assert!(legacy_update_error
            .to_string()
            .contains("UNIQUE constraint"));

        initialize_schema(&connection).expect("schema should refresh query projection triggers");
        connection
            .execute(
                "UPDATE tracks SET title = ?2, display_title = ?2 WHERE id = ?1",
                params!["track-a", "Refreshed trigger update"],
            )
            .expect("refreshed update trigger should replace the projection");

        let updated_title: String = connection
            .query_row(
                "SELECT title FROM track_query_projection WHERE id = 'track-a'",
                [],
                |row| row.get(0),
            )
            .expect("projection should update after trigger refresh");
        assert_eq!(updated_title, "Refreshed trigger update");
    }

    #[test]
    fn sortable_projection_index_is_not_created() {
        let connection = setup_connection();
        let index_exists = connection
            .query_row(
                "SELECT 1
                 FROM pragma_index_list('tracks')
                 WHERE name = 'idx_tracks_sortable_projection'",
                [],
                |_row| Ok(true),
            )
            .optional()
            .expect("index lookup should run")
            .unwrap_or(false);

        assert!(!index_exists);
    }

    #[test]
    fn track_projection_grouping_indexes_exist_for_fresh_database() {
        let connection = setup_connection();
        assert!(index_exists(&connection, "idx_tracks_library_album_group")
            .expect("album group index lookup should run"));
        assert!(index_exists(&connection, "idx_tracks_library_artist_group")
            .expect("artist group index lookup should run"));
    }

    #[test]
    fn track_projection_grouping_indexes_upgrade_legacy_tracks_table() {
        // A legacy library whose tracks table predates the projection columns that the
        // album/artist grouping indexes depend on. initialize_schema must add the columns
        // before building those indexes so the upgrade succeeds and data is preserved.
        let connection = Connection::open_in_memory().expect("in-memory db should open");
        connection
            .execute_batch(
                "
                CREATE TABLE tracks (
                  id TEXT PRIMARY KEY NOT NULL,
                  library_id TEXT NOT NULL,
                  library_order INTEGER NOT NULL,
                  imported_at_text TEXT NOT NULL,
                  is_favorite INTEGER NOT NULL,
                  title TEXT NOT NULL,
                  display_title TEXT NOT NULL,
                  file_name TEXT NOT NULL,
                  format TEXT NOT NULL,
                  payload_json TEXT NOT NULL,
                  updated_at INTEGER NOT NULL
                );
                ",
            )
            .expect("legacy tracks table should initialize");

        let payload = json!({
            "id": "legacy-track-1",
            "libraryId": "library-a",
            "libraryOrder": 3,
            "importedAt": "2026-09-26T00:00:00Z",
            "isFavorite": true,
            "title": "Legacy Title",
            "displayTitle": "Legacy Title",
            "artist": "Legacy Artist",
            "albumArtist": "Legacy Album Artist",
            "album": "Legacy Album",
            "genre": "Jazz",
            "composer": "Legacy Composer",
            "lyricist": "Legacy Lyricist",
            "comment": "Legacy Comment",
            "fileName": "legacy.flac",
            "format": "FLAC",
            "duration": 123.5,
            "fileSize": 1024,
            "bitrate": 96000,
            "sampleRate": 44100,
            "bitDepth": 16,
            "futureUnknownField": "preserve-me",
        });

        connection
            .execute(
                "INSERT INTO tracks
                   (id, library_id, library_order, imported_at_text, is_favorite,
                    title, display_title, file_name, format, payload_json, updated_at)
                 VALUES (?1, 'library-a', 3, '2026-09-26T00:00:00Z', 1,
                         'Legacy Title', 'Legacy Title', 'legacy.flac', 'FLAC', ?2, 7)",
                params!["legacy-track-1", payload.to_string()],
            )
            .expect("legacy track should insert");

        initialize_schema(&connection)
            .expect("schema should upgrade legacy tracks table and create grouping indexes");

        let track_count: i64 = connection
            .query_row("SELECT COUNT(*) FROM tracks", [], |row| row.get(0))
            .expect("track count should read");
        assert_eq!(track_count, 1);

        let stored_id: String = connection
            .query_row("SELECT id FROM tracks", [], |row| row.get(0))
            .expect("track id should read");
        assert_eq!(stored_id, "legacy-track-1");

        let projection_row: (String, String, String, String, f64, i64, i64, i64, i64) = connection
            .query_row(
                "SELECT artist, album, album_artist, genre, duration, file_size, bitrate,
                        sample_rate, bit_depth
                 FROM tracks WHERE id = 'legacy-track-1'",
                [],
                |row| {
                    Ok((
                        row.get(0)?,
                        row.get(1)?,
                        row.get(2)?,
                        row.get(3)?,
                        row.get(4)?,
                        row.get(5)?,
                        row.get(6)?,
                        row.get(7)?,
                        row.get(8)?,
                    ))
                },
            )
            .expect("projection columns should backfill from the payload");
        assert_eq!(projection_row.0, "Legacy Artist");
        assert_eq!(projection_row.1, "Legacy Album");
        assert_eq!(projection_row.2, "Legacy Album Artist");
        assert_eq!(projection_row.3, "Jazz");
        assert_eq!(projection_row.4, 123.5);
        assert_eq!(projection_row.5, 1024);
        assert_eq!(projection_row.6, 96000);
        assert_eq!(projection_row.7, 44100);
        assert_eq!(projection_row.8, 16);

        assert!(index_exists(&connection, "idx_tracks_library_album_group")
            .expect("album group index lookup should run"));
        assert!(index_exists(&connection, "idx_tracks_library_artist_group")
            .expect("artist group index lookup should run"));

        let payload_json: String = connection
            .query_row(
                "SELECT payload_json FROM tracks WHERE id = 'legacy-track-1'",
                [],
                |row| row.get(0),
            )
            .expect("track payload should still exist");
        let migrated_payload = deserialize_value(&payload_json, "migrated legacy track")
            .expect("payload should decode");
        assert_eq!(
            migrated_payload, payload,
            "migration must preserve the entire payload"
        );
        assert_eq!(
            migrated_payload
                .get("futureUnknownField")
                .and_then(Value::as_str),
            Some("preserve-me")
        );

        let (projection_title, projection_artist, projection_is_favorite): (String, String, i64) =
            connection
                .query_row(
                    "SELECT title, artist, is_favorite FROM track_query_projection
                     WHERE id = 'legacy-track-1'",
                    [],
                    |row| Ok((row.get(0)?, row.get(1)?, row.get(2)?)),
                )
                .expect("query projection should contain the upgraded track");
        assert_eq!(projection_title, "Legacy Title");
        assert_eq!(projection_artist, "Legacy Artist");
        assert_eq!(projection_is_favorite, 1);

        initialize_schema(&connection).expect("repeated initialize_schema should stay idempotent");
        let track_count_after_repeat: i64 = connection
            .query_row("SELECT COUNT(*) FROM tracks", [], |row| row.get(0))
            .expect("track count should read after repeated initialize_schema");
        assert_eq!(track_count_after_repeat, 1);
        assert!(index_exists(&connection, "idx_tracks_library_album_group")
            .expect("album group index lookup should run after repeat"));
        assert!(index_exists(&connection, "idx_tracks_library_artist_group")
            .expect("artist group index lookup should run after repeat"));
    }

    const STALE_PLAYBACK_HISTORY_LATEST_MARKER: &str = "stale-playback-history-latest-marker";

    fn reset_playback_history_latest_marker(connection: &Connection) {
        save_json_to_connection(
            connection,
            PLAYBACK_HISTORY_LATEST_SCHEMA_STATE_KEY,
            &Value::String(String::from(STALE_PLAYBACK_HISTORY_LATEST_MARKER)),
        )
        .expect("stale playback history latest marker should be writable");
    }

    fn stored_playback_history_latest_marker(connection: &Connection) -> Option<Value> {
        load_json_from_connection(connection, PLAYBACK_HISTORY_LATEST_SCHEMA_STATE_KEY)
            .expect("playback history latest marker should be readable")
    }

    fn playback_history_latest_rows(connection: &Connection) -> Vec<(String, String, String, i64)> {
        let mut statement = connection
            .prepare(
                "SELECT track_id, latest_history_id, recorded_at_text, updated_at
                 FROM playback_history_latest
                 ORDER BY track_id",
            )
            .expect("projection read statement should prepare");
        let rows = statement
            .query_map([], |row| {
                Ok((
                    row.get::<_, String>(0)?,
                    row.get::<_, String>(1)?,
                    row.get::<_, String>(2)?,
                    row.get::<_, i64>(3)?,
                ))
            })
            .expect("projection rows should map");

        rows.map(|row| row.expect("projection row should read"))
            .collect()
    }

    fn insert_playback_history_row(
        connection: &Connection,
        id: &str,
        track_id: Option<&str>,
        recorded_at_text: &str,
        event_type: Option<&str>,
        updated_at: i64,
    ) {
        let payload = match event_type {
            Some(kind) => json!({ "type": kind }).to_string(),
            None => String::from("{}"),
        };
        connection
            .execute(
                "INSERT INTO playback_history
                   (id, track_id, recorded_at_text, payload_json, updated_at)
                 VALUES (?1, ?2, ?3, ?4, ?5)",
                params![id, track_id, recorded_at_text, payload, updated_at],
            )
            .expect("playback history row should insert");
    }

    fn insert_stale_latest_projection_row(connection: &Connection, track_id: &str) {
        connection
            .execute(
                "INSERT INTO playback_history_latest
                   (track_id, latest_history_id, recorded_at_text, updated_at)
                 VALUES (?1, 'history-stale', '2020-01-01T00:00:00Z', 9)",
                params![track_id],
            )
            .expect("stale projection row should insert");
    }

    #[test]
    fn playback_history_latest_rebuild_insert_failure_preserves_previous_projection() {
        let connection = setup_connection();

        insert_playback_history_row(
            &connection,
            "history-a-2",
            Some("track-a"),
            "2026-09-05T00:00:00Z",
            Some("played"),
            2,
        );
        insert_stale_latest_projection_row(&connection, "track-stale");

        connection
            .execute_batch(
                "CREATE TRIGGER block_playback_history_latest_insert
                 BEFORE INSERT ON playback_history_latest
                 BEGIN
                   SELECT RAISE(ABORT, 'injected playback history latest insert failure');
                 END",
            )
            .expect("failing projection insert trigger should install");

        reset_playback_history_latest_marker(&connection);
        let rows_before = playback_history_latest_rows(&connection);
        let marker_before = stored_playback_history_latest_marker(&connection);

        let result = ensure_playback_history_latest_schema(&connection);

        assert!(
            result.is_err(),
            "projection INSERT failure must surface as an error, not a silent success"
        );

        let rows_after = playback_history_latest_rows(&connection);
        let marker_after = stored_playback_history_latest_marker(&connection);
        assert_eq!(
            rows_after, rows_before,
            "a failed rebuild must preserve the previous projection rows exactly"
        );
        assert_eq!(
            marker_after, marker_before,
            "a failed rebuild must preserve the stored schema marker exactly"
        );
        assert_eq!(
            marker_before,
            Some(Value::String(String::from(
                STALE_PLAYBACK_HISTORY_LATEST_MARKER
            ))),
            "the marker precondition must be the stale marker so the rebuild path runs"
        );
    }

    #[test]
    fn playback_history_latest_marker_write_failure_preserves_previous_projection() {
        let connection = setup_connection();

        insert_playback_history_row(
            &connection,
            "history-a-2",
            Some("track-a"),
            "2026-09-05T00:00:00Z",
            Some("played"),
            2,
        );
        insert_stale_latest_projection_row(&connection, "track-stale");
        reset_playback_history_latest_marker(&connection);

        connection
            .execute_batch(
                "CREATE TRIGGER block_playback_history_latest_marker_insert
                 BEFORE INSERT ON app_state
                 WHEN NEW.key = 'schema.playbackHistoryLatest'
                 BEGIN
                   SELECT RAISE(ABORT, 'injected playback history latest marker insert failure');
                 END;
                 CREATE TRIGGER block_playback_history_latest_marker_update
                 BEFORE UPDATE ON app_state
                 WHEN NEW.key = 'schema.playbackHistoryLatest'
                 BEGIN
                   SELECT RAISE(ABORT, 'injected playback history latest marker update failure');
                 END;",
            )
            .expect("failing marker write triggers should install");

        let rows_before = playback_history_latest_rows(&connection);
        let marker_before = stored_playback_history_latest_marker(&connection);

        let result = ensure_playback_history_latest_schema(&connection);

        assert!(
            result.is_err(),
            "marker write failure must surface as an error, not a silent success"
        );

        let rows_after = playback_history_latest_rows(&connection);
        let marker_after = stored_playback_history_latest_marker(&connection);
        assert_eq!(
            rows_after, rows_before,
            "a marker write failure must not erase the previous playback_history_latest rows"
        );
        assert_eq!(
            marker_after, marker_before,
            "a marker write failure must preserve the stored schema marker"
        );

        assert!(
            connection.is_autocommit(),
            "failed migration must release its transaction"
        );
        connection
            .execute_batch(
                "DROP TRIGGER block_playback_history_latest_marker_insert;
                 DROP TRIGGER block_playback_history_latest_marker_update;",
            )
            .expect("marker write faults should be removable");
        ensure_playback_history_latest_schema(&connection)
            .expect("marker failure must permit retry on the same connection");
        assert_eq!(
            playback_history_latest_rows(&connection),
            vec![(
                String::from("track-a"),
                String::from("history-a-2"),
                String::from("2026-09-05T00:00:00Z"),
                2_i64,
            )]
        );
        assert_eq!(
            stored_playback_history_latest_marker(&connection),
            Some(Value::from(PLAYBACK_HISTORY_LATEST_SCHEMA_VERSION))
        );
    }

    #[test]
    fn playback_history_latest_rebuild_succeeds_after_failure_is_removed() {
        let connection = setup_connection();

        insert_playback_history_row(
            &connection,
            "history-a-2",
            Some("track-a"),
            "2026-09-05T00:00:00Z",
            Some("played"),
            7,
        );
        insert_stale_latest_projection_row(&connection, "track-stale");

        connection
            .execute_batch(
                "CREATE TRIGGER block_playback_history_latest_insert
                 BEFORE INSERT ON playback_history_latest
                 BEGIN
                   SELECT RAISE(ABORT, 'injected playback history latest insert failure');
                 END",
            )
            .expect("failing projection insert trigger should install");

        let rows_before = playback_history_latest_rows(&connection);
        reset_playback_history_latest_marker(&connection);

        ensure_playback_history_latest_schema(&connection)
            .expect_err("rebuild must fail while the injected trigger is installed");

        assert_eq!(
            playback_history_latest_rows(&connection),
            rows_before,
            "the failed rebuild must leave the previous projection untouched"
        );

        connection
            .execute_batch("DROP TRIGGER block_playback_history_latest_insert;")
            .expect("injected trigger should be droppable");

        ensure_playback_history_latest_schema(&connection)
            .expect("rebuild must succeed on the same connection once the fault is removed");

        let expected_rows = vec![(
            String::from("track-a"),
            String::from("history-a-2"),
            String::from("2026-09-05T00:00:00Z"),
            7_i64,
        )];
        assert_eq!(
            playback_history_latest_rows(&connection),
            expected_rows,
            "the successful rebuild must replace the stale projection rows with fresh data"
        );
        assert_eq!(
            stored_playback_history_latest_marker(&connection),
            Some(Value::String(String::from(
                PLAYBACK_HISTORY_LATEST_SCHEMA_VERSION
            ))),
            "the successful rebuild must advance the schema marker"
        );
    }

    #[test]
    fn playback_history_latest_projection_semantics_are_preserved() {
        let connection = setup_connection();

        // Played entries count, including rows without an explicit type (default type).
        insert_playback_history_row(
            &connection,
            "history-a-1",
            Some("track-a"),
            "2026-09-01T00:00:00Z",
            None,
            1,
        );
        insert_playback_history_row(
            &connection,
            "history-a-2",
            Some("track-a"),
            "2026-09-05T00:00:00Z",
            Some("played"),
            2,
        );
        // Later 'skipped' entries must not become the latest row.
        insert_playback_history_row(
            &connection,
            "history-b-1",
            Some("track-b"),
            "2026-09-09T00:00:00Z",
            Some("skipped"),
            3,
        );
        insert_playback_history_row(
            &connection,
            "history-b-2",
            Some("track-b"),
            "2026-09-02T00:00:00Z",
            Some("played"),
            4,
        );
        insert_playback_history_row(
            &connection,
            "history-c-1",
            Some("track-c"),
            "2026-09-03T00:00:00Z",
            None,
            5,
        );
        // NULL and blank track_id must be excluded from the projection.
        insert_playback_history_row(
            &connection,
            "history-null-track",
            None,
            "2026-09-04T00:00:00Z",
            Some("played"),
            6,
        );
        insert_playback_history_row(
            &connection,
            "history-blank-track",
            Some("   "),
            "2026-09-04T00:00:00Z",
            Some("played"),
            6,
        );
        // Equal recorded_at_text must be tie-broken by the larger id.
        insert_playback_history_row(
            &connection,
            "history-tie-1",
            Some("track-tie"),
            "2026-09-07T00:00:00Z",
            Some("played"),
            7,
        );
        insert_playback_history_row(
            &connection,
            "history-tie-2",
            Some("track-tie"),
            "2026-09-07T00:00:00Z",
            Some("played"),
            8,
        );

        reset_playback_history_latest_marker(&connection);

        ensure_playback_history_latest_schema(&connection)
            .expect("playback history latest rebuild should succeed");

        let expected_rows = vec![
            (
                String::from("track-a"),
                String::from("history-a-2"),
                String::from("2026-09-05T00:00:00Z"),
                2_i64,
            ),
            (
                String::from("track-b"),
                String::from("history-b-2"),
                String::from("2026-09-02T00:00:00Z"),
                4_i64,
            ),
            (
                String::from("track-c"),
                String::from("history-c-1"),
                String::from("2026-09-03T00:00:00Z"),
                5_i64,
            ),
            (
                String::from("track-tie"),
                String::from("history-tie-2"),
                String::from("2026-09-07T00:00:00Z"),
                8_i64,
            ),
        ];
        assert_eq!(
            playback_history_latest_rows(&connection),
            expected_rows,
            "latest played ordering semantics must stay unchanged"
        );
    }

    #[test]
    fn ensure_playback_history_latest_schema_repeat_call_is_no_op() {
        let connection = setup_connection();

        insert_playback_history_row(
            &connection,
            "history-a-2",
            Some("track-a"),
            "2026-09-05T00:00:00Z",
            Some("played"),
            2,
        );
        reset_playback_history_latest_marker(&connection);

        ensure_playback_history_latest_schema(&connection).expect("first rebuild should succeed");

        let rows_after_first_call = playback_history_latest_rows(&connection);
        let marker_after_first_call = stored_playback_history_latest_marker(&connection);

        ensure_playback_history_latest_schema(&connection)
            .expect("second call should succeed as a no-op");

        assert_eq!(
            playback_history_latest_rows(&connection),
            rows_after_first_call,
            "a repeated no-op call must leave the projection rows identical"
        );
        assert_eq!(
            stored_playback_history_latest_marker(&connection),
            marker_after_first_call,
            "a repeated no-op call must leave the schema marker identical"
        );
    }

    #[test]
    fn playback_history_latest_rebuild_rejects_active_caller_transaction() {
        let connection = setup_connection();

        insert_playback_history_row(
            &connection,
            "history-a-2",
            Some("track-a"),
            "2026-09-05T00:00:00Z",
            Some("played"),
            2,
        );
        insert_stale_latest_projection_row(&connection, "track-stale");
        reset_playback_history_latest_marker(&connection);

        let rows_before = playback_history_latest_rows(&connection);
        let marker_before = stored_playback_history_latest_marker(&connection);

        let caller_transaction = connection
            .unchecked_transaction()
            .expect("caller transaction should open");

        let result = ensure_playback_history_latest_schema(&connection);

        assert!(
            result.is_err(),
            "rebuild must refuse to nest inside an already open caller transaction"
        );
        assert_eq!(
            playback_history_latest_rows(&connection),
            rows_before,
            "the rejected rebuild must not change any data before it fails"
        );
        assert_eq!(
            stored_playback_history_latest_marker(&connection),
            marker_before,
            "the rejected rebuild must not change the schema marker"
        );

        caller_transaction
            .commit()
            .expect("the caller transaction must stay usable after the rejected rebuild");

        ensure_playback_history_latest_schema(&connection)
            .expect("rebuild should succeed once the caller transaction has ended");

        let expected_rows = vec![(
            String::from("track-a"),
            String::from("history-a-2"),
            String::from("2026-09-05T00:00:00Z"),
            2_i64,
        )];
        assert_eq!(
            playback_history_latest_rows(&connection),
            expected_rows,
            "the connection must be usable for a successful retry after the rejection"
        );
    }

    #[test]
    fn playback_history_latest_current_marker_fast_path_ok_inside_caller_transaction() {
        // initialize_schema already recorded the current marker, so the early no-op path
        // must keep returning Ok even while a caller transaction is open.
        let connection = setup_connection();

        let caller_transaction = connection
            .unchecked_transaction()
            .expect("caller transaction should open");

        let result = ensure_playback_history_latest_schema(&connection);

        assert!(
            result.is_ok(),
            "the marker fast path must not need to open a transaction"
        );

        caller_transaction
            .commit()
            .expect("caller transaction should commit after the fast path");
    }

    const STALE_TRACK_QUERY_PROJECTION_MARKER: &str = "stale-track-query-projection-marker";

    const TRACK_QUERY_PROJECTION_COLUMNS: &str = "
        id, library_id, display_title, title, artist, album_artist, album, genre,
        composer, lyricist, comment, file_name, format, duration, file_size, bitrate,
        sample_rate, bit_depth, is_favorite";

    fn reset_track_query_projection_marker(connection: &Connection) {
        save_json_to_connection(
            connection,
            TRACK_QUERY_PROJECTION_SCHEMA_STATE_KEY,
            &Value::String(String::from(STALE_TRACK_QUERY_PROJECTION_MARKER)),
        )
        .expect("stale track query projection marker should be writable");
    }

    fn stored_track_query_projection_marker(connection: &Connection) -> Option<Value> {
        load_json_from_connection(connection, TRACK_QUERY_PROJECTION_SCHEMA_STATE_KEY)
            .expect("track query projection marker should be readable")
    }

    fn track_query_projection_marker_row(connection: &Connection) -> Option<(String, String, i64)> {
        connection
            .query_row(
                "SELECT key, value_json, updated_at FROM app_state WHERE key = ?1",
                [TRACK_QUERY_PROJECTION_SCHEMA_STATE_KEY],
                |row| Ok((row.get(0)?, row.get(1)?, row.get(2)?)),
            )
            .optional()
            .expect("track query projection marker row should be readable")
    }

    fn projection_columns(connection: &Connection, source: &str) -> Vec<Vec<Value>> {
        let mut statement = connection
            .prepare(&format!(
                "SELECT {TRACK_QUERY_PROJECTION_COLUMNS} FROM {source} ORDER BY id"
            ))
            .expect("track query projection read statement should prepare");
        let rows = statement
            .query_map([], |row| {
                Ok(vec![
                    Value::from(row.get::<_, String>(0)?),
                    Value::from(row.get::<_, String>(1)?),
                    Value::from(row.get::<_, String>(2)?),
                    Value::from(row.get::<_, String>(3)?),
                    Value::from(row.get::<_, String>(4)?),
                    Value::from(row.get::<_, String>(5)?),
                    Value::from(row.get::<_, String>(6)?),
                    Value::from(row.get::<_, String>(7)?),
                    Value::from(row.get::<_, String>(8)?),
                    Value::from(row.get::<_, String>(9)?),
                    Value::from(row.get::<_, String>(10)?),
                    Value::from(row.get::<_, String>(11)?),
                    Value::from(row.get::<_, String>(12)?),
                    Value::from(row.get::<_, f64>(13)?),
                    Value::from(row.get::<_, i64>(14)?),
                    Value::from(row.get::<_, i64>(15)?),
                    Value::from(row.get::<_, i64>(16)?),
                    Value::from(row.get::<_, i64>(17)?),
                    Value::from(row.get::<_, i64>(18)?),
                ])
            })
            .expect("track query projection rows should map");

        rows.map(|row| row.expect("track query projection row should read"))
            .collect()
    }

    fn track_query_projection_rows(connection: &Connection) -> Vec<Vec<Value>> {
        projection_columns(connection, "track_query_projection")
    }

    fn expected_track_query_projection_rows(connection: &Connection) -> Vec<Vec<Value>> {
        projection_columns(connection, "tracks")
    }

    fn insert_fixture_track(connection: &Connection, id: &str, is_favorite: i64, payload: &Value) {
        connection
            .execute(
                "INSERT INTO tracks
                   (id, library_id, library_order, imported_at_text, is_favorite,
                    title, display_title, artist, album_artist, album, genre, composer,
                    lyricist, comment, file_name, format, duration, file_size, bitrate,
                    sample_rate, bit_depth, payload_json, updated_at)
                 VALUES (?1, 'library-a', 3, '2026-09-26T00:00:00Z', ?2,
                         ?1, ?1, 'Artist ' || ?1, 'Album Artist ' || ?1, 'Album ' || ?1,
                         'Genre ' || ?1, 'Composer ' || ?1, 'Lyricist ' || ?1, 'Comment ' || ?1,
                         'file-' || ?1 || '.flac', 'FLAC', 1.25, 4096, 88200, 96000, 24,
                         ?3, 11)",
                params![
                    id,
                    is_favorite,
                    serialize_value(payload, "fixture track payload")
                        .expect("fixture track payload should encode")
                ],
            )
            .expect("fixture track should insert");
    }

    fn track_payloads(connection: &Connection) -> Vec<(String, Value)> {
        let mut statement = connection
            .prepare("SELECT id, payload_json FROM tracks ORDER BY id")
            .expect("tracks payload statement should prepare");
        let raw_rows = statement
            .query_map([], |row| {
                Ok((row.get::<_, String>(0)?, row.get::<_, String>(1)?))
            })
            .expect("tracks payload rows should map")
            .map(|row| row.expect("tracks payload row should read"))
            .collect::<Vec<(String, String)>>();

        raw_rows
            .into_iter()
            .map(|(id, payload_json)| {
                let payload = deserialize_value(&payload_json, "fixture track payload")
                    .expect("fixture track payload should decode");
                (id, payload)
            })
            .collect()
    }

    fn insert_stale_track_query_projection_row(connection: &Connection, id: &str) {
        connection
            .execute(
                "INSERT INTO track_query_projection
                   (id, library_id, display_title, title, artist, album_artist, album, genre,
                    composer, lyricist, comment, file_name, format, duration, file_size, bitrate,
                    sample_rate, bit_depth, is_favorite)
                 VALUES (?1, 'library-stale', 'Stale display title', 'Stale title',
                         'Stale artist', 'Stale album artist', 'Stale album', 'Stale genre',
                         'Stale composer', 'Stale lyricist', 'Stale comment', 'stale.mp3',
                         'MP3', 9.5, 2048, 128000, 22050, 16, 0)",
                [id],
            )
            .expect("stale projection row should insert");
    }

    fn create_legacy_sortable_projection_index(connection: &Connection) {
        connection
            .execute_batch(
                "CREATE INDEX idx_tracks_sortable_projection ON tracks
                   (library_id, display_title, title, artist, album_artist, album, genre, composer,
                    lyricist, comment, file_name, format, duration, file_size, bitrate,
                    sample_rate, bit_depth, is_favorite)",
            )
            .expect("legacy sortable projection index should install");
        assert!(
            index_exists(connection, "idx_tracks_sortable_projection")
                .expect("legacy sortable projection index lookup should run"),
            "the fixture legacy index must exist before initialization"
        );
    }

    fn install_track_query_projection_marker_write_failure(connection: &Connection) {
        connection
            .execute_batch(&format!(
                "
                CREATE TRIGGER block_track_query_projection_marker_insert
                BEFORE INSERT ON app_state
                WHEN NEW.key = '{TRACK_QUERY_PROJECTION_SCHEMA_STATE_KEY}'
                BEGIN
                  SELECT RAISE(ABORT, 'injected track query projection marker insert failure');
                END;

                CREATE TRIGGER block_track_query_projection_marker_update
                BEFORE UPDATE ON app_state
                WHEN NEW.key = '{TRACK_QUERY_PROJECTION_SCHEMA_STATE_KEY}'
                BEGIN
                  SELECT RAISE(ABORT, 'injected track query projection marker update failure');
                END;
                "
            ))
            .expect("failing track query projection marker writes should install");
    }

    fn remove_track_query_projection_marker_write_failure(connection: &Connection) {
        connection
            .execute_batch(
                "DROP TRIGGER IF EXISTS block_track_query_projection_marker_insert;
                 DROP TRIGGER IF EXISTS block_track_query_projection_marker_update;",
            )
            .expect("failing track query projection marker writes should be removable");
    }

    fn install_track_query_projection_insert_failure(connection: &Connection) {
        connection
            .execute_batch(
                "CREATE TRIGGER block_track_query_projection_rebuild_insert
                 BEFORE INSERT ON track_query_projection
                 BEGIN
                   SELECT RAISE(ABORT, 'injected track query projection rebuild insert failure');
                 END;",
            )
            .expect("failing projection insert trigger should install");
    }

    fn remove_track_query_projection_insert_failure(connection: &Connection) {
        connection
            .execute_batch("DROP TRIGGER IF EXISTS block_track_query_projection_rebuild_insert;")
            .expect("failing projection insert trigger should be removable");
    }

    #[test]
    fn stale_marker_failure_is_atomic() {
        let connection = setup_connection();

        insert_fixture_track(
            &connection,
            "track-b",
            0,
            &json!({ "title": "Track B", "unknownFieldB": { "nested": [1, 2, 3] } }),
        );
        insert_fixture_track(
            &connection,
            "track-a",
            1,
            &json!({ "title": "Track A", "unknownFieldA": "preserve-me", "duration": 1.25 }),
        );
        connection
            .execute("UPDATE track_query_projection SET title = 'Stale title', file_size = 2048 WHERE id = 'track-a'", [])
            .expect("projection content should be stale with an unchanged row count");
        reset_track_query_projection_marker(&connection);
        // The legacy index is part of the fixture so the rebuild selects the INDEXED BY source.
        create_legacy_sortable_projection_index(&connection);

        install_track_query_projection_marker_write_failure(&connection);
        // The upsert attempts INSERT before UPDATE; leave only the UPDATE fault active.
        connection
            .execute_batch("DROP TRIGGER block_track_query_projection_marker_insert;")
            .expect("the stale-marker test must reach the UPDATE fault");

        let rows_before = track_query_projection_rows(&connection);
        let marker_row_before = track_query_projection_marker_row(&connection);
        let marker_before = stored_track_query_projection_marker(&connection);
        let payloads_before = track_payloads(&connection);

        let error = ensure_track_query_projection_schema(&connection)
            .expect_err("marker write failure must surface as an error");
        assert!(
            error.contains("injected track query projection marker update failure"),
            "unexpected failure: {error}"
        );
        assert_eq!(
            track_query_projection_rows(&connection),
            rows_before,
            "a failed marker write must preserve the previous projection rows exactly"
        );
        assert_eq!(
            track_query_projection_marker_row(&connection),
            marker_row_before,
            "a failed marker write must preserve the complete app_state marker row"
        );
        assert_eq!(
            stored_track_query_projection_marker(&connection),
            marker_before,
            "a failed marker write must preserve the stored schema marker value"
        );
        assert_eq!(
            marker_before,
            Some(Value::String(String::from(
                STALE_TRACK_QUERY_PROJECTION_MARKER
            ))),
            "the marker precondition must be the stale marker so the rebuild path runs"
        );
        assert_eq!(
            track_payloads(&connection),
            payloads_before,
            "a failed rebuild must preserve the authoritative track payloads"
        );
        assert!(
            connection.is_autocommit(),
            "a failed rebuild must not leak an open transaction"
        );

        remove_track_query_projection_marker_write_failure(&connection);

        ensure_track_query_projection_schema(&connection)
            .expect("the same connection must retry once the marker write failure is removed");

        assert_eq!(
            track_query_projection_rows(&connection),
            expected_track_query_projection_rows(&connection),
            "a successful retry must publish a projection that matches the authoritative tracks"
        );
        assert_eq!(
            stored_track_query_projection_marker(&connection),
            Some(Value::String(String::from(
                TRACK_QUERY_PROJECTION_SCHEMA_VERSION
            ))),
            "a successful retry must publish the current schema marker"
        );
        assert_eq!(
            track_payloads(&connection),
            payloads_before,
            "the retry must preserve the authoritative track payloads including unknown JSON fields"
        );
        assert!(
            connection.is_autocommit(),
            "a successful rebuild must end its transaction"
        );
        assert!(!index_exists(&connection, "idx_tracks_sortable_projection").unwrap());
    }

    #[test]
    fn count_repair_marker_failure_is_atomic() {
        let connection = setup_connection();

        insert_fixture_track(&connection, "track-a", 1, &json!({ "title": "Track A" }));
        insert_fixture_track(&connection, "track-b", 0, &json!({ "title": "Track B" }));
        // Current marker with a drifted projection count: only the rebuild can repair it.
        insert_stale_track_query_projection_row(&connection, "track-stale");
        create_legacy_sortable_projection_index(&connection);

        install_track_query_projection_marker_write_failure(&connection);

        let rows_before = track_query_projection_rows(&connection);
        let marker_row_before = track_query_projection_marker_row(&connection);
        let marker_before = stored_track_query_projection_marker(&connection);
        let payloads_before = track_payloads(&connection);

        let error = ensure_track_query_projection_schema(&connection)
            .expect_err("marker write failure during count repair must surface as an error");
        assert!(
            error.contains("injected track query projection marker insert failure"),
            "unexpected failure: {error}"
        );
        assert_eq!(
            track_query_projection_rows(&connection),
            rows_before,
            "a failed count repair must preserve the previous projection rows exactly"
        );
        assert_eq!(
            track_query_projection_marker_row(&connection),
            marker_row_before,
            "a failed count repair must preserve the complete app_state marker row"
        );
        assert_eq!(
            stored_track_query_projection_marker(&connection),
            marker_before,
            "a failed count repair must preserve the stored schema marker value"
        );
        assert_eq!(
            marker_before,
            Some(Value::String(String::from(
                TRACK_QUERY_PROJECTION_SCHEMA_VERSION
            ))),
            "the marker precondition must be the current version so only the count drift repairs"
        );
        assert_eq!(
            track_payloads(&connection),
            payloads_before,
            "a failed count repair must preserve the authoritative track payloads"
        );
        assert!(
            connection.is_autocommit(),
            "a failed count repair must not leak an open transaction"
        );
        remove_track_query_projection_marker_write_failure(&connection);
        ensure_track_query_projection_schema(&connection)
            .expect("count repair must retry on the same connection after removing the fault");
        assert_eq!(
            track_query_projection_rows(&connection),
            expected_track_query_projection_rows(&connection)
        );
        assert_eq!(track_payloads(&connection), payloads_before);
        assert_eq!(
            stored_track_query_projection_marker(&connection),
            Some(Value::String(TRACK_QUERY_PROJECTION_SCHEMA_VERSION.into()))
        );
        assert!(connection.is_autocommit());
    }

    #[test]
    fn rebuild_insert_failure_is_atomic() {
        let connection = setup_connection();

        insert_fixture_track(&connection, "track-a", 1, &json!({ "title": "Track A" }));
        insert_fixture_track(&connection, "track-b", 0, &json!({ "title": "Track B" }));
        insert_stale_track_query_projection_row(&connection, "track-stale");
        reset_track_query_projection_marker(&connection);
        create_legacy_sortable_projection_index(&connection);

        install_track_query_projection_insert_failure(&connection);

        let rows_before = track_query_projection_rows(&connection);
        let marker_row_before = track_query_projection_marker_row(&connection);

        let error = ensure_track_query_projection_schema(&connection)
            .expect_err("a rebuild INSERT failure must surface as an error");
        assert!(
            error.contains("injected track query projection rebuild insert failure"),
            "unexpected failure: {error}"
        );
        assert_eq!(
            track_query_projection_rows(&connection),
            rows_before,
            "a failed rebuild INSERT must not publish the new projection rows"
        );
        assert_eq!(
            track_query_projection_marker_row(&connection),
            marker_row_before,
            "a failed rebuild INSERT must preserve the complete app_state marker row"
        );
        assert!(
            connection.is_autocommit(),
            "a failed rebuild INSERT must not leak an open transaction"
        );

        remove_track_query_projection_insert_failure(&connection);

        ensure_track_query_projection_schema(&connection)
            .expect("the same connection must retry once the rebuild INSERT failure is removed");

        assert_eq!(
            track_query_projection_rows(&connection),
            expected_track_query_projection_rows(&connection),
            "a successful retry must publish a projection that matches the authoritative tracks"
        );
        assert_eq!(
            stored_track_query_projection_marker(&connection),
            Some(Value::String(String::from(
                TRACK_QUERY_PROJECTION_SCHEMA_VERSION
            ))),
            "a successful retry must publish the current schema marker"
        );
        assert!(
            connection.is_autocommit(),
            "a successful rebuild must end its transaction"
        );
    }

    #[test]
    fn current_version_equal_count_is_noop() {
        let connection = setup_connection();

        insert_fixture_track(&connection, "track-a", 1, &json!({ "title": "Track A" }));
        insert_fixture_track(&connection, "track-b", 0, &json!({ "title": "Track B" }));
        create_legacy_sortable_projection_index(&connection);

        // Any rebuild attempt would trip these triggers, so two successful calls prove the
        // current-version/equal-count path never rewrites the projection.
        connection
            .execute_batch(
                "CREATE TRIGGER block_track_query_projection_noop_insert
                 BEFORE INSERT ON track_query_projection
                 BEGIN
                   SELECT RAISE(ABORT, 'unexpected track query projection rebuild insert');
                 END;
                 CREATE TRIGGER block_track_query_projection_noop_delete
                 BEFORE DELETE ON track_query_projection
                 BEGIN
                   SELECT RAISE(ABORT, 'unexpected track query projection rebuild delete');
                 END;",
            )
            .expect("rebuild detection triggers should install");

        let rows_before = track_query_projection_rows(&connection);
        let marker_row_before = track_query_projection_marker_row(&connection);

        ensure_track_query_projection_schema(&connection)
            .expect("the current marker with an equal count must not rebuild");
        ensure_track_query_projection_schema(&connection)
            .expect("repeating the no-op initialization must stay successful");

        assert_eq!(
            track_query_projection_rows(&connection),
            rows_before,
            "the current-version/equal-count path must leave the projection rows identical"
        );
        assert_eq!(
            track_query_projection_marker_row(&connection),
            marker_row_before,
            "the current-version/equal-count path must leave the marker row identical"
        );
        assert_eq!(
            stored_track_query_projection_marker(&connection),
            Some(Value::String(String::from(
                TRACK_QUERY_PROJECTION_SCHEMA_VERSION
            ))),
            "the current-version/equal-count path must keep the current marker"
        );
        assert!(
            !index_exists(&connection, "idx_tracks_sortable_projection")
                .expect("legacy sortable projection index lookup should run"),
            "the legacy index must still be dropped when no rebuild runs"
        );
    }

    #[test]
    fn caller_transaction_errors_do_not_end_caller_tx() {
        let connection = setup_connection();

        insert_fixture_track(&connection, "track-a", 1, &json!({ "title": "Track A" }));
        insert_fixture_track(&connection, "track-b", 0, &json!({ "title": "Track B" }));
        insert_stale_track_query_projection_row(&connection, "track-stale");
        reset_track_query_projection_marker(&connection);

        let rows_before = track_query_projection_rows(&connection);
        let marker_row_before = track_query_projection_marker_row(&connection);
        let marker_before = stored_track_query_projection_marker(&connection);

        connection
            .execute_batch("BEGIN IMMEDIATE TRANSACTION")
            .expect("caller transaction should open");

        let result = ensure_track_query_projection_schema(&connection);

        assert!(
            result.is_err(),
            "a stale rebuild inside a caller transaction must fail before touching any data"
        );
        assert!(
            !connection.is_autocommit(),
            "a rejected rebuild must not end the caller transaction"
        );
        assert_eq!(
            track_query_projection_rows(&connection),
            rows_before,
            "a rejected rebuild must not change any projection row"
        );
        assert_eq!(
            track_query_projection_marker_row(&connection),
            marker_row_before,
            "a rejected rebuild must not change the marker row"
        );
        assert_eq!(
            stored_track_query_projection_marker(&connection),
            marker_before,
            "a rejected rebuild must not change the marker value"
        );

        connection
            .execute_batch("ROLLBACK")
            .expect("the caller transaction must stay usable after the rejected rebuild");
        assert!(
            connection.is_autocommit(),
            "the caller rollback must end the caller transaction"
        );

        ensure_track_query_projection_schema(&connection)
            .expect("the rebuild must succeed once the caller transaction has ended");
        assert_eq!(
            track_query_projection_rows(&connection),
            expected_track_query_projection_rows(&connection),
            "the connection must stay usable for a successful rebuild after the caller rollback"
        );
        assert_eq!(
            stored_track_query_projection_marker(&connection),
            Some(Value::String(String::from(
                TRACK_QUERY_PROJECTION_SCHEMA_VERSION
            ))),
            "the rebuild after the caller rollback must publish the current marker"
        );

        connection
            .execute_batch("BEGIN IMMEDIATE TRANSACTION")
            .expect("caller transaction should open before the no-op path check");
        assert!(
            ensure_track_query_projection_schema(&connection).is_ok(),
            "the current marker with an equal count must not need its own transaction"
        );
        connection
            .execute_batch("COMMIT")
            .expect("the caller transaction must stay usable after the no-op path");
        assert!(connection.is_autocommit());
    }

    #[cfg(test)]
    mod rsi_r4_independent {
        use super::*;
        use rusqlite::types::Value as SqlValue;
        use serde_json::json;

        const COLUMNS: &str = "artist, album_artist, album, genre, composer, lyricist, comment, duration, file_size, bitrate, sample_rate, bit_depth";

        fn check_backfill(payload: Value) {
            let connection = Connection::open_in_memory().unwrap();
            initialize_schema(&connection).unwrap();
            let raw = serde_json::to_string_pretty(&payload).unwrap();
            connection.execute(
            "INSERT INTO tracks (id, library_id, library_order, imported_at_text, is_favorite,
             title, display_title, file_name, format, payload_json, updated_at)
             VALUES ('r4-probe','library',3,'2026-09-26',1,'Title','Display','song.flac','FLAC',?1,77)",
            [&raw],
        ).unwrap();
            backfill_track_projection_columns(&connection).unwrap();
            let actual: Vec<SqlValue> = connection
                .query_row(
                    &format!("SELECT {COLUMNS} FROM tracks WHERE id='r4-probe'"),
                    [],
                    |row| (0..12).map(|i| row.get(i)).collect(),
                )
                .unwrap();
            let p = build_track_projection(&payload);
            let expected = vec![
                SqlValue::Text(p.artist),
                SqlValue::Text(p.album_artist),
                SqlValue::Text(p.album),
                SqlValue::Text(p.genre),
                SqlValue::Text(p.composer),
                SqlValue::Text(p.lyricist),
                SqlValue::Text(p.comment),
                SqlValue::Real(p.duration),
                SqlValue::Integer(p.file_size),
                SqlValue::Integer(p.bitrate),
                SqlValue::Integer(p.sample_rate),
                SqlValue::Integer(p.bit_depth),
            ];
            assert_eq!(
                actual, expected,
                "migrated columns must match normal catalog writes and SQLite storage types"
            );
            let stored: (String, i64) = connection
                .query_row(
                    "SELECT payload_json, updated_at FROM tracks WHERE id='r4-probe'",
                    [],
                    |row| Ok((row.get(0)?, row.get(1)?)),
                )
                .unwrap();
            assert_eq!(stored, (raw, 77));
            let _: (f64,i64,i64,i64,i64) = connection.query_row(
            "SELECT duration,file_size,bitrate,sample_rate,bit_depth FROM tracks WHERE id='r4-probe'", [],
            |row| Ok((row.get(0)?,row.get(1)?,row.get(2)?,row.get(3)?,row.get(4)?)),
        ).expect("normal typed readers must accept every migrated numeric field");
        }

        #[test]
        fn mixed_types_follow_normal_write_rules() {
            check_backfill(
                json!({"artist":12,"albumArtist":null,"album":{"name":"wrong type"},
            "genre":["wrong type"],"composer":true,"lyricist":"  keep spaces  ","comment":"note",
            "duration":"unknown","fileSize":-1,"size":1234,"bitrate":true,
            "sampleRate":48000.5,"bitDepth":"24","future":{"keep":[1,true,"opaque"]}}),
            );
        }

        #[test]
        fn unsigned_overflow_is_saturated_to_sqlite_integer() {
            check_backfill(json!({"artist":"Artist","duration":2.5,"fileSize":u64::MAX,
            "bitrate":(i64::MAX as u64)+1,"sampleRate":u64::MAX,"bitDepth":u64::MAX}));
        }
    }

    #[cfg(test)]
    mod rsi_r4_upgrade_independent {
        use super::*;
        use rusqlite::types::Value as SqlValue;

        fn snapshot(c: &Connection, table: &str) -> Vec<Vec<SqlValue>> {
            let mut stmt = c
                .prepare(&format!("SELECT * FROM {table} ORDER BY 1"))
                .unwrap();
            let n = stmt.column_count();
            stmt.query_map([], |row| {
                (0..n)
                    .map(|i| row.get(i))
                    .collect::<rusqlite::Result<Vec<SqlValue>>>()
            })
            .unwrap()
            .collect::<rusqlite::Result<Vec<_>>>()
            .unwrap()
        }

        fn fixture() -> (Connection, String) {
            let c = Connection::open_in_memory().unwrap();
            initialize_schema(&c).unwrap();
            let raw="{\n  \"artist\": \"Canonical\", \"duration\": 1.5, \"fileSize\": 42, \"sampleRate\": 96000, \"bitDepth\": 24, \"future\": [true,{\"opaque\":7}]\n}".to_string();
            c.execute("INSERT INTO tracks
            (id,library_id,library_order,imported_at_text,is_favorite,title,display_title,file_name,format,payload_json,updated_at,artist,duration,file_size)
            VALUES ('r4-upgrade','library',4,'2026-09-26',1,'Title','Display','x.flac','FLAC',?1,91,'WRONG',0,0)",[&raw]).unwrap();
            (c, raw)
        }

        #[test]
        fn literal_v1_refreshes_equal_count_query_without_sync_triggers() {
            let (c, raw) = fixture();
            save_json_to_connection(
                &c,
                TRACK_PROJECTION_SCHEMA_STATE_KEY,
                &Value::String("track-projection-v1".into()),
            )
            .unwrap();
            c.execute_batch(
                "DROP TRIGGER trg_tracks_query_projection_insert;
            DROP TRIGGER trg_tracks_query_projection_update;
            DROP TRIGGER trg_tracks_query_projection_delete;",
            )
            .unwrap();
            initialize_schema(&c).unwrap();
            for table in ["tracks", "track_query_projection"] {
                let values:(String,f64,i64,i64,i64)=c.query_row(&format!("SELECT artist,duration,file_size,sample_rate,bit_depth FROM {table} WHERE id='r4-upgrade'"),[],|row|Ok((row.get(0)?,row.get(1)?,row.get(2)?,row.get(3)?,row.get(4)?))).unwrap();
                assert_eq!(
                    values,
                    ("Canonical".into(), 1.5, 42, 96000, 24),
                    "v1 and its dependent projection must be repaired despite equal counts"
                );
            }
            let original: (String, String, i64, i64) = c
                .query_row(
                    "SELECT id,payload_json,updated_at,library_order FROM tracks",
                    [],
                    |row| Ok((row.get(0)?, row.get(1)?, row.get(2)?, row.get(3)?)),
                )
                .unwrap();
            assert_eq!(original, ("r4-upgrade".into(), raw, 91, 4));
            assert_eq!(
                load_json_from_connection(&c, TRACK_PROJECTION_SCHEMA_STATE_KEY).unwrap(),
                Some(Value::String("track-projection-v2".into()))
            );
            c.execute_batch("CREATE TRIGGER r4_no_repeat BEFORE UPDATE ON tracks BEGIN SELECT RAISE(ABORT,'unexpected repeated backfill'); END;").unwrap();
            initialize_schema(&c).expect("v2 reopen must not backfill again");
        }

        #[test]
        fn marker_update_failure_rolls_back_columns_and_query_state() {
            let (c, _) = fixture();
            save_json_to_connection(
                &c,
                TRACK_PROJECTION_SCHEMA_STATE_KEY,
                &Value::String("stale-r4".into()),
            )
            .unwrap();
            let tracks = snapshot(&c, "tracks");
            let query = snapshot(&c, "track_query_projection");
            let state = snapshot(&c, "app_state");
            c.execute_batch("CREATE TRIGGER r4_marker_fail BEFORE UPDATE ON app_state
            WHEN NEW.key='schema.trackProjection' BEGIN SELECT RAISE(ABORT,'independent R4 marker update fault'); END;").unwrap();
            let error = ensure_track_projection_schema(&c).unwrap_err();
            assert!(
                error.contains("independent R4 marker update fault"),
                "wrong failure: {error}"
            );
            assert!(c.is_autocommit());
            assert_eq!(
                snapshot(&c, "tracks"),
                tracks,
                "failed migration must preserve all tracks columns"
            );
            assert_eq!(snapshot(&c, "track_query_projection"), query);
            assert_eq!(snapshot(&c, "app_state"), state);
            c.execute_batch("DROP TRIGGER r4_marker_fail").unwrap();
            ensure_track_projection_schema(&c).unwrap();
            assert_eq!(
                load_json_from_connection(&c, TRACK_QUERY_PROJECTION_SCHEMA_STATE_KEY).unwrap(),
                None,
                "dependent read model must be invalidated on successful backfill"
            );
            ensure_track_query_projection_schema(&c).unwrap();
            assert!(c.is_autocommit());
        }
    }

    #[cfg(test)]
    mod rsi_r4_migration_safety {
        use super::*;
        use rusqlite::types::Value as SqlValue;

        fn rows(c: &Connection, table: &str) -> Vec<Vec<SqlValue>> {
            let mut stmt = c
                .prepare(&format!("SELECT * FROM {table} ORDER BY 1"))
                .unwrap();
            let n = stmt.column_count();
            stmt.query_map([], |row| {
                (0..n)
                    .map(|i| row.get(i))
                    .collect::<rusqlite::Result<Vec<SqlValue>>>()
            })
            .unwrap()
            .collect::<rusqlite::Result<Vec<_>>>()
            .unwrap()
        }

        #[test]
        fn malformed_json_rolls_back_and_retries() {
            let c = setup_connection();
            // This legacy-corruption fixture must bypass the newer JSON expression index,
            // which rejects malformed writes before the migration under test can run.
            c.execute_batch("DROP INDEX IF EXISTS idx_tracks_local_content_size")
                .unwrap();
            insert_track(&c, "a-valid");
            insert_track(&c, "z-broken");
            c.execute(
                "UPDATE tracks SET payload_json=?1 WHERE id='a-valid'",
                [r#"{"artist":"Canonical","duration":1.5,"future":[1,true]}"#],
            )
            .unwrap();
            c.execute(
                "UPDATE tracks SET payload_json='invalid JSON' WHERE id='z-broken'",
                [],
            )
            .unwrap();
            save_json_to_connection(
                &c,
                TRACK_PROJECTION_SCHEMA_STATE_KEY,
                &Value::String("stale-r4".into()),
            )
            .unwrap();
            let before = [
                rows(&c, "tracks"),
                rows(&c, "track_query_projection"),
                rows(&c, "app_state"),
            ];
            let error = ensure_track_projection_schema(&c).unwrap_err();
            assert!(error.contains("Failed to decode"), "wrong error: {error}");
            assert!(c.is_autocommit());
            assert_eq!(
                [
                    rows(&c, "tracks"),
                    rows(&c, "track_query_projection"),
                    rows(&c, "app_state")
                ],
                before
            );
            c.execute(
                "UPDATE tracks SET payload_json=?1 WHERE id='z-broken'",
                [r#"{"artist":"Second"}"#],
            )
            .unwrap();
            ensure_track_projection_schema(&c).unwrap();
            assert!(c.is_autocommit());
            let artist: String = c
                .query_row("SELECT artist FROM tracks WHERE id='a-valid'", [], |row| {
                    row.get(0)
                })
                .unwrap();
            assert_eq!(artist, "Canonical");
        }

        #[test]
        fn needed_migration_does_not_join_caller_transaction() {
            let c = setup_connection();
            insert_track(&c, "caller-track");
            c.execute(
                "UPDATE tracks SET payload_json=?1",
                [r#"{"artist":"Canonical"}"#],
            )
            .unwrap();
            save_json_to_connection(
                &c,
                TRACK_PROJECTION_SCHEMA_STATE_KEY,
                &Value::String("stale-r4".into()),
            )
            .unwrap();
            let before = [
                rows(&c, "tracks"),
                rows(&c, "track_query_projection"),
                rows(&c, "app_state"),
            ];
            c.execute_batch("BEGIN IMMEDIATE").unwrap();
            ensure_track_projection_schema(&c)
                .expect_err("a migration must refuse to join an existing transaction");
            assert!(!c.is_autocommit());
            assert_eq!(
                [
                    rows(&c, "tracks"),
                    rows(&c, "track_query_projection"),
                    rows(&c, "app_state")
                ],
                before
            );
            save_json_to_connection(&c, "r4.callerUsable", &Value::Bool(true)).unwrap();
            c.execute_batch("ROLLBACK").unwrap();
            ensure_track_projection_schema(&c).unwrap();
            assert!(c.is_autocommit());
        }

        #[test]
        fn literal_v2_fast_path_is_write_free_inside_caller_transaction() {
            let c = setup_connection();
            insert_track(&c, "current-track");
            save_json_to_connection(
                &c,
                TRACK_PROJECTION_SCHEMA_STATE_KEY,
                &Value::String("track-projection-v2".into()),
            )
            .unwrap();
            let before = [
                rows(&c, "tracks"),
                rows(&c, "track_query_projection"),
                rows(&c, "app_state"),
            ];
            c.execute_batch("CREATE TRIGGER r4_block_update BEFORE UPDATE ON tracks BEGIN SELECT RAISE(ABORT,'unexpected v2 data write'); END;
            CREATE TRIGGER r4_block_marker BEFORE UPDATE ON app_state WHEN NEW.key='schema.trackProjection' BEGIN SELECT RAISE(ABORT,'unexpected v2 marker write'); END;
            CREATE TRIGGER r4_block_invalidate BEFORE DELETE ON app_state WHEN OLD.key='schema.trackQueryProjection' BEGIN SELECT RAISE(ABORT,'unexpected v2 invalidation'); END;
            BEGIN IMMEDIATE;").unwrap();
            ensure_track_projection_schema(&c).unwrap();
            ensure_track_projection_schema(&c).unwrap();
            assert!(!c.is_autocommit());
            assert_eq!(
                [
                    rows(&c, "tracks"),
                    rows(&c, "track_query_projection"),
                    rows(&c, "app_state")
                ],
                before
            );
            c.execute_batch("ROLLBACK").unwrap();
        }

        #[test]
        fn empty_database_finishes_v2_migration() {
            let c = setup_connection();
            assert_eq!(
                load_json_from_connection(&c, TRACK_PROJECTION_SCHEMA_STATE_KEY).unwrap(),
                Some(Value::String("track-projection-v2".into()))
            );
            assert_eq!(
                load_json_from_connection(&c, TRACK_QUERY_PROJECTION_SCHEMA_STATE_KEY).unwrap(),
                Some(Value::String(TRACK_QUERY_PROJECTION_SCHEMA_VERSION.into()))
            );
            assert!(c.is_autocommit());
        }
    }

    #[cfg(test)]
    mod rsi_r5_independent {
        use super::*;
        use rusqlite::types::Value as SqlValue;

        fn snapshot(c: &Connection, table: &str) -> Vec<Vec<SqlValue>> {
            let mut s = c
                .prepare(&format!("SELECT * FROM {table} ORDER BY 1"))
                .unwrap();
            let n = s.column_count();
            let result = s
                .query_map([], |r| (0..n).map(|i| r.get(i)).collect())
                .unwrap()
                .collect::<Result<Vec<_>, _>>()
                .unwrap();
            result
        }
        fn fixture() -> (Connection, usize) {
            let c = Connection::open_in_memory().unwrap();
            initialize_schema(&c).unwrap();
            let mut ids = (0..1025)
                .rev()
                .map(|i| format!("id-{i:05}"))
                .collect::<Vec<_>>();
            ids.extend([
                "".into(),
                "\0edge".into(),
                "音乐/曲目".into(),
                "zzzz".into(),
            ]);
            let tx = c.unchecked_transaction().unwrap();
            for (order, id) in ids.iter().enumerate() {
                let raw = serde_json::json!({"artist":22,"duration":"bad","fileSize":-1,"size":99,
                "bitrate":true,"sampleRate":44100,"bitDepth":24,"future":{"id":id,"order":order}})
                .to_string();
                tx.execute("INSERT INTO tracks(id,library_id,library_order,imported_at_text,is_favorite,title,
                display_title,file_name,format,payload_json,updated_at,artist,duration,file_size)
                VALUES(?1,'lib',?2,'old',0,'T','D','x.flac','FLAC',?3,91,'WRONG',-99,-99)",
                params![id,order as i64,raw]).unwrap();
            }
            save_json_to_connection(
                &tx,
                TRACK_PROJECTION_SCHEMA_STATE_KEY,
                &Value::String("track-projection-v1".into()),
            )
            .unwrap();
            tx.commit().unwrap();
            (c, ids.len())
        }

        #[test]
        fn all_ids_and_late_failure_keep_atomicity_across_batches() {
            let (c, count) = fixture();
            let before_tracks = snapshot(&c, "tracks");
            let before_query = snapshot(&c, "track_query_projection");
            let before_state = snapshot(&c, "app_state");
            // This id sorts after the 1025 numbered rows. Empty and embedded-NUL ids
            // are also present, to detect sentinel-based or lossy pagination.
            c.execute_batch(
                "CREATE TRIGGER r5_external_late_fail BEFORE UPDATE ON tracks
            WHEN NEW.id='zzzz' BEGIN SELECT RAISE(ABORT,'r5-external-late-failure'); END;",
            )
            .unwrap();
            let error = ensure_track_projection_schema(&c).unwrap_err();
            assert!(error.contains("r5-external-late-failure"), "{error}");
            assert!(c.is_autocommit());
            assert_eq!(snapshot(&c, "tracks"), before_tracks);
            assert_eq!(snapshot(&c, "track_query_projection"), before_query);
            assert_eq!(snapshot(&c, "app_state"), before_state);
            c.execute_batch("DROP TRIGGER r5_external_late_fail")
                .unwrap();
            initialize_schema(&c).unwrap();
            assert!(c.is_autocommit());
            let valid: i64 = c
                .query_row(
                    "SELECT count(*) FROM tracks WHERE artist='' AND duration=0
            AND file_size=99 AND bitrate=0 AND sample_rate=44100 AND bit_depth=24",
                    [],
                    |r| r.get(0),
                )
                .unwrap();
            assert_eq!(valid, count as i64);
            let after = snapshot(&c, "tracks");
            // Existing columns before the 12 projection additions include the raw
            // payload, ordering and timestamp; compare by discovered column names.
            let mut s=c.prepare("SELECT id,library_id,library_order,payload_json,updated_at FROM tracks ORDER BY id").unwrap();
            let names = c
                .prepare("SELECT * FROM tracks")
                .unwrap()
                .column_names()
                .iter()
                .map(|s| s.to_string())
                .collect::<Vec<_>>();
            for name in [
                "id",
                "library_id",
                "library_order",
                "payload_json",
                "updated_at",
            ] {
                let i = names.iter().position(|n| n == name).unwrap();
                assert_eq!(
                    before_tracks.iter().map(|r| &r[i]).collect::<Vec<_>>(),
                    after.iter().map(|r| &r[i]).collect::<Vec<_>>()
                );
            }
            assert_eq!(
                s.query_map([], |r| r.get::<_, String>(0)).unwrap().count(),
                count
            );
            let q:i64=c.query_row("SELECT count(*) FROM track_query_projection WHERE artist='' AND duration=0 AND file_size=99",[],|r|r.get(0)).unwrap();
            assert_eq!(q, count as i64);
        }

        #[test]
        fn canonical_v1_row_does_not_fire_update_trigger() {
            let c = Connection::open_in_memory().unwrap();
            initialize_schema(&c).unwrap();
            c.execute("INSERT INTO tracks(id,library_id,library_order,imported_at_text,is_favorite,title,display_title,
            file_name,format,payload_json,updated_at) VALUES('canonical','lib',0,'old',0,'T','D','x','FLAC','{}',91)",[]).unwrap();
            save_json_to_connection(
                &c,
                TRACK_PROJECTION_SCHEMA_STATE_KEY,
                &Value::String("track-projection-v1".into()),
            )
            .unwrap();
            c.execute_batch(
                "CREATE TRIGGER r5_external_no_rewrite BEFORE UPDATE ON tracks
            BEGIN SELECT RAISE(ABORT,'r5-unnecessary-write'); END;",
            )
            .unwrap();
            initialize_schema(&c)
                .expect("canonical columns should avoid an UPDATE, while completing v2 migration");
            assert_eq!(
                load_json_from_connection(&c, TRACK_PROJECTION_SCHEMA_STATE_KEY).unwrap(),
                Some(Value::String("track-projection-v2".into()))
            );
            assert_eq!(
                load_json_from_connection(&c, TRACK_QUERY_PROJECTION_SCHEMA_STATE_KEY).unwrap(),
                Some(Value::String(TRACK_QUERY_PROJECTION_SCHEMA_VERSION.into()))
            );
        }
    }
}
