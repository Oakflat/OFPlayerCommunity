pub(crate) fn build_sortable_track_cache_from_records(
    track_records: &[Value],
) -> Result<HashMap<String, SortableTrack>, String> {
    let mut sortable_track_cache = HashMap::with_capacity(track_records.len());

    for record in track_records {
        let mut sortable_track = create_sortable_track(record, 0)?;
        sortable_track.search_text = Some(crate::sorting::build_search_text(&sortable_track).into());
        sortable_track.original_index = 0;
        sortable_track_cache.insert(sortable_track.id.clone(), sortable_track);
    }

    Ok(sortable_track_cache)
}

fn load_sortable_tracks_for_ids(
    connection: &Connection,
    ordered_track_ids: &[String],
    track_query_cache: &RefCell<Option<HashMap<String, SortableTrack>>>,
) -> Result<(Vec<SortableTrack>, SortableTrackLoadDiagnostics), String> {
    if ordered_track_ids.is_empty() {
        return Ok((Vec::new(), SortableTrackLoadDiagnostics::default()));
    }

    let mut diagnostics = SortableTrackLoadDiagnostics::default();
    {
        let mut cache = track_query_cache.borrow_mut();

        if cache.is_none() {
            let cache_build_start = Instant::now();
            let (loaded_cache, cache_diagnostics) = load_sortable_track_cache(connection, None)?;
            diagnostics.payload_query_ms = cache_diagnostics.payload_query_ms;
            diagnostics.payload_deserialize_ms = cache_diagnostics.payload_deserialize_ms;
            diagnostics.project_ms = cache_diagnostics.project_ms;
            diagnostics.cache_build_ms = elapsed_ms(cache_build_start);
            diagnostics.cache_entries = loaded_cache.len();
            *cache = Some(loaded_cache);
        } else if let Some(entries) = cache.as_ref() {
            diagnostics.cache_used = true;
            diagnostics.cache_entries = entries.len();
        }
    }

    let sortable_tracks = {
        let cache = track_query_cache.borrow();
        let Some(entries) = cache.as_ref() else {
            return Ok((Vec::new(), diagnostics));
        };

        resolve_sortable_tracks_from_cache(entries, ordered_track_ids)
    };

    Ok((sortable_tracks, diagnostics))
}

pub(crate) fn load_sortable_track_cache_from_connection(
    connection: &Connection,
) -> Result<HashMap<String, SortableTrack>, String> {
    load_sortable_track_cache(connection,None).map(|(cache, _diagnostics)| cache)
}

fn load_sortable_track_cache(
    connection: &Connection, library: Option<&str>,
) -> Result<(HashMap<String, SortableTrack>, SortableTrackLoadDiagnostics), String> {
    let payload_query_start = Instant::now();
    let projection = "SELECT id,
                    library_id,
                    display_title,
                    title,
                    artist,
                    album_artist,
                    album,
                    genre,
                    composer,
                    lyricist,
                    comment,
                    file_name,
                    format,
                    duration,
                    file_size,
                    bitrate,
                    sample_rate,
                    bit_depth,
                    is_favorite,
                    b.artists_json,
                    b.added_at_ms,
                    COALESCE(CAST(f.modified_ns AS INTEGER)/1000000, b.modified_at_ms),
                    COALESCE(b.created_at_ms,b.modified_at_ms,b.added_at_ms)
             FROM track_query_projection t
             LEFT JOIN track_browse_metadata b ON b.track_id=t.id
             LEFT JOIN local_file_tracking f ON f.track_id=t.id";
    let sql = if library.is_some() { format!("{projection} WHERE t.library_id=?1") } else { projection.to_owned() };
    let mut statement = connection.prepare(&sql)
        .map_err(|error| {
            format!("Failed to prepare desktop track cache projection lookup: {error}")
        })?;
    let rows = statement
        .query_map(rusqlite::params_from_iter(library), |row| {
            Ok(SortableTrack {
        search_text: None,
                id: row.get(0)?,
                library_id: row.get(1)?,
                original_index: 0,
                display_title: Some(row.get(2)?),
                title: Some(row.get(3)?),
                artist: Some(row.get(4)?),
                artists: crate::catalog_browse::artist_names(serde_json::from_str::<Vec<String>>(
                    &row.get::<_, Option<String>>(19)?.unwrap_or_else(|| "[]".into())).unwrap_or_default().iter().map(String::as_str)),
                added_at_ms: row.get(20)?,
                modified_at_ms: row.get(21)?,
                created_at_ms: row.get(22)?,
                album_artist: Some(row.get(5)?),
                album: Some(row.get(6)?),
                genre: Some(row.get(7)?),
                composer: Some(row.get(8)?),
                lyricist: Some(row.get(9)?),
                comment: Some(row.get(10)?),
                file_name: Some(row.get(11)?),
                format: Some(row.get(12)?),
                duration: Some(row.get(13)?),
                file_size: Some(nonnegative_i64_to_u64(row.get(14)?)),
                bitrate: Some(nonnegative_i64_to_u64(row.get(15)?)),
                sample_rate: Some(nonnegative_i64_to_u64(row.get(16)?)),
                bit_depth: Some(nonnegative_i64_to_u64(row.get(17)?)),
                is_favorite: row.get::<_, i64>(18)? != 0,
            })
        })
        .map_err(|error| format!("Failed to query desktop track cache projections: {error}"))?;
    let mut sortable_track_cache = HashMap::new();

    for row in rows {
        let mut sortable_track =
            row.map_err(|error| format!("Failed to read desktop track cache projection: {error}"))?;
        sortable_track.search_text = Some(crate::sorting::build_search_text(&sortable_track).into());
        sortable_track_cache.insert(sortable_track.id.clone(), sortable_track);
    }
    let payload_query_ms = elapsed_ms(payload_query_start);

    Ok((
        sortable_track_cache,
        SortableTrackLoadDiagnostics {
            payload_query_ms,
            ..SortableTrackLoadDiagnostics::default()
        },
    ))
}

fn resolve_sortable_tracks_from_cache(
    cache: &HashMap<String, SortableTrack>,
    ordered_track_ids: &[String],
) -> Vec<SortableTrack> {
    let mut sortable_tracks = Vec::with_capacity(ordered_track_ids.len());

    for (original_index, track_id) in ordered_track_ids.iter().enumerate() {
        let Some(cached_track) = cache.get(track_id) else {
            continue;
        };

        let mut sortable_track = cached_track.clone();
        sortable_track.original_index = u32::try_from(original_index).unwrap_or(u32::MAX);
        sortable_tracks.push(sortable_track);
    }

    sortable_tracks
}

fn create_sortable_track(record: &Value, original_index: u32) -> Result<SortableTrack, String> {
    Ok(SortableTrack {
        search_text: None,
        id: required_text_field(record, "id", "desktop queried track")?,
        library_id: required_text_field(record, "libraryId", "desktop queried track")?,
        original_index,
        display_title: optional_text_field(record, "displayTitle"),
        title: optional_text_field(record, "title"),
        artist: optional_text_field(record, "artist"),
        artists: crate::catalog_browse::artist_names(record.get("artists").and_then(Value::as_array)
            .into_iter().flatten().filter_map(Value::as_str)),
        added_at_ms: record.get("importedAt").and_then(Value::as_str)
            .and_then(|value| chrono::DateTime::parse_from_rfc3339(value).ok()).map(|date| date.timestamp_millis()),
        modified_at_ms: record.get("modifiedAtMs").and_then(Value::as_i64),
        created_at_ms: record.get("createdAtMs").and_then(Value::as_i64),
        album_artist: optional_text_field(record, "albumArtist"),
        album: optional_text_field(record, "album"),
        genre: optional_text_field(record, "genre"),
        composer: optional_text_field(record, "composer"),
        lyricist: optional_text_field(record, "lyricist"),
        comment: optional_text_field(record, "comment"),
        file_name: optional_text_field(record, "fileName"),
        format: optional_text_field(record, "format"),
        duration: optional_number_as_f64(record, "duration"),
        file_size: optional_number_as_u64(record, "fileSize")
            .or_else(|| optional_number_as_u64(record, "size")),
        bitrate: optional_number_as_u64(record, "bitrate"),
        sample_rate: optional_number_as_u64(record, "sampleRate"),
        bit_depth: optional_number_as_u64(record, "bitDepth"),
        is_favorite: required_boolean_field(record, "isFavorite", "desktop queried track")?,
    })
}

fn unique_existing_track_ids(
    track_ids: &[String],
    valid_track_ids: &HashSet<String>,
) -> Vec<String> {
    let mut seen_track_ids = HashSet::new();
    let mut next_track_ids = Vec::new();

    for track_id in track_ids {
        if !valid_track_ids.contains(track_id) || seen_track_ids.contains(track_id) {
            continue;
        }

        seen_track_ids.insert(track_id.clone());
        next_track_ids.push(track_id.clone());
    }

    next_track_ids
}
