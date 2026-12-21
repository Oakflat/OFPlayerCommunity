use crate::{
    catalog_db::upsert_tracks,
    file_tracking::{reconcile, TrackingReport},
    schema::initialize_schema,
};
use rusqlite::{params, Connection};
use serde_json::{json, Value};
use std::{
    fs,
    path::{Path, PathBuf},
    sync::atomic::{AtomicBool, Ordering},
};

struct Fixture {
    db: Connection,
    root: PathBuf,
}

#[test]
fn file_tracking_manual_relink_preserves_identity_and_rejects_conflicts() {
    let mut f = Fixture::new();
    let old = f.root.join("missing.mp3");
    let selected = f.root.join("chosen.mp3");
    fs::write(&selected, b"user selected original file").unwrap();
    f.add("original", &old);
    f.db.execute("INSERT INTO playlist_track_relations VALUES('relation','playlist','original',5,'before','{}',1)", []).unwrap();
    let before = f.record("original");
    let result = crate::file_tracking::relink_selected_file(
        &mut f.db,
        "original",
        &old.to_string_lossy(),
        &selected.to_string_lossy(),
    )
    .unwrap();
    assert_eq!(result["id"], "original");
    assert_eq!(result["isFavorite"], true);
    assert_eq!(result["unknown"], before["unknown"]);
    assert_eq!(result["source"]["custom"], "keep");
    assert_eq!(
        f.db.query_row(
            "SELECT track_id FROM playlist_track_relations WHERE id='relation'",
            [],
            |r| r.get::<_, String>(0)
        )
        .unwrap(),
        "original"
    );
    assert!(crate::file_tracking::relink_selected_file(
        &mut f.db,
        "original",
        &old.to_string_lossy(),
        &selected.to_string_lossy()
    )
    .unwrap_err()
    .contains("LOCAL_TRACK_CHANGED"));
    f.add("other", &old);
    assert!(crate::file_tracking::relink_selected_file(
        &mut f.db,
        "other",
        &old.to_string_lossy(),
        &selected.to_string_lossy()
    )
    .unwrap_err()
    .contains("LOCAL_FILE_ALREADY_INDEXED"));
    assert_eq!(
        f.record("other")["source"]["path"],
        json!(old.to_string_lossy())
    );
    assert!(crate::file_tracking::relink_selected_file(
        &mut f.db,
        "other",
        &old.to_string_lossy(),
        &old.to_string_lossy()
    )
    .unwrap_err()
    .contains("LOCAL_FILE_UNAVAILABLE"));
}
impl Fixture {
    fn new() -> Self {
        let root = std::env::temp_dir().join(format!("ofplayer-tracking-{}", uuid::Uuid::new_v4()));
        fs::create_dir(&root).unwrap();
        let db = Connection::open_in_memory().unwrap();
        initialize_schema(&db).unwrap();
        Self { db, root }
    }
    fn add(&mut self, id: &str, path: &Path) {
        let tx = self.db.transaction().unwrap();
        upsert_tracks(&tx, &[json!({"id":id,"libraryId":"library","libraryOrder":7,
            "importedAt":"2026-01-01T00:00:00Z","isFavorite":true,"title":"Custom title",
            "displayTitle":"Custom title","fileName":"old.mp3","format":"MP3","unknown":{"keep":42},
            "source":{"kind":"native-file","indexed":true,"path":path.to_string_lossy(),"originPath":path.to_string_lossy(),"custom":"keep"}
        })]).unwrap();
        tx.commit().unwrap();
    }
    fn scan(&mut self, paths: &[PathBuf]) -> TrackingReport {
        reconcile(
            &mut self.db,
            "library",
            &paths
                .iter()
                .map(|p| p.to_string_lossy().to_string())
                .collect::<Vec<_>>(),
            &AtomicBool::new(false),
            |_, _, _| {},
        )
        .unwrap()
    }
    fn record(&self, id: &str) -> Value {
        serde_json::from_str(
            &self
                .db
                .query_row("SELECT payload_json FROM tracks WHERE id=?1", [id], |r| {
                    r.get::<_, String>(0)
                })
                .unwrap(),
        )
        .unwrap()
    }
    fn identity_count(&self) -> i64 {
        self.db
            .query_row("SELECT count(*) FROM local_file_tracking", [], |r| r.get(0))
            .unwrap()
    }
}
impl Drop for Fixture {
    fn drop(&mut self) {
        let _ = fs::remove_dir_all(&self.root);
    }
}

#[test]
fn file_tracking_migration_and_move_preserve_original_catalog() {
    let mut f = Fixture::new();
    let old = f.root.join("old.mp3");
    fs::write(&old, b"same full file").unwrap();
    f.add("stable", &old);
    let original = f.record("stable");
    f.db.execute_batch("DROP TRIGGER delete_local_file_tracking; DROP TABLE local_file_tracking;")
        .unwrap();
    initialize_schema(&f.db).unwrap();
    initialize_schema(&f.db).unwrap();
    assert_eq!(f.record("stable"), original);
    assert_eq!(f.identity_count(), 0, "migration must not read audio");
    f.db.execute("INSERT INTO playlist_track_relations(id,playlist_id,track_id,order_index,added_at_text,payload_json,updated_at)
        VALUES('relation','playlist','stable',3,'before','{\"keep\":true}',1)",[]).unwrap();
    f.db.execute("INSERT INTO playback_history(id,track_id,recorded_at_text,payload_json,updated_at) VALUES('history','stable','before','{}',1)",[]).unwrap();
    f.db.execute("INSERT INTO track_artwork(track_id,artwork_text,updated_at) VALUES('stable','cover-reference',1)",[]).unwrap();
    f.scan(&[]);
    assert_eq!(f.identity_count(), 1);
    let new = f.root.join("renamed.mp3");
    fs::rename(&old, &new).unwrap();
    assert_eq!(f.scan(std::slice::from_ref(&new)).relinked_count, 1);
    let mut expected = original;
    expected["source"]["path"] = json!(new.to_string_lossy());
    expected["source"]["originPath"] = json!(new.to_string_lossy());
    expected["fileName"] = json!("renamed.mp3");
    assert_eq!(f.record("stable"), expected);
    for table in [
        "playlist_track_relations",
        "playback_history",
        "track_artwork",
    ] {
        assert_eq!(
            f.db.query_row(
                &format!("SELECT count(*) FROM {table} WHERE track_id='stable'"),
                [],
                |r| r.get::<_, i64>(0)
            )
            .unwrap(),
            1
        );
    }
    assert_eq!(
        f.db.query_row(
            "SELECT payload_json FROM playlist_track_relations WHERE id='relation'",
            [],
            |r| r.get::<_, String>(0)
        )
        .unwrap(),
        "{\"keep\":true}"
    );
    assert_eq!(
        f.db.query_row(
            "SELECT order_index FROM playlist_track_relations WHERE id='relation'",
            [],
            |r| r.get::<_, i64>(0)
        )
        .unwrap(),
        3
    );
    assert_eq!(
        f.db.query_row(
            "SELECT artwork_text FROM track_artwork WHERE track_id='stable'",
            [],
            |r| r.get::<_, String>(0)
        )
        .unwrap(),
        "cover-reference"
    );
    assert_eq!(f.scan(&[new]).relinked_count, 0);
    f.db.execute("DELETE FROM tracks WHERE id='stable'", [])
        .unwrap();
    assert_eq!(
        f.identity_count(),
        0,
        "deleted songs cannot be resurrected from tracking"
    );
}

#[test]
fn file_tracking_upgrade_creates_one_verified_database_backup() {
    let mut f = Fixture::new();
    let path = f.root.join("old.mp3");
    f.add("original", &path);
    f.db.execute_batch("DROP TRIGGER delete_local_file_tracking; DROP TABLE local_file_tracking;")
        .unwrap();
    let disk = f.root.join("catalog.sqlite3");
    f.db.execute("VACUUM INTO ?1", [disk.to_string_lossy().as_ref()])
        .unwrap();
    let live = Connection::open(&disk).unwrap();
    live.execute_batch("PRAGMA journal_mode=WAL; PRAGMA wal_autocheckpoint=0;")
        .unwrap();
    live.execute(
        "UPDATE tracks SET title='committed WAL title' WHERE id='original'",
        [],
    )
    .unwrap();
    initialize_schema(&live).unwrap();
    let backup_path = disk.with_extension("before-file-tracking.sqlite3");
    let bytes = fs::read(&backup_path).unwrap();
    let backup =
        Connection::open_with_flags(&backup_path, rusqlite::OpenFlags::SQLITE_OPEN_READ_ONLY)
            .unwrap();
    assert_eq!(
        backup
            .query_row("SELECT title FROM tracks WHERE id='original'", [], |r| {
                r.get::<_, String>(0)
            })
            .unwrap(),
        "committed WAL title"
    );
    assert_eq!(
        backup
            .query_row(
                "SELECT count(*) FROM sqlite_master WHERE name='local_file_tracking'",
                [],
                |r| r.get::<_, i64>(0)
            )
            .unwrap(),
        0
    );
    initialize_schema(&live).unwrap();
    assert_eq!(
        fs::read(&backup_path).unwrap(),
        bytes,
        "repeat startup must not replace the recovery point"
    );
    drop(backup);
    drop(live);
}

#[test]
fn file_tracking_refuses_copies_ambiguous_and_untracked_files() {
    let mut f = Fixture::new();
    let old = f.root.join("old.mp3");
    let copy = f.root.join("copy.mp3");
    let second = f.root.join("second.mp3");
    fs::write(&old, b"content").unwrap();
    f.add("original", &old);
    f.scan(&[]);
    fs::copy(&old, &copy).unwrap();
    assert_eq!(
        f.scan(std::slice::from_ref(&copy)).relinked_count,
        0,
        "a copy is not a move"
    );
    fs::copy(&old, &second).unwrap();
    fs::remove_file(&old).unwrap();
    let report = f.scan(&[copy.clone(), second]);
    assert_eq!(report.relinked_count, 0);
    assert_eq!(report.ambiguous_count, 1);
    assert_eq!(report.unresolved_missing_count, 1);
    assert_eq!(
        f.scan(&[]).unresolved_missing_count,
        1,
        "missing files outside new scan roots must still be reported"
    );
    // A legacy record with no fingerprint must never match by title/name/size.
    f.add("legacy", &f.root.join("already-missing.mp3"));
    let report = f.scan(&[copy]);
    assert_eq!(report.untracked_missing_count, 1);
    assert!(f.record("legacy")["source"]["path"]
        .as_str()
        .unwrap()
        .ends_with("already-missing.mp3"));
}

#[test]
fn file_tracking_cancellation_and_failed_commit_do_not_partially_relink() {
    let mut f = Fixture::new();
    let old = f.root.join("old.mp3");
    let new = f.root.join("new.mp3");
    fs::write(&old, b"content").unwrap();
    f.add("original", &old);
    let cancel = AtomicBool::new(false);
    reconcile(&mut f.db, "library", &[], &cancel, |_, _, _| {
        cancel.store(true, Ordering::Relaxed)
    })
    .unwrap();
    assert_eq!(f.identity_count(), 0);
    f.scan(&[]);
    fs::rename(&old, &new).unwrap();
    let original = f.record("original");
    // Fail after the track path UPDATE, while updating its fingerprint: the
    // transaction must restore both rows, not leave a partially applied move.
    f.db.execute_batch("CREATE TRIGGER reject_move BEFORE UPDATE ON local_file_tracking BEGIN SELECT RAISE(ABORT,'test failure'); END;").unwrap();
    assert!(reconcile(
        &mut f.db,
        "library",
        &[new.to_string_lossy().to_string()],
        &AtomicBool::new(false),
        |_, _, _| {}
    )
    .is_err());
    assert_eq!(f.record("original"), original);
    let path: String =
        f.db.query_row("SELECT source_path FROM local_file_tracking", [], |r| {
            r.get(0)
        })
        .unwrap();
    assert_eq!(path, old.to_string_lossy());
}

#[test]
fn file_tracking_rehashes_changes_and_rejects_stale_legacy_paths() {
    let mut f = Fixture::new();
    let old = f.root.join("old.mp3");
    fs::write(&old, b"first").unwrap();
    f.add("original", &old);
    f.scan(&[]);
    fs::write(&old, b"changed audio and tags").unwrap();
    f.scan(&[]);
    let new = f.root.join("new.mp3");
    fs::rename(&old, &new).unwrap();
    assert_eq!(f.scan(std::slice::from_ref(&new)).relinked_count, 1);
    // An older app can change the payload without knowing the new table.
    let mut record = f.record("original");
    record["source"]["path"] = json!(f.root.join("legacy-edit.mp3").to_string_lossy());
    f.db.execute(
        "UPDATE tracks SET payload_json=?1 WHERE id='original'",
        params![record.to_string()],
    )
    .unwrap();
    let report = f.scan(&[new]);
    assert_eq!(report.relinked_count, 0);
    assert_eq!(report.untracked_missing_count, 1);
}
