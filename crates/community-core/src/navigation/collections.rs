fn load_library_headers(connection: &Connection) -> Result<Vec<LibraryHeader>, String> {
    let mut statement = connection
        .prepare("SELECT id FROM libraries ORDER BY order_index ASC, created_at_text ASC, id ASC")
        .map_err(|error| format!("Failed to prepare desktop library header query: {error}"))?;
    let rows = statement
        .query_map([], |row| Ok(LibraryHeader { id: row.get(0)? }))
        .map_err(|error| format!("Failed to query desktop library headers: {error}"))?;

    let mut libraries = Vec::new();

    for row in rows {
        libraries
            .push(row.map_err(|error| format!("Failed to read desktop library header: {error}"))?);
    }

    Ok(libraries)
}

fn load_playlist_headers_for_library(
    connection: &Connection,
    library_id: &str,
) -> Result<Vec<PlaylistHeader>, String> {
    let mut statement = connection
        .prepare(
            "SELECT id, system_key
             FROM playlists
             WHERE library_id = ?1
             ORDER BY order_index ASC, created_at_text ASC, id ASC",
        )
        .map_err(|error| format!("Failed to prepare desktop playlist header query: {error}"))?;
    let rows = statement
        .query_map([library_id], |row| {
            Ok(PlaylistHeader {
                id: row.get(0)?,
                system_key: row.get(1)?,
            })
        })
        .map_err(|error| format!("Failed to query desktop playlist headers: {error}"))?;

    let mut playlists = Vec::new();

    for row in rows {
        playlists
            .push(row.map_err(|error| format!("Failed to read desktop playlist header: {error}"))?);
    }

    Ok(playlists)
}

fn load_library_track_counts(connection: &Connection) -> Result<HashMap<String, usize>, String> {
    let mut statement = connection
        .prepare("SELECT library_id, COUNT(id) FROM tracks t GROUP BY library_id")
        .map_err(|error| format!("Failed to prepare desktop library count query: {error}"))?;
    let rows = statement
        .query_map([], |row| {
            Ok((row.get::<_, String>(0)?, row.get::<_, i64>(1)?))
        })
        .map_err(|error| format!("Failed to query desktop library counts: {error}"))?;

    let mut counts = HashMap::new();

    for row in rows {
        let (library_id, count) =
            row.map_err(|error| format!("Failed to read desktop library count: {error}"))?;
        counts.insert(
            library_id,
            usize::try_from(count.max(0)).unwrap_or_default(),
        );
    }

    Ok(counts)
}

fn load_library_track_count(connection: &Connection, library_id: &str) -> Result<usize, String> {
    let count = connection
        .query_row(
            "SELECT COUNT(*) FROM tracks t WHERE library_id = ?1",
            [library_id],
            |row| row.get::<_, i64>(0),
        )
        .map_err(|error| format!("Failed to count desktop library tracks: {error}"))?;

    Ok(usize::try_from(count.max(0)).unwrap_or_default())
}

fn load_current_queue_track_ids(
    connection: &Connection,
) -> Result<Vec<String>, String> {
    let queue_track_ids = load_json_from_connection(connection, SESSION_STATE_KEY)?
        .and_then(|session| {
            session
                .get("queueTrackIds")
                .and_then(Value::as_array)
                .map(|items| {
                    items
                        .iter()
                        .filter_map(Value::as_str)
                        .map(String::from)
                        .collect::<Vec<_>>()
                })
        })
        .unwrap_or_default();

    // The playing queue belongs to its source selection, not the library the
    // user happens to browse now. Keep cross-library queues intact in the UI.
    let valid_track_ids = load_all_catalog_track_ids(connection)?.into_iter().collect();
    Ok(unique_existing_track_ids(&queue_track_ids, &valid_track_ids))
}

fn load_library_track_ids_by_order(
    connection: &Connection,
    library_id: &str,
) -> Result<Vec<String>, String> {
    load_track_id_query(
        connection,
        "SELECT id FROM tracks
         WHERE library_id = ?1
         ORDER BY library_order ASC, imported_at_text ASC, id ASC",
        [library_id],
        "desktop library track order",
    )
}

fn load_library_track_ids_by_import_date(
    connection: &Connection,
    library_id: &str,
) -> Result<Vec<String>, String> {
    load_track_id_query(
        connection,
        "SELECT id FROM tracks
         WHERE library_id = ?1
         ORDER BY imported_at_text DESC, id DESC",
        [library_id],
        "desktop recent imports",
    )
}

fn load_favorite_track_ids(
    connection: &Connection,
    library_id: &str,
) -> Result<Vec<String>, String> {
    load_track_id_query(
        connection,
        "SELECT id FROM tracks
         WHERE library_id = ?1 AND is_favorite = 1
         ORDER BY library_order ASC, imported_at_text ASC, id ASC",
        [library_id],
        "desktop favorite tracks",
    )
}

fn load_browse_group_counts(connection: &Connection, library_id: &str) -> Result<(usize, usize), String> {
    let counts = crate::browse_cache::get(
        connection, library_id, crate::browse_cache::COUNTS, &mut Default::default(),
    )?;
    Ok((
        counts["albumCount"].as_u64().unwrap_or_default() as usize,
        counts["artistCount"].as_u64().unwrap_or_default() as usize,
    ))
}

#[cfg(test)]
fn load_album_group_count(connection: &Connection, library_id: &str) -> Result<usize, String> {
    load_browse_group_counts(connection, library_id).map(|counts| counts.0)
}

#[cfg(test)]
fn load_artist_group_count(connection: &Connection, library_id: &str) -> Result<usize, String> {
    load_browse_group_counts(connection, library_id).map(|counts| counts.1)
}

fn load_playlist_track_ids(
    connection: &Connection,
    playlist_id: &str,
    valid_track_ids: &HashSet<String>,
) -> Result<Vec<String>, String> {
    let ordered_track_ids = load_track_id_query(
        connection,
        "SELECT track_id FROM playlist_track_relations
         WHERE playlist_id = ?1
         ORDER BY order_index ASC, added_at_text ASC, id ASC",
        [playlist_id],
        "desktop playlist tracks",
    )?;

    Ok(unique_existing_track_ids(
        &ordered_track_ids,
        valid_track_ids,
    ))
}
