//! Rebuildable local-file identities. No filesystem work runs during schema migration.
use rusqlite::{params, Connection, OptionalExtension};
use serde::Serialize;
use serde_json::{json, Value};
use std::{
    collections::{HashMap, HashSet},
    fs::{File, OpenOptions},
    io,
    path::Path,
    sync::atomic::{AtomicBool, Ordering},
    time::UNIX_EPOCH,
};

/// One database-only recovery point before upgrading an existing populated
/// catalog. VACUUM INTO includes committed WAL pages; no source files are moved.
pub(crate) fn backup_before_schema(connection: &Connection) -> Result<(), String> {
    let needs_backup: bool = connection.query_row(
        "SELECT EXISTS(SELECT 1 FROM sqlite_master WHERE type='table' AND name='tracks')
         AND NOT EXISTS(SELECT 1 FROM sqlite_master WHERE type='table' AND name='local_file_tracking')",
        [], |r| r.get(0)).map_err(|e| e.to_string())?;
    if !needs_backup {
        return Ok(());
    }
    let populated: bool = connection
        .query_row("SELECT EXISTS(SELECT 1 FROM tracks)", [], |r| r.get(0))
        .map_err(|e| e.to_string())?;
    if !populated {
        return Ok(());
    }
    let Some(path) = connection.path().filter(|p| !p.is_empty()) else {
        return Ok(());
    };
    let backup = Path::new(path).with_extension("before-file-tracking.sqlite3");
    if backup.exists() {
        return Ok(());
    }
    let staging = backup.with_extension(format!("{}.tmp", uuid::Uuid::new_v4()));
    let outcome = (|| {
        connection
            .execute("VACUUM INTO ?1", [staging.to_string_lossy().as_ref()])
            .map_err(|e| e.to_string())?;
        let snapshot =
            Connection::open_with_flags(&staging, rusqlite::OpenFlags::SQLITE_OPEN_READ_ONLY)
                .map_err(|e| e.to_string())?;
        let check: String = snapshot
            .query_row("PRAGMA integrity_check", [], |r| r.get(0))
            .map_err(|e| e.to_string())?;
        if check != "ok" {
            return Err("File tracking backup integrity check failed.".to_string());
        }
        drop(snapshot);
        std::fs::rename(&staging, &backup).map_err(|e| e.to_string())
    })();
    if outcome.is_err() {
        let _ = std::fs::remove_file(&staging);
    }
    outcome.map_err(|e| format!("Could not back up the catalog before adding file tracking: {e}"))
}

#[derive(Clone, Debug, PartialEq, Eq)]
pub(crate) struct Fingerprint {
    pub(crate) bytes: i64,
    pub(crate) modified: String,
    pub(crate) sha: String,
}

enum RowCheck {
    Unchanged,
    Changed(Fingerprint),
    Missing,
    Unreadable,
}

#[derive(Default, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct TrackingReport {
    pub incomplete: bool,
    pub relinked_count: usize,
    pub untracked_missing_count: usize,
    pub unresolved_missing_count: usize,
    pub ambiguous_count: usize,
    pub unreadable_count: usize,
}

impl TrackingReport {
    pub fn decorate(&self, mut payload: Value) -> Value {
        payload["fileTracking"] = json!(self);
        payload
    }
}

fn key(path: &str) -> String {
    path.replace('/', "\\").to_lowercase()
}
pub(crate) fn stamp(metadata: &std::fs::Metadata) -> Option<(i64, String)> {
    if !metadata.is_file() {
        return None;
    }
    Some((
        metadata.len().try_into().ok()?,
        metadata
            .modified()
            .ok()?
            .duration_since(UNIX_EPOCH)
            .ok()?
            .as_nanos()
            .to_string(),
    ))
}
fn missing(path: &str) -> bool {
    matches!(std::fs::metadata(path), Err(e) if e.kind() == std::io::ErrorKind::NotFound)
}

pub(crate) fn open_read_locked(path: &Path) -> io::Result<File> {
    let mut options = OpenOptions::new();
    options.read(true);
    // Prevent a tag writer or rename from changing the file during hashing.
    #[cfg(windows)]
    {
        use std::os::windows::fs::OpenOptionsExt;
        options.share_mode(1);
    }
    options.open(path)
}

fn fingerprint(path: &str, cancel: &AtomicBool) -> Option<(Fingerprint, File)> {
    if cancel.load(Ordering::Relaxed) {
        return None;
    }
    let file = open_read_locked(Path::new(path)).ok()?;
    let (bytes, modified) = stamp(&file.metadata().ok()?)?;
    let sha = crate::fast_index::stream_sha256(&file, bytes as u64, cancel).ok()?;
    if stamp(&file.metadata().ok()?)? != (bytes, modified.clone()) {
        return None;
    }
    Some((
        Fingerprint {
            bytes,
            modified,
            sha,
        },
        file,
    ))
}

struct Row {
    id: String,
    path: String,
    tracked: Option<Fingerprint>,
}

/// Runs on the import worker, outside a SQLite write transaction while hashing.
/// Only a unique missing-record/content pair is eligible for a path replacement.
#[cfg(test)]
pub(crate) fn reconcile(
    connection: &mut Connection,
    library: &str,
    discovered: &[String],
    cancel: &AtomicBool,
    progress: impl FnMut(usize, usize, &str),
) -> Result<TrackingReport, String> {
    reconcile_scanned(
        connection,
        library,
        discovered,
        &Default::default(),
        cancel,
        progress,
    )
}

pub(crate) fn reconcile_scanned(
    connection: &mut Connection,
    library: &str,
    discovered: &[String],
    scanned: &crate::fast_index::ScanStats,
    cancel: &AtomicBool,
    mut progress: impl FnMut(usize, usize, &str),
) -> Result<TrackingReport, String> {
    let rows = {
        let mut statement = connection
            .prepare(
                "SELECT t.id, json_extract(t.payload_json,'$.source.path'),
            f.source_path, f.byte_length, f.modified_ns, f.sha256 FROM tracks t
            LEFT JOIN local_file_tracking f ON f.track_id=t.id
            WHERE t.library_id=?1 AND json_extract(t.payload_json,'$.source.kind')='native-file'
            AND json_extract(t.payload_json,'$.source.indexed')=1",
            )
            .map_err(|e| e.to_string())?;
        let records = statement
            .query_map([library], |row| {
                let path: String = row.get(1)?;
                let saved: Option<String> = row.get(2)?;
                let tracked = if saved.as_deref() == Some(path.as_str()) {
                    Some(Fingerprint {
                        bytes: row.get(3)?,
                        modified: row.get(4)?,
                        sha: row.get(5)?,
                    })
                } else {
                    None
                };
                Ok(Row {
                    id: row.get(0)?,
                    path,
                    tracked,
                })
            })
            .map_err(|e| e.to_string())?;
        records
            .collect::<Result<Vec<_>, _>>()
            .map_err(|e| e.to_string())?
    };
    let mut report = TrackingReport::default();
    let mut missing_by_hash: HashMap<(i64, String), Vec<&Row>> = HashMap::new();
    let mut refreshed = Vec::new();
    let total = rows.len() + discovered.len();
    let results = crate::fast_index::parallel_map(
        &rows,
        cancel,
        |_: &mut (), index, row| {
            // A scan entry may outlive a rename. A matching live stamp needs no file open.
            let result = std::fs::metadata(&row.path).map(|metadata| stamp(&metadata));
            let check = match result {
                Ok(Some((size, time))) => {
                    if row
                        .tracked
                        .as_ref()
                        .is_some_and(|f| f.bytes == size && f.modified == time)
                    {
                        RowCheck::Unchanged
                    } else {
                        fingerprint(&row.path, cancel)
                            .map(|(identity, _)| RowCheck::Changed(identity))
                            .unwrap_or(RowCheck::Unreadable)
                    }
                }
                Err(error) if error.kind() == io::ErrorKind::NotFound => RowCheck::Missing,
                _ => RowCheck::Unreadable,
            };
            (index, check)
        },
        |processed, _, (index, _)| progress(processed, total, &rows[*index].path),
    );
    for (index, check) in results {
        let row = &rows[index];
        match check {
            RowCheck::Missing => {
                if let Some(saved) = &row.tracked {
                    missing_by_hash
                        .entry((saved.bytes, saved.sha.clone()))
                        .or_default()
                        .push(row);
                } else {
                    report.untracked_missing_count += 1;
                }
            }
            RowCheck::Changed(identity) => refreshed.push((row, identity)),
            RowCheck::Unreadable => report.unreadable_count += 1,
            RowCheck::Unchanged => {}
        }
    }

    // Hold matching handles through commit, denying replacement and tag
    // writes on Windows. Nonmatching handles close inside the worker.
    type OpenCandidates = HashMap<(i64, String), Vec<(String, Fingerprint, File)>>;
    let mut candidates = OpenCandidates::new();
    if !missing_by_hash.is_empty() {
        let mut known: HashSet<_> = rows
            .iter()
            .map(|row| crate::fast_index::scan_key(&row.path))
            .collect();
        let missing_sizes = missing_by_hash
            .keys()
            .map(|(size, _)| *size)
            .collect::<HashSet<_>>();
        let eligible: Vec<_> = discovered
            .iter()
            .filter(|path| {
                let key = crate::fast_index::scan_key(path);
                known.insert(key.clone())
                    && scanned
                        .get(&key)
                        .and_then(|entry| entry.stamp.clone())
                        .or_else(|| std::fs::metadata(path).ok().and_then(|m| stamp(&m)))
                        .is_some_and(|(size, _)| missing_sizes.contains(&size))
            })
            .collect();
        let results = crate::fast_index::parallel_map(
            &eligible,
            cancel,
            |_: &mut (), index, path| {
                let candidate = fingerprint(path, cancel).map(|(identity, file)| {
                    let hash = (identity.bytes, identity.sha.clone());
                    missing_by_hash
                        .contains_key(&hash)
                        .then_some((hash, identity, file))
                });
                (index, candidate)
            },
            |processed, _, (index, _)| progress(rows.len() + processed, total, eligible[*index]),
        );
        for (index, candidate) in results {
            match candidate {
                Some(Some((hash, identity, file))) => {
                    candidates.entry(hash).or_default().push((
                        eligible[index].clone(),
                        identity,
                        file,
                    ));
                }
                Some(None) => {}
                None => report.unreadable_count += 1,
            }
        }
    }
    if cancel.load(Ordering::Relaxed) {
        return Ok(TrackingReport::default());
    }
    report.unresolved_missing_count =
        report.untracked_missing_count + missing_by_hash.values().map(Vec::len).sum::<usize>();
    if refreshed.is_empty() && candidates.is_empty() {
        return Ok(report);
    }
    let transaction = connection.transaction().map_err(|e| e.to_string())?;
    // Re-read the current row inside the transaction so metadata edited while
    // hashing is preserved. No artwork, relations or history is rewritten.
    for (hash, old) in missing_by_hash {
        let Some(found) = candidates.get(&hash) else {
            continue;
        };
        if old.len() != 1 || found.len() != 1 {
            report.ambiguous_count += old.len();
            continue;
        }
        let row = old[0];
        let (new_path, identity, held_file) = &found[0];
        if !missing(&row.path) {
            continue;
        }
        if held_file.metadata().ok().and_then(|m| stamp(&m))
            != Some((identity.bytes, identity.modified.clone()))
        {
            continue;
        }
        let current: Option<String> = transaction
            .query_row(
                "SELECT payload_json FROM tracks WHERE id=?1 AND library_id=?2",
                params![row.id, library],
                |r| r.get(0),
            )
            .optional()
            .map_err(|e| e.to_string())?;
        let Some(current) = current else {
            continue;
        };
        let mut record: Value = serde_json::from_str(&current).map_err(|e| e.to_string())?;
        if record["source"]["path"].as_str() != Some(row.path.as_str())
            || record["source"]["kind"].as_str() != Some("native-file")
            || record["source"]["indexed"].as_bool() != Some(true)
        {
            continue;
        }
        let occupied: bool = transaction.query_row(
            "SELECT EXISTS(SELECT 1 FROM tracks WHERE library_id=?1 AND lower(replace(json_extract(payload_json,'$.source.path'), '/', char(92)))=?2)",
            params![library, key(new_path)], |r| r.get(0)).map_err(|e| e.to_string())?;
        if occupied {
            continue;
        }
        record["source"]["path"] = json!(new_path);
        record["source"]["originPath"] = json!(new_path);
        let file_name = Path::new(new_path)
            .file_name()
            .unwrap_or_default()
            .to_string_lossy()
            .to_string();
        record["fileName"] = json!(file_name);
        transaction
            .execute(
                "UPDATE tracks SET payload_json=?1,file_name=?2,updated_at=?3 WHERE id=?4",
                params![
                    record.to_string(),
                    file_name,
                    crate::db_helpers::current_unix_timestamp(),
                    row.id
                ],
            )
            .map_err(|e| e.to_string())?;
        save(&transaction, &row.id, new_path, identity)?;
        report.relinked_count += 1;
    }
    for (row, identity) in refreshed {
        let unchanged: bool = transaction.query_row(
            "SELECT EXISTS(SELECT 1 FROM tracks WHERE id=?1 AND library_id=?2 AND json_extract(payload_json,'$.source.path')=?3)",
            params![row.id, library, row.path], |r| r.get(0)).map_err(|e| e.to_string())?;
        if unchanged {
            save(&transaction, &row.id, &row.path, &identity)?;
        }
    }
    if cancel.load(Ordering::Relaxed) {
        return Ok(TrackingReport::default());
    }
    if report.relinked_count > 0 {
        crate::desktop_state::bump_state_revisions_in_connection(
            &transaction,
            &["revision.catalog", "revision.navigation"],
        )?;
    }
    transaction.commit().map_err(|e| e.to_string())?;
    report.unresolved_missing_count -= report.relinked_count;
    Ok(report)
}

pub(crate) fn save(
    connection: &Connection,
    id: &str,
    path: &str,
    identity: &Fingerprint,
) -> Result<(), String> {
    connection
        .execute(
            "INSERT INTO local_file_tracking(track_id,source_path,byte_length,modified_ns,sha256)
        VALUES(?1,?2,?3,?4,?5) ON CONFLICT(track_id) DO UPDATE SET source_path=excluded.source_path,
        byte_length=excluded.byte_length,modified_ns=excluded.modified_ns,sha256=excluded.sha256",
            params![id, path, identity.bytes, identity.modified, identity.sha],
        )
        .map_err(|e| e.to_string())?;
    Ok(())
}

/// Explicit user-selected replacement. Unlike automatic reconciliation this
/// does not infer identity from content; it preserves the selected catalog row.
pub(crate) fn relink_selected_file(
    db: &mut Connection,
    id: &str,
    previous: &str,
    path: &str,
) -> Result<Value, String> {
    if !Path::new(path).is_absolute() {
        return Err("LOCAL_FILE_UNAVAILABLE".into());
    }
    let file = File::open(path).map_err(|_| "LOCAL_FILE_UNAVAILABLE")?;
    if !file
        .metadata()
        .map_err(|_| "LOCAL_FILE_UNAVAILABLE")?
        .is_file()
    {
        return Err("LOCAL_FILE_UNAVAILABLE".into());
    }
    let tx = db.transaction().map_err(|e| e.to_string())?;
    let raw: String = tx
        .query_row("SELECT payload_json FROM tracks WHERE id=?1", [id], |r| {
            r.get(0)
        })
        .map_err(|_| "LOCAL_TRACK_CHANGED")?;
    let mut track: Value = serde_json::from_str(&raw).map_err(|e| e.to_string())?;
    if track["source"]["kind"] != "native-file"
        || track["source"]["path"].as_str() != Some(previous)
    {
        return Err("LOCAL_TRACK_CHANGED".into());
    }
    let occupied: bool = tx.query_row("SELECT EXISTS(SELECT 1 FROM tracks WHERE id<>?1 AND library_id=?2 AND lower(replace(json_extract(payload_json,'$.source.path'),'/',char(92)))=?3)",
        params![id, track["libraryId"].as_str().unwrap_or_default(), key(path)], |r| r.get(0)).map_err(|e| e.to_string())?;
    if occupied {
        return Err("LOCAL_FILE_ALREADY_INDEXED".into());
    }
    track["source"]["path"] = json!(path);
    track["source"]["originPath"] = json!(path);
    track["source"]["indexed"] = json!(true);
    let name = Path::new(path)
        .file_name()
        .unwrap_or_default()
        .to_string_lossy()
        .to_string();
    track["fileName"] = json!(name);
    tx.execute(
        "UPDATE tracks SET payload_json=?1,file_name=?2,updated_at=?3 WHERE id=?4",
        params![
            track.to_string(),
            name,
            crate::db_helpers::current_unix_timestamp(),
            id
        ],
    )
    .map_err(|e| e.to_string())?;
    tx.execute("DELETE FROM local_file_tracking WHERE track_id=?1", [id])
        .map_err(|e| e.to_string())?;
    crate::desktop_state::bump_state_revisions_in_connection(
        &tx,
        &["revision.catalog", "revision.navigation"],
    )?;
    tx.commit().map_err(|e| e.to_string())?;
    Ok(track)
}

#[cfg(test)]
#[path = "file_tracking_tests.rs"]
mod tests;
