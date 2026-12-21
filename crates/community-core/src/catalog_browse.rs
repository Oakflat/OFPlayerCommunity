//! Lightweight browse metadata kept in sync with catalog writes, without loading artwork payloads.
use rusqlite::{Connection, OptionalExtension};

/// Older metadata editors patch the display artist only. Reconcile unchanged old credits
/// in that case, while preserving a caller's explicit structured-credit update.
pub(crate) fn reconcile_artist_edit<'a>(
    connection: &Connection,
    record: &'a serde_json::Value,
) -> Result<std::borrow::Cow<'a, serde_json::Value>, String> {
    use serde_json::{json, Value};
    use std::borrow::Cow;
    let Some(credits) = record.get("artists").and_then(Value::as_array) else {
        return Ok(Cow::Borrowed(record));
    };
    let display = record.get("artist").and_then(Value::as_str).unwrap_or("");
    if credits
        .iter()
        .filter_map(Value::as_str)
        .collect::<Vec<_>>()
        .join(", ")
        == display
    {
        return Ok(Cow::Borrowed(record));
    }
    let previous: Option<(String, Option<String>)> = connection
        .query_row(
            "SELECT artist,json_extract(payload_json,'$.artists') FROM tracks WHERE id=?1",
            [record.get("id").and_then(Value::as_str).unwrap_or("")],
            |row| Ok((row.get(0)?, row.get(1)?)),
        )
        .optional()
        .map_err(|error| format!("Failed to reconcile artist edit: {error}"))?;
    if let Some((artist, Some(previous_credits))) = previous {
        if artist != display
            && serde_json::from_str::<Value>(&previous_credits)
                .ok()
                .as_ref()
                == record.get("artists")
        {
            let mut updated = record.clone();
            updated["artists"] = json!(artist_names([display]));
            return Ok(Cow::Owned(updated));
        }
    }
    Ok(Cow::Borrowed(record))
}

pub(crate) fn initialize(connection: &Connection) -> Result<(), String> {
    let exists: bool = connection.query_row(
        "SELECT EXISTS(SELECT 1 FROM sqlite_master WHERE type='table' AND name='track_browse_metadata')",
        [], |row| row.get(0),
    ).map_err(|e| format!("Failed to inspect browse metadata: {e}"))?;
    let has_created = exists
        && connection
            .prepare("PRAGMA table_info(track_browse_metadata)")
            .and_then(|mut statement| {
                statement
                    .query_map([], |row| row.get::<_, String>(1))?
                    .collect::<Result<Vec<_>, _>>()
            })
            .map_err(|e| format!("Failed to inspect browse columns: {e}"))?
            .iter()
            .any(|name| name == "created_at_ms");
    if !has_created {
        // A savepoint also works when schema initialization is called inside a migration transaction.
        connection.execute_batch("SAVEPOINT browse_metadata;
        CREATE TABLE IF NOT EXISTS track_browse_metadata (
            track_id TEXT PRIMARY KEY NOT NULL,
            artists_json TEXT NOT NULL,
            added_at_ms INTEGER,
            modified_at_ms INTEGER
        );
        ALTER TABLE track_browse_metadata ADD COLUMN created_at_ms INTEGER;
        DROP TRIGGER IF EXISTS insert_track_browse_metadata;
        DROP TRIGGER IF EXISTS update_track_browse_metadata;
        DROP TRIGGER IF EXISTS delete_track_browse_metadata;
        CREATE TRIGGER insert_track_browse_metadata AFTER INSERT ON tracks WHEN json_valid(NEW.payload_json) BEGIN
            INSERT INTO track_browse_metadata (track_id,artists_json,added_at_ms,modified_at_ms,created_at_ms) VALUES (
                NEW.id,
                CASE WHEN json_type(NEW.payload_json,'$.artists')='array'
                    AND json_array_length(NEW.payload_json,'$.artists')>0
                    THEN json_extract(NEW.payload_json,'$.artists')
                    ELSE json_array(COALESCE(NULLIF(trim(NEW.artist),''),NULLIF(trim(NEW.album_artist),''),'未知艺术家')) END,
                CAST((julianday(NEW.imported_at_text)-2440587.5)*86400000 AS INTEGER),
                json_extract(NEW.payload_json,'$.modifiedAtMs'),json_extract(NEW.payload_json,'$.createdAtMs'))
            ON CONFLICT(track_id) DO UPDATE SET artists_json=excluded.artists_json,
                added_at_ms=excluded.added_at_ms,modified_at_ms=excluded.modified_at_ms,
                created_at_ms=COALESCE(excluded.created_at_ms,track_browse_metadata.created_at_ms);
        END;
        CREATE TRIGGER update_track_browse_metadata AFTER UPDATE ON tracks WHEN json_valid(NEW.payload_json) BEGIN
            INSERT INTO track_browse_metadata (track_id,artists_json,added_at_ms,modified_at_ms,created_at_ms) VALUES (
                NEW.id,
                CASE WHEN json_type(NEW.payload_json,'$.artists')='array'
                    AND json_array_length(NEW.payload_json,'$.artists')>0
                    THEN json_extract(NEW.payload_json,'$.artists')
                    ELSE json_array(COALESCE(NULLIF(trim(NEW.artist),''),NULLIF(trim(NEW.album_artist),''),'未知艺术家')) END,
                CAST((julianday(NEW.imported_at_text)-2440587.5)*86400000 AS INTEGER),
                json_extract(NEW.payload_json,'$.modifiedAtMs'),json_extract(NEW.payload_json,'$.createdAtMs'))
            ON CONFLICT(track_id) DO UPDATE SET artists_json=excluded.artists_json,
                added_at_ms=excluded.added_at_ms,modified_at_ms=excluded.modified_at_ms,
                created_at_ms=COALESCE(excluded.created_at_ms,track_browse_metadata.created_at_ms);
        END;
        CREATE TRIGGER delete_track_browse_metadata AFTER DELETE ON tracks BEGIN
            DELETE FROM track_browse_metadata WHERE track_id=OLD.id;
        END;
        INSERT OR IGNORE INTO track_browse_metadata (track_id,artists_json,added_at_ms,modified_at_ms)
            SELECT id,
                CASE WHEN json_type(payload_json,'$.artists')='array' AND json_array_length(payload_json,'$.artists')>0
                    THEN json_extract(payload_json,'$.artists')
                    ELSE json_array(COALESCE(NULLIF(trim(artist),''),NULLIF(trim(album_artist),''),'未知艺术家')) END,
                CAST((julianday(imported_at_text)-2440587.5)*86400000 AS INTEGER),
                json_extract(payload_json,'$.modifiedAtMs') FROM tracks WHERE json_valid(payload_json);
        RELEASE browse_metadata;")
        .map_err(|error| {
            let _ = connection.execute_batch("ROLLBACK TO browse_metadata; RELEASE browse_metadata;");
            format!("Failed to initialize browse metadata: {error}")
        })?;
    }
    // Keep original creation dates even when metadata is refreshed or the source disappears.
    let missing = connection.prepare("SELECT t.id,json_extract(t.payload_json,'$.source.originPath'),json_extract(t.payload_json,'$.source.path'),COALESCE(b.modified_at_ms,b.added_at_ms),json_extract(t.payload_json,'$.createdAtMs') FROM main.tracks t JOIN track_browse_metadata b ON b.track_id=t.id WHERE b.created_at_ms IS NULL AND json_valid(t.payload_json)")
        .and_then(|mut statement| statement.query_map([], |row| Ok((row.get::<_,String>(0)?,row.get::<_,Option<String>>(1)?,row.get::<_,Option<String>>(2)?,row.get::<_,Option<i64>>(3)?,row.get::<_,Option<i64>>(4)?)))?.collect::<Result<Vec<_>,_>>())
        .map_err(|e| format!("Failed to load file creation dates: {e}"))?;
    for (id, origin, path, fallback, recorded) in missing {
        let created = recorded
            .or_else(|| {
                origin
                    .as_deref()
                    .filter(|s| !s.trim().is_empty())
                    .and_then(|s| created_at_ms(std::path::Path::new(s)))
            })
            .or_else(|| {
                path.as_deref()
                    .and_then(|s| created_at_ms(std::path::Path::new(s)))
            })
            .or(fallback);
        connection
            .execute(
                "UPDATE track_browse_metadata SET created_at_ms=?1 WHERE track_id=?2",
                rusqlite::params![created, id],
            )
            .map_err(|e| format!("Failed to backfill file creation date: {e}"))?;
    }
    strip_redundant_display_titles(connection)?;
    Ok(())
}

fn strip_redundant_display_titles(connection: &Connection) -> Result<(), String> {
    let result = (|| -> rusqlite::Result<()> {
        connection.execute_batch("SAVEPOINT strip_display_title")?;
        let done: bool = connection.query_row("SELECT EXISTS(SELECT 1 FROM app_state WHERE key='migration:strip_redundant_display_title_v1')", [], |row| row.get(0))?;
        if !done {
            let candidates = connection.prepare("SELECT id,title,display_title,artist,payload_json FROM tracks WHERE title!='' AND substr(display_title,1,length(title)+3)=title || ' - ' AND json_valid(payload_json)")?
                .query_map([], |row| Ok((row.get::<_,String>(0)?,row.get::<_,String>(1)?,row.get::<_,String>(2)?,row.get::<_,String>(3)?,row.get::<_,String>(4)?)))?
                .collect::<rusqlite::Result<Vec<_>>>()?;
            for (id, title, display, artist, payload) in candidates {
                let suffix = &display[title.len() + 3..];
                let payload: serde_json::Value = serde_json::from_str(&payload).unwrap_or_default();
                let raw = payload
                    .get("artist")
                    .and_then(serde_json::Value::as_str)
                    .unwrap_or("");
                let credits = artist_names([artist.as_str(), raw]);
                let legacy = artist_names([suffix]);
                // Old credits may already have been normalized from ';' or '/' to ', '.
                // Only remove a suffix that still represents exactly the same artists.
                let equivalent = !legacy.is_empty()
                    && credits.len() == legacy.len()
                    && credits
                        .iter()
                        .zip(&legacy)
                        .all(|(left, right)| left.to_lowercase() == right.to_lowercase());
                if (!artist.is_empty() && suffix == artist)
                    || (!raw.is_empty() && suffix == raw)
                    || equivalent
                {
                    connection.execute("UPDATE tracks SET display_title=title,payload_json=json_set(payload_json,'$.displayTitle',title) WHERE id=?1", [id])?;
                }
            }
            connection.execute("INSERT INTO app_state(key,value_json,updated_at) VALUES('migration:strip_redundant_display_title_v1','true',unixepoch())", [])?;
        }
        connection.execute_batch("RELEASE strip_display_title")
    })();
    result.map_err(|error| {
        let _ = connection
            .execute_batch("ROLLBACK TO strip_display_title; RELEASE strip_display_title;");
        format!("Failed to migrate display titles: {error}")
    })
}

pub(crate) fn text_key(value: &str) -> String {
    let normalized = icu_normalizer::ComposingNormalizerBorrowed::new_nfkc().normalize(value);
    normalized
        .split_whitespace()
        .collect::<Vec<_>>()
        .join(" ")
        .to_lowercase()
}

/// Protect known band names before splitting legacy, unstructured credits.
pub(crate) fn artist_names<'a>(values: impl IntoIterator<Item = &'a str>) -> Vec<String> {
    const BANDS: &[&str] = &[
        "Crosby, Stills, Nash & Young",
        "Daryl Hall & John Oates",
        "Earth, Wind & Fire",
        "Tyler, The Creator",
        "Simon & Garfunkel",
        "Hall & Oates",
        "Crosby, Stills & Nash",
        "Emerson, Lake & Palmer",
        "Blood, Sweat & Tears",
        "Kool & The Gang",
        "Peter, Paul and Mary",
        "Belle & Sebastian",
        "Angus & Julia Stone",
        "Coheed & Cambria",
        "Mumford & Sons",
        "Tegan & Sara",
        "Brooks & Dunn",
        "Penn & Teller",
        "2CELLOS",
        "AC/DC",
    ];
    let mut names: Vec<String> = Vec::new();
    for value in values {
        let value = value.trim();
        if value.is_empty() {
            continue;
        }
        // Ordinary multi-word solo credits have no separators to protect.
        let ascii = value.to_ascii_lowercase();
        if !value.contains([';', '；', '、', '/', ',', '&', '×', '\0'])
            && ![" feat. ", " feat ", " ft. ", " ft ", " featuring "]
                .iter()
                .any(|sep| ascii.contains(sep))
        {
            if !names.iter().any(|name| text_key(name) == text_key(value)) {
                names.push(value.to_owned());
            }
            continue;
        }
        let mut protected = value.to_string();
        for (index, band) in BANDS.iter().enumerate() {
            let mut from = 0;
            while let Some(relative) = protected[from..]
                .to_ascii_lowercase()
                .find(&band.to_ascii_lowercase())
            {
                let start = from + relative;
                let end = start + band.len();
                if (start == 0
                    || !protected[..start]
                        .chars()
                        .next_back()
                        .is_some_and(char::is_alphanumeric))
                    && (end == protected.len()
                        || !protected[end..]
                            .chars()
                            .next()
                            .is_some_and(char::is_alphanumeric))
                {
                    let token = format!("\u{e000}{index}\u{e001}");
                    protected.replace_range(start..end, &token);
                    from = start + token.len();
                } else {
                    from = end;
                }
            }
        }
        for separator in [
            " & ",
            " feat. ",
            " feat ",
            " ft. ",
            " ft ",
            " featuring ",
            " × ",
        ] {
            while let Some(start) = protected.to_ascii_lowercase().find(separator) {
                protected.replace_range(start..start + separator.len(), ";");
            }
        }
        for part in protected
            .split(['\0', ';', '；', '、', '/', ','])
            .map(str::trim)
            .filter(|v| !v.is_empty())
        {
            let mut name = part.to_string();
            for (index, band) in BANDS.iter().enumerate() {
                name = name.replace(&format!("\u{e000}{index}\u{e001}"), band);
            }
            if !names
                .iter()
                .any(|existing: &String| text_key(existing) == text_key(&name))
            {
                names.push(name);
            }
        }
    }
    names
}

pub(crate) fn created_at_ms(path: &std::path::Path) -> Option<i64> {
    let metadata = std::fs::metadata(path).ok()?;
    metadata
        .created()
        .or_else(|_| metadata.modified())
        .ok()?
        .duration_since(std::time::UNIX_EPOCH)
        .ok()?
        .as_millis()
        .try_into()
        .ok()
}

pub(crate) fn modified_at_ms(path: &std::path::Path) -> Option<i64> {
    std::fs::metadata(path)
        .ok()?
        .modified()
        .ok()?
        .duration_since(std::time::UNIX_EPOCH)
        .ok()?
        .as_millis()
        .try_into()
        .ok()
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn artist_credits_keep_band_names_and_deduplicate() {
        assert_eq!(
            artist_names(["AC/DC", "Earth, Wind & Fire", "Alice; Bob\0alice"]),
            ["AC/DC", "Earth, Wind & Fire", "Alice", "Bob"]
        );
    }

    #[test]
    fn legacy_credits_split_collaborations_without_splitting_bands() {
        assert_eq!(
            artist_names([
                "ac/dc / Alice FEAT. Bob & Élodie；élodie、Carol × Dave",
                "Tyler, The Creator; Simon & Garfunkel"
            ]),
            [
                "AC/DC",
                "Alice",
                "Bob",
                "Élodie",
                "Carol",
                "Dave",
                "Tyler, The Creator",
                "Simon & Garfunkel"
            ]
        );
    }

    #[test]
    fn browse_upgrade_preserves_custom_titles_and_creation_dates() {
        let db = Connection::open_in_memory().unwrap();
        db.execute_batch("CREATE TABLE app_state(key TEXT PRIMARY KEY,value_json TEXT,updated_at INTEGER);
            CREATE TABLE tracks(id TEXT PRIMARY KEY,title TEXT,display_title TEXT,artist TEXT,album_artist TEXT,imported_at_text TEXT,payload_json TEXT);
            INSERT INTO tracks VALUES('auto','Song','Song - Alice','Alice','','2020-01-01','{\"artist\":\"Alice\",\"createdAtMs\":42}');
            INSERT INTO tracks VALUES('custom','Song','My mix','Alice','','2020-01-01','{}');
            INSERT INTO tracks VALUES('legacy','Duet','Duet - Alice / Bob','Alice, Bob','','2020-01-01','{\"artist\":\"Alice, Bob\"}');
            CREATE TABLE track_browse_metadata(track_id TEXT PRIMARY KEY,artists_json TEXT,added_at_ms INTEGER,modified_at_ms INTEGER);
            INSERT INTO track_browse_metadata VALUES('auto','[\"Alice\"]',100,200);").unwrap();
        initialize(&db).unwrap();
        initialize(&db).unwrap();
        assert_eq!(
            db.query_row(
                "SELECT display_title FROM tracks WHERE id='auto'",
                [],
                |r| r.get::<_, String>(0)
            )
            .unwrap(),
            "Song"
        );
        assert_eq!(
            db.query_row(
                "SELECT json_extract(payload_json,'$.displayTitle') FROM tracks WHERE id='auto'",
                [],
                |r| r.get::<_, String>(0)
            )
            .unwrap(),
            "Song"
        );
        assert_eq!(
            db.query_row(
                "SELECT display_title FROM tracks WHERE id='custom'",
                [],
                |r| r.get::<_, String>(0)
            )
            .unwrap(),
            "My mix"
        );
        assert_eq!(
            db.query_row(
                "SELECT display_title FROM tracks WHERE id='legacy'",
                [],
                |r| r.get::<_, String>(0)
            )
            .unwrap(),
            "Duet"
        );
        db.execute("UPDATE tracks SET payload_json='{}' WHERE id='auto'", [])
            .unwrap();
        assert_eq!(
            db.query_row(
                "SELECT created_at_ms FROM track_browse_metadata WHERE track_id='auto'",
                [],
                |r| r.get::<_, i64>(0)
            )
            .unwrap(),
            42
        );
        db.execute("INSERT INTO tracks VALUES('new','New','New','','','2021-01-01','{\"createdAtMs\":77}')", []).unwrap();
        assert_eq!(
            db.query_row(
                "SELECT created_at_ms FROM track_browse_metadata WHERE track_id='new'",
                [],
                |r| r.get::<_, i64>(0)
            )
            .unwrap(),
            77
        );
    }
}
