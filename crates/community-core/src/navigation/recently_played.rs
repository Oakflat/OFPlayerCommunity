#[allow(clippy::too_many_arguments)]
fn query_recently_played_tracks_from_connection(
    connection: &Connection,
    request: &CollectionTrackQueryRequest,
    library_id: &str,
    total_start: Instant,
    process_start: Option<ProcessResourceSnapshot>,
    connection_ms: u64,
    catalog_consistency_ms: u64,
    library_headers_ms: u64,
    playlist_headers_ms: u64,
    collection_resolve_ms: u64,
    mut step_profiles: Vec<DiagnosticStepProfile>,
) -> Result<QueryTracksResult, String> {
    let include_track_ids = request.include_track_ids.unwrap_or(false);
    let search_query = normalize_recent_query(&request.search_query);
    let search_pattern = format!("%{}%", escape_sql_like(&search_query));
    let type_filter = normalize_recent_type_filter(&request.type_filter);
    let type_file_pattern = format!("%.{}", escape_sql_like(&type_filter));

    let library_track_count_start = Instant::now();
    let library_track_count_resource_start =
        crate::diagnostics::capture_process_resource_snapshot();
    let library_track_count = load_library_track_count(connection, library_id)?;
    let library_track_count_ms = elapsed_ms(library_track_count_start);
    let library_track_count_resource_end = crate::diagnostics::capture_process_resource_snapshot();
    step_profiles.push(build_diagnostic_step_profile(
        "libraryTrackCount",
        library_track_count_ms,
        library_track_count_resource_start.as_ref(),
        library_track_count_resource_end.as_ref(),
    ));

    let collection_count_start = Instant::now();
    let collection_count_resource_start = crate::diagnostics::capture_process_resource_snapshot();
    let collection_track_count = load_recently_played_collection_count(connection, library_id)?;
    let collection_track_ids_ms = elapsed_ms(collection_count_start);
    let collection_count_resource_end = crate::diagnostics::capture_process_resource_snapshot();
    step_profiles.push(build_diagnostic_step_profile(
        "recentPlayedCollectionCount",
        collection_track_ids_ms,
        collection_count_resource_start.as_ref(),
        collection_count_resource_end.as_ref(),
    ));

    let formats_start = Instant::now();
    let formats_resource_start = crate::diagnostics::capture_process_resource_snapshot();
    let available_formats = load_recently_played_available_formats(connection, library_id)?;
    let formats_ms = elapsed_ms(formats_start);
    let formats_resource_end = crate::diagnostics::capture_process_resource_snapshot();
    step_profiles.push(build_diagnostic_step_profile(
        "recentPlayedFormats",
        formats_ms,
        formats_resource_start.as_ref(),
        formats_resource_end.as_ref(),
    ));

    let filter_start = Instant::now();
    let filter_resource_start = crate::diagnostics::capture_process_resource_snapshot();
    let total_count = count_recently_played_filtered_tracks(
        connection,
        library_id,
        &search_query,
        &search_pattern,
        &type_filter,
        &type_file_pattern,
    )?;
    let filter_ms = elapsed_ms(filter_start);
    let filter_resource_end = crate::diagnostics::capture_process_resource_snapshot();
    step_profiles.push(build_diagnostic_step_profile(
        "recentPlayedFilterCount",
        filter_ms,
        filter_resource_start.as_ref(),
        filter_resource_end.as_ref(),
    ));

    let limit = match request.limit {
        Some(limit) => limit.min(total_count),
        None => total_count,
    };
    // Match ordinary collection pagination: the last page may be partial.
    let offset = request.offset.unwrap_or(0).min(total_count);

    let track_ids_start = Instant::now();
    let track_ids_resource_start = crate::diagnostics::capture_process_resource_snapshot();
    let track_ids = if include_track_ids {
        load_recently_played_track_ids_for_query(
            connection,
            library_id,
            &search_query,
            &search_pattern,
            &type_filter,
            &type_file_pattern,
        )?
    } else {
        Vec::new()
    };
    let track_ids_ms = elapsed_ms(track_ids_start);
    let track_ids_resource_end = crate::diagnostics::capture_process_resource_snapshot();
    step_profiles.push(build_diagnostic_step_profile(
        "recentPlayedTrackIds",
        track_ids_ms,
        track_ids_resource_start.as_ref(),
        track_ids_resource_end.as_ref(),
    ));

    let rows_start = Instant::now();
    let rows_resource_start = crate::diagnostics::capture_process_resource_snapshot();
    let rows = load_recently_played_rows(
        connection,
        library_id,
        &search_query,
        &search_pattern,
        &type_filter,
        &type_file_pattern,
        offset,
        limit,
    )?;
    let rows_ms = elapsed_ms(rows_start);
    let rows_resource_end = crate::diagnostics::capture_process_resource_snapshot();
    step_profiles.push(build_diagnostic_step_profile(
        "recentPlayedRows",
        rows_ms,
        rows_resource_start.as_ref(),
        rows_resource_end.as_ref(),
    ));

    let process_end = crate::diagnostics::capture_process_resource_snapshot();

    Ok(QueryTracksResult {
        total_count,
        collection_total_count: collection_track_count,
        offset,
        available_formats,
        track_ids,
        rows,
        diagnostics: QueryTracksDiagnostics {
            input_count: collection_track_count,
            filtered_count: total_count,
            library_track_count,
            collection_track_count,
            include_track_ids,
            connection_ms,
            catalog_consistency_ms,
            library_headers_ms,
            playlist_headers_ms,
            library_track_ids_ms: library_track_count_ms,
            collection_track_ids_ms,
            collection_resolve_ms,
            filter_ms,
            sort_ms: 0,
            track_ids_ms,
            rows_ms,
            total_ms: elapsed_ms(total_start),
            process: build_process_resource_diagnostics(
                process_start.as_ref(),
                process_end.as_ref(),
            ),
            step_profiles,
            ..QueryTracksDiagnostics::default()
        },
    })
}

fn load_recently_played_collection_count(
    connection: &Connection,
    library_id: &str,
) -> Result<usize, String> {
    let count = connection
        .query_row(
            "SELECT COUNT(*)
             FROM playback_history_latest latest INDEXED BY idx_playback_history_latest_recorded_at
             CROSS JOIN track_query_projection tracks
             WHERE tracks.id = latest.track_id
               AND tracks.library_id = ?1",
            [library_id],
            |row| row.get::<_, i64>(0),
        )
        .map_err(|error| format!("Failed to count desktop recently played tracks: {error}"))?;

    Ok(usize::try_from(count.max(0)).unwrap_or_default())
}

fn load_recently_played_available_formats(
    connection: &Connection,
    library_id: &str,
) -> Result<Vec<String>, String> {
    let mut statement = connection
        .prepare(
            "SELECT tracks.format, tracks.file_name
             FROM playback_history_latest latest INDEXED BY idx_playback_history_latest_recorded_at
             CROSS JOIN track_query_projection tracks
             WHERE tracks.id = latest.track_id
               AND tracks.library_id = ?1",
        )
        .map_err(|error| {
            format!("Failed to prepare desktop recently played format query: {error}")
        })?;
    let rows = statement
        .query_map([library_id], |row| {
            Ok((
                row.get::<_, Option<String>>(0)?,
                row.get::<_, Option<String>>(1)?,
            ))
        })
        .map_err(|error| format!("Failed to query desktop recently played formats: {error}"))?;
    let mut formats = BTreeSet::new();

    for row in rows {
        let (format, file_name) =
            row.map_err(|error| format!("Failed to read desktop recently played format: {error}"))?;
        let resolved = resolve_projection_format(format.as_deref(), file_name.as_deref());

        if !resolved.is_empty() {
            formats.insert(resolved);
        }
    }

    Ok(formats.into_iter().collect())
}

fn count_recently_played_filtered_tracks(
    connection: &Connection,
    library_id: &str,
    search_query: &str,
    search_pattern: &str,
    type_filter: &str,
    type_file_pattern: &str,
) -> Result<usize, String> {
    let count = connection
        .query_row(
            &format!(
                "SELECT COUNT(*)
                 {}
                 {}",
                recently_played_projection_sql(),
                recently_played_filter_sql()
            ),
            params![
                library_id,
                search_query,
                search_pattern,
                type_filter,
                type_file_pattern
            ],
            |row| row.get::<_, i64>(0),
        )
        .map_err(|error| {
            format!("Failed to count filtered desktop recently played tracks: {error}")
        })?;

    Ok(usize::try_from(count.max(0)).unwrap_or_default())
}

fn load_recently_played_track_ids_for_query(
    connection: &Connection,
    library_id: &str,
    search_query: &str,
    search_pattern: &str,
    type_filter: &str,
    type_file_pattern: &str,
) -> Result<Vec<String>, String> {
    let mut statement = connection
        .prepare(&format!(
            "SELECT tracks.id
             {}
             {}
             ORDER BY latest.recorded_at_text DESC, latest.latest_history_id DESC, latest.track_id ASC",
            recently_played_projection_sql(),
            recently_played_filter_sql()
        ))
        .map_err(|error| {
            format!("Failed to prepare desktop recently played track id query: {error}")
        })?;
    let rows = statement
        .query_map(
            params![
                library_id,
                search_query,
                search_pattern,
                type_filter,
                type_file_pattern
            ],
            |row| row.get::<_, String>(0),
        )
        .map_err(|error| format!("Failed to query desktop recently played track ids: {error}"))?;
    let mut track_ids = Vec::new();

    for row in rows {
        track_ids.push(row.map_err(|error| {
            format!("Failed to read desktop recently played track id: {error}")
        })?);
    }

    Ok(track_ids)
}

#[allow(clippy::too_many_arguments)]
fn load_recently_played_rows(
    connection: &Connection,
    library_id: &str,
    search_query: &str,
    search_pattern: &str,
    type_filter: &str,
    type_file_pattern: &str,
    offset: usize,
    limit: usize,
) -> Result<Vec<QueryTrackRow>, String> {
    let limit = i64::try_from(limit).unwrap_or(i64::MAX);
    let offset = i64::try_from(offset).unwrap_or(i64::MAX);
    let mut statement = connection
        .prepare(&format!(
            "SELECT tracks.id,
                    tracks.library_id,
                    tracks.display_title,
                    tracks.title,
                    tracks.artist,
                    tracks.album_artist,
                    tracks.album,
                    tracks.file_name,
                    tracks.format,
                    tracks.duration,
                    tracks.file_size,
                    tracks.bitrate,
                    tracks.sample_rate,
                    tracks.bit_depth,
                    tracks.is_favorite,
                    (SELECT artists_json FROM track_browse_metadata WHERE track_id=tracks.id)
             {}
             {}
             ORDER BY latest.recorded_at_text DESC, latest.latest_history_id DESC, latest.track_id ASC
             LIMIT ?6 OFFSET ?7",
            recently_played_projection_sql(),
            recently_played_filter_sql()
        ))
        .map_err(|error| format!("Failed to prepare desktop recently played row query: {error}"))?;
    let rows = statement
        .query_map(
            params![
                library_id,
                search_query,
                search_pattern,
                type_filter,
                type_file_pattern,
                limit,
                offset
            ],
            |row| {
                Ok(QueryTrackRow {
                    id: row.get(0)?,
                    library_id: row.get(1)?,
                    display_title: row.get(2)?,
                    title: row.get(3)?,
                    artist: row.get(4)?,
                    artists: crate::catalog_browse::artist_names(serde_json::from_str::<Vec<String>>(
                        &row.get::<_, Option<String>>(15)?.unwrap_or_else(|| "[]".into())).unwrap_or_default().iter().map(String::as_str)),
                    album_artist: row.get(5)?,
                    album: row.get(6)?,
                    file_name: row.get(7)?,
                    format: row.get(8)?,
                    duration: row.get(9)?,
                    file_size: row.get::<_, Option<i64>>(10)?.map(nonnegative_i64_to_u64),
                    bitrate: row.get::<_, Option<i64>>(11)?.map(nonnegative_i64_to_u64),
                    sample_rate: row.get::<_, Option<i64>>(12)?.map(nonnegative_i64_to_u64),
                    bit_depth: row.get::<_, Option<i64>>(13)?.map(nonnegative_i64_to_u64),
                    is_favorite: row.get::<_, i64>(14)? != 0,
                })
            },
        )
        .map_err(|error| format!("Failed to query desktop recently played rows: {error}"))?;
    let mut track_rows = Vec::new();

    for row in rows {
        track_rows.push(
            row.map_err(|error| format!("Failed to read desktop recently played row: {error}"))?,
        );
    }

    Ok(track_rows)
}

fn load_recently_played_track_ids(
    connection: &Connection,
    library_id: &str,
) -> Result<Vec<String>, String> {
    load_track_id_query(
        connection,
        "SELECT tracks.id
         FROM playback_history_latest latest INDEXED BY idx_playback_history_latest_recorded_at
         CROSS JOIN track_query_projection tracks
         WHERE tracks.id = latest.track_id
           AND tracks.library_id = ?1
         ORDER BY latest.recorded_at_text DESC, latest.latest_history_id DESC, latest.track_id ASC",
        [library_id],
        "desktop recently played tracks",
    )
}

fn load_recently_played_track_count(
    connection: &Connection,
    library_id: &str,
) -> Result<usize, String> {
    load_recently_played_collection_count(connection, library_id)
}

fn recently_played_projection_sql() -> &'static str {
    "FROM playback_history_latest latest INDEXED BY idx_playback_history_latest_recorded_at
      CROSS JOIN track_query_projection tracks"
}

fn recently_played_filter_sql() -> &'static str {
    "WHERE tracks.id = latest.track_id
       AND tracks.library_id = ?1
       AND (
         ?2 = ''
         OR lower(
           COALESCE(tracks.display_title, '') || ' ' ||
           COALESCE(tracks.title, '') || ' ' ||
           COALESCE(tracks.artist, '') || ' ' ||
           COALESCE(tracks.album_artist, '') || ' ' ||
           COALESCE(tracks.album, '') || ' ' ||
           COALESCE(tracks.genre, '') || ' ' ||
           COALESCE(tracks.composer, '') || ' ' ||
           COALESCE(tracks.lyricist, '') || ' ' ||
           COALESCE(tracks.comment, '') || ' ' ||
           COALESCE(tracks.file_name, '')
         ) LIKE ?3 ESCAPE '\\'
       )
       AND (
         ?4 = ''
         OR ?4 = 'ALL'
         OR upper(trim(COALESCE(tracks.format, ''))) = ?4
         OR (
           trim(COALESCE(tracks.format, '')) = ''
           AND upper(COALESCE(tracks.file_name, '')) LIKE ?5 ESCAPE '\\'
         )
       )"
}

fn normalize_recent_query(value: &str) -> String {
    value.trim().to_lowercase()
}

fn normalize_recent_type_filter(value: &str) -> String {
    value.trim().to_uppercase()
}

fn escape_sql_like(value: &str) -> String {
    let mut escaped = String::with_capacity(value.len());

    for character in value.chars() {
        if matches!(character, '\\' | '%' | '_') {
            escaped.push('\\');
        }

        escaped.push(character);
    }

    escaped
}

fn resolve_projection_format(format: Option<&str>, file_name: Option<&str>) -> String {
    let format = format.unwrap_or_default().trim().to_uppercase();

    if !format.is_empty() {
        return format;
    }

    file_name
        .unwrap_or_default()
        .rsplit('.')
        .next()
        .map(|value| value.trim().to_uppercase())
        .filter(|value| !value.is_empty())
        .unwrap_or_else(|| String::from("AUDIO"))
}
