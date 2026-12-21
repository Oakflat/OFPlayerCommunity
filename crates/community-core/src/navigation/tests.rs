use super::*;
use crate::schema::initialize_schema;
use rusqlite::{params, Connection};

fn setup_connection() -> Connection {
    let connection = Connection::open_in_memory().expect("in-memory db should open");
    initialize_schema(&connection).expect("schema should initialize");
    connection
}

fn insert_track(connection: &Connection, id: &str, library_id: &str, order: i64) {
    connection
        .execute(
            "INSERT INTO tracks
               (id, library_id, library_order, imported_at_text, is_favorite,
                title, display_title, file_name, format, payload_json, updated_at)
             VALUES (?1, ?2, ?3, ?4, 0, ?1, ?1, ?1, 'MP3', '{}', 1)",
            params![
                id,
                library_id,
                order,
                format!("2026-05-09T00:00:{order:02}Z")
            ],
        )
        .expect("track should insert");
}

#[test]
fn group_counts_cache_all_local_libraries_without_mutating_tracks() {
    {
        let connection = setup_connection();
        for (order, id) in ["library-a", "library-b", "library-c"].iter().enumerate() {
            let payload = serde_json::json!({"id":id,"name":id,"order":order,
                "createdAt":"2026-09-14T00:00:00Z"});
            connection
                .execute(
                    "INSERT INTO libraries
                (id,order_index,created_at_text,payload_json,updated_at)
                VALUES (?1,?2,'2026-09-14T00:00:00Z',?3,1)",
                    params![id, order as i64, payload.to_string()],
                )
                .unwrap();
        }
        for (id, library, album, artist) in [
            ("a-1", "library-a", "Album One", "Artist One"),
            ("a-2", "library-a", "Album Two", "Artist Two"),
            ("b-1", "library-b", "Other Album", "Other Artist"),
            ("c-1", "library-c", "Third Album", "Third Artist"),
        ] {
            insert_track(&connection, id, library, 0);
            connection
                .execute(
                    "UPDATE tracks SET album=?1, album_artist=?2, artist=?2 WHERE id=?3",
                    params![album, artist, id],
                )
                .unwrap();
        }
        let stored_tracks = || {
            let mut statement = connection
                .prepare("SELECT * FROM main.tracks ORDER BY id")
                .unwrap();
            statement
                .query_map([], |row| {
                    (0..row.as_ref().column_count())
                        .map(|index| row.get::<_, rusqlite::types::Value>(index))
                        .collect::<rusqlite::Result<Vec<_>>>()
                })
                .unwrap()
                .collect::<rusqlite::Result<Vec<_>>>()
                .unwrap()
        };
        let before = stored_tracks();
        assert_eq!(before.len(), 4);
        for (library, expected) in [("library-a", 2), ("library-b", 1), ("library-c", 1)] {
            assert_eq!(
                load_album_group_count(&connection, library).unwrap(),
                expected
            );
            assert_eq!(
                load_artist_group_count(&connection, library).unwrap(),
                expected
            );
        }
        assert_eq!(
            stored_tracks(),
            before,
            "filtering must preserve every stored track field"
        );
        let cache_rows: usize = connection.query_row(
            "SELECT count(*) FROM catalog_browse_cache WHERE cache_key LIKE 'nav_group_counts:%'",
            [], |row| row.get(0),
        ).unwrap();
        assert_eq!(cache_rows, 3);
    }
}

fn insert_history(connection: &Connection, id: &str, track_id: Option<&str>, recorded_at: &str) {
    insert_history_with_type(connection, id, track_id, recorded_at, "played");
}

fn insert_history_with_type(
    connection: &Connection,
    id: &str,
    track_id: Option<&str>,
    recorded_at: &str,
    entry_type: &str,
) {
    connection
        .execute(
            "INSERT INTO playback_history
               (id, track_id, recorded_at_text, payload_json, updated_at)
             VALUES (?1, ?2, ?3, ?4, 1)",
            params![
                id,
                track_id,
                recorded_at,
                format!("{{\"type\":\"{entry_type}\"}}")
            ],
        )
        .expect("history entry should insert");

    if entry_type == "played" {
        if let Some(track_id) = track_id {
            connection
                .execute(
                    "INSERT INTO playback_history_latest
                       (track_id, latest_history_id, recorded_at_text, updated_at)
                     VALUES (?1, ?2, ?3, 1)
                     ON CONFLICT(track_id) DO UPDATE SET
                       latest_history_id = excluded.latest_history_id,
                       recorded_at_text = excluded.recorded_at_text,
                       updated_at = excluded.updated_at
                     WHERE excluded.recorded_at_text > playback_history_latest.recorded_at_text
                        OR (
                          excluded.recorded_at_text = playback_history_latest.recorded_at_text
                          AND excluded.latest_history_id > playback_history_latest.latest_history_id
                        )",
                    params![track_id, id, recorded_at],
                )
                .expect("latest history projection should upsert");
        }
    }
}

#[test]
fn recently_played_pages_keep_partial_tail_without_duplicates() {
    let connection = setup_connection();
    for index in 0..255 {
        let id = format!("track-{index:04}");
        insert_track(&connection, &id, "library-a", index);
        insert_history(
            &connection,
            &format!("history-{index:04}"),
            Some(&id),
            "2026-05-09T10:00:00Z",
        );
    }
    let mut ids = Vec::new();
    for (offset, expected_rows) in [(0, 200), (200, 55), (255, 0), (999, 0)] {
        let request = CollectionTrackQueryRequest {
            active_library: Some("library-a".into()),
            active_collection_ref: Some("view:recently-played".into()),
            search_query: String::new(),
            type_filter: String::new(),
            sort_option: "recent".into(),
            offset: Some(offset),
            limit: Some(200),
            include_track_ids: Some(false),
        };
        let page = query_recently_played_tracks_from_connection(
            &connection,
            &request,
            "library-a",
            Instant::now(),
            None,
            0,
            0,
            0,
            0,
            0,
            Vec::new(),
        )
        .unwrap();
        assert_eq!(page.offset, offset.min(255));
        assert_eq!(page.rows.len(), expected_rows);
        ids.extend(page.rows.into_iter().map(|row| row.id));
    }
    assert_eq!(ids.len(), 255);
    assert_eq!(
        ids.iter().collect::<std::collections::HashSet<_>>().len(),
        255
    );
}

#[test]
fn recently_played_ignores_non_played_history_entries() {
    let connection = setup_connection();
    insert_track(&connection, "track-a", "library-a", 1);
    insert_track(&connection, "track-b", "library-a", 2);
    insert_history_with_type(
        &connection,
        "history-a-played",
        Some("track-a"),
        "2026-05-09T10:00:00Z",
        "played",
    );
    insert_history_with_type(
        &connection,
        "history-b-paused",
        Some("track-b"),
        "2026-05-09T10:10:00Z",
        "paused",
    );

    let track_ids = load_recently_played_track_ids(&connection, "library-a")
        .expect("recently played ids should load");
    let count = load_recently_played_track_count(&connection, "library-a")
        .expect("recently played count should load");

    assert_eq!(track_ids, vec!["track-a"]);
    assert_eq!(count, 1);
}

#[test]
fn recently_played_track_ids_are_unique_and_ordered_by_latest_history() {
    let connection = setup_connection();
    insert_track(&connection, "track-a", "library-a", 1);
    insert_track(&connection, "track-b", "library-a", 2);
    insert_track(&connection, "track-c", "library-b", 3);
    insert_history(
        &connection,
        "history-a-old",
        Some("track-a"),
        "2026-05-09T10:00:00Z",
    );
    insert_history(
        &connection,
        "history-b",
        Some("track-b"),
        "2026-05-09T10:05:00Z",
    );
    insert_history(
        &connection,
        "history-a-new",
        Some("track-a"),
        "2026-05-09T10:10:00Z",
    );
    insert_history(
        &connection,
        "history-c-other-library",
        Some("track-c"),
        "2026-05-09T10:20:00Z",
    );
    insert_history(&connection, "history-null", None, "2026-05-09T10:30:00Z");

    let track_ids = load_recently_played_track_ids(&connection, "library-a")
        .expect("recently played ids should load");

    assert_eq!(track_ids, vec!["track-a", "track-b"]);
}

#[test]
fn recently_played_track_count_counts_distinct_library_tracks() {
    let connection = setup_connection();
    insert_track(&connection, "track-a", "library-a", 1);
    insert_track(&connection, "track-b", "library-a", 2);
    insert_track(&connection, "track-c", "library-b", 3);
    insert_history(
        &connection,
        "history-a-old",
        Some("track-a"),
        "2026-05-09T10:00:00Z",
    );
    insert_history(
        &connection,
        "history-a-new",
        Some("track-a"),
        "2026-05-09T10:10:00Z",
    );
    insert_history(
        &connection,
        "history-b",
        Some("track-b"),
        "2026-05-09T10:05:00Z",
    );
    insert_history(
        &connection,
        "history-c-other-library",
        Some("track-c"),
        "2026-05-09T10:20:00Z",
    );

    let count = load_recently_played_track_count(&connection, "library-a")
        .expect("recently played count should load");

    assert_eq!(count, 2);
}

#[test]
fn group_summary_exposes_album_artists_text_for_group_search() {
    let connection = setup_connection();
    let payload = serde_json::json!({"id":"library-a","name":"Library A","order":0,"createdAt":"2026-09-14T00:00:00Z"});
    connection
        .execute(
            "INSERT INTO libraries (id,order_index,created_at_text,payload_json,updated_at) VALUES ('library-a',0,'2026-09-14T00:00:00Z',?1,1)",
            params![payload.to_string()],
        )
        .unwrap();
    insert_track(&connection, "t-1", "library-a", 1);
    connection
        .execute(
            "UPDATE tracks SET album='School Days Vocal Album', artist='Minami Kuribayashi', album_artist='Overflow' WHERE id='t-1'",
            [],
        )
        .unwrap();

    let albums =
        query_group_summary_from_connection(&connection, Some("library-a"), "album", None).unwrap();
    let album_entry = &albums["groups"][0];
    assert_eq!(album_entry["label"], "School Days Vocal Album");
    let artists_text = album_entry["artistsText"].as_str().unwrap_or_default();
    assert!(
        artists_text.contains("Minami Kuribayashi"),
        "artistsText missing track artist: {artists_text}"
    );
    assert!(
        artists_text.contains("Overflow"),
        "artistsText missing album artist: {artists_text}"
    );

    let artists =
        query_group_summary_from_connection(&connection, Some("library-a"), "artist", None)
            .unwrap();
    let artist_entry = &artists["groups"][0];
    assert_eq!(artist_entry["label"], "Minami Kuribayashi");
    assert_eq!(artist_entry["artistsText"], "");
}

#[test]
fn tagged_name_variants_share_group_counts_members_and_year_keys() {
    let db = setup_connection();
    let payload = serde_json::json!({"id":"a","name":"A","order":0,"createdAt":"2026-01-01"});
    db.execute("INSERT INTO libraries (id,order_index,created_at_text,payload_json,updated_at) VALUES ('a',0,'2026-01-01',?1,1)",[payload.to_string()]).unwrap();
    for (id, album, artist) in [
        ("1", "Glass Room", "Alice"),
        ("2", "ＧＬＡＳＳ　ＲＯＯＭ", " ALICE "),
    ] {
        insert_track(&db, id, "a", 0);
        db.execute(
            "UPDATE tracks SET album=?1,artist=?2 WHERE id=?3",
            params![album, artist, id],
        )
        .unwrap();
    }
    for (kind, key) in [("album", "glass   room"), ("artist", "alice")] {
        let summary = query_group_summary_from_connection(&db, Some("a"), kind, None).unwrap();
        assert_eq!(summary["groups"].as_array().unwrap().len(), 1);
        assert_eq!(summary["groups"][0]["trackCount"], 2);
        let rows = query_group_tracks_from_connection(
            &db,
            kind,
            key,
            None,
            Some("a"),
            "",
            "",
            "manual",
            None,
            Some(10),
            Some(true),
        )
        .unwrap();
        assert_eq!(rows.total_count, 2);
    }
    assert_eq!(load_artist_group_count(&db, "a").unwrap(), 1);
    assert_eq!(load_album_group_count(&db, "a").unwrap(), 1);
    let years = crate::album_year_browse::summary(&db, "a").unwrap();
    assert_eq!(years.groups.len(), 1);
    assert_eq!(years.groups[0].key, "Glass Room");
}
