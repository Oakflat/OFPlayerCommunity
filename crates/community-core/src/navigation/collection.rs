#[allow(clippy::too_many_arguments)]
pub(crate) fn query_collection_tracks_from_connection(
    connection: &Connection,
    request: &CollectionTrackQueryRequest,
    track_query_cache: &RefCell<Option<HashMap<String, SortableTrack>>>,
    total_start: Instant,
    process_start: Option<ProcessResourceSnapshot>,
    connection_ms: u64,
    catalog_consistency_ms: u64,
    mut step_profiles: Vec<DiagnosticStepProfile>,
) -> Result<QueryTracksResult, String> {
    let collection_resolve_start = Instant::now();
    let library_headers_start = Instant::now();
    let library_headers_resource_start = crate::diagnostics::capture_process_resource_snapshot();
    let libraries = load_library_headers(connection)?;
    let library_headers_ms = elapsed_ms(library_headers_start);
    let library_headers_resource_end = crate::diagnostics::capture_process_resource_snapshot();
    step_profiles.push(build_diagnostic_step_profile(
        "libraryHeaders",
        library_headers_ms,
        library_headers_resource_start.as_ref(),
        library_headers_resource_end.as_ref(),
    ));
    let Some(active_library_id) =
        resolve_active_library_id(&libraries, request.active_library.as_deref())
    else {
        let mut diagnostics = QueryTracksDiagnostics::default();
        let process_end = crate::diagnostics::capture_process_resource_snapshot();
        diagnostics.connection_ms = connection_ms;
        diagnostics.catalog_consistency_ms = catalog_consistency_ms;
        diagnostics.library_headers_ms = library_headers_ms;
        diagnostics.total_ms = elapsed_ms(total_start);
        diagnostics.process =
            build_process_resource_diagnostics(process_start.as_ref(), process_end.as_ref());
        diagnostics.step_profiles = step_profiles;
        return Ok(QueryTracksResult {
            total_count: 0,
            collection_total_count: 0,
            offset: 0,
            available_formats: Vec::new(),
            track_ids: Vec::new(),
            rows: Vec::new(),
            diagnostics,
        });
    };

    let playlist_headers_start = Instant::now();
    let playlist_headers_resource_start = crate::diagnostics::capture_process_resource_snapshot();
    let playlists = load_playlist_headers_for_library(connection, &active_library_id)?;
    let playlist_headers_ms = elapsed_ms(playlist_headers_start);
    let playlist_headers_resource_end = crate::diagnostics::capture_process_resource_snapshot();
    step_profiles.push(build_diagnostic_step_profile(
        "playlistHeaders",
        playlist_headers_ms,
        playlist_headers_resource_start.as_ref(),
        playlist_headers_resource_end.as_ref(),
    ));
    let default_collection_key = resolve_default_collection_key(&playlists);
    let active_collection_key = resolve_active_collection_key(
        request.active_collection_ref.as_deref(),
        &playlists,
        default_collection_key.as_deref(),
    );

    if matches!(
        active_collection_key.as_deref().map(parse_collection_ref),
        Some(CollectionRefKind::View(SMART_VIEW_RECENTLY_PLAYED))
    ) {
        let collection_resolve_ms = elapsed_ms(collection_resolve_start);
        return query_recently_played_tracks_from_connection(
            connection,
            request,
            &active_library_id,
            total_start,
            process_start,
            connection_ms,
            catalog_consistency_ms,
            library_headers_ms,
            playlist_headers_ms,
            collection_resolve_ms,
            step_profiles,
        );
    }

    let library_track_ids_start = Instant::now();
    let library_track_ids_resource_start = crate::diagnostics::capture_process_resource_snapshot();
    let library_track_ids = load_library_track_ids_by_order(connection, &active_library_id)?;
    let library_track_ids_ms = elapsed_ms(library_track_ids_start);
    let library_track_ids_resource_end = crate::diagnostics::capture_process_resource_snapshot();
    step_profiles.push(build_diagnostic_step_profile(
        "libraryTrackIds",
        library_track_ids_ms,
        library_track_ids_resource_start.as_ref(),
        library_track_ids_resource_end.as_ref(),
    ));
    // Existing user playlists keep their explicit IDs, including alternate sources.
    let library_track_id_set = library_track_ids.iter().cloned().collect::<HashSet<_>>();
    let library_track_count = library_track_ids.len();
    let collection_track_ids_start = Instant::now();
    let collection_track_ids_resource_start =
        crate::diagnostics::capture_process_resource_snapshot();
    let collection_track_ids = match active_collection_key.as_deref().map(parse_collection_ref) {
        Some(CollectionRefKind::Playlist(playlist_id)) => {
            let playlist = playlists.iter().find(|playlist| playlist.id == playlist_id);

            if playlist.and_then(|playlist| playlist.system_key.as_deref())
                == Some(SYSTEM_PLAYLIST_ALL_TRACKS_KEY)
            {
                library_track_ids.clone()
            } else {
                load_playlist_track_ids(connection, playlist_id, &library_track_id_set)?
            }
        }
        Some(CollectionRefKind::View(view_key)) => match view_key {
            SMART_VIEW_RECENT_IMPORTS => {
                load_library_track_ids_by_import_date(connection, &active_library_id)?
            }
            SMART_VIEW_RECENTLY_PLAYED => {
                load_recently_played_track_ids(connection, &active_library_id)?
            }
            SMART_VIEW_FAVORITES => load_favorite_track_ids(connection, &active_library_id)?,
            SMART_VIEW_CURRENT_QUEUE => {
                load_current_queue_track_ids(connection)?
            }
            SMART_VIEW_ALBUMS | SMART_VIEW_ARTISTS => library_track_ids.clone(),
            _ => Vec::new(),
        },
        _ => library_track_ids.clone(),
    };
    let collection_track_ids_ms = elapsed_ms(collection_track_ids_start);
    let collection_track_ids_resource_end = crate::diagnostics::capture_process_resource_snapshot();
    step_profiles.push(build_diagnostic_step_profile(
        "collectionTrackIds",
        collection_track_ids_ms,
        collection_track_ids_resource_start.as_ref(),
        collection_track_ids_resource_end.as_ref(),
    ));
    let collection_track_count = collection_track_ids.len();
    let collection_resolve_ms = elapsed_ms(collection_resolve_start);

    let sortable_tracks_start = Instant::now();
    let sortable_tracks_resource_start = crate::diagnostics::capture_process_resource_snapshot();
    let (sortable_tracks, sortable_track_diagnostics) =
        load_sortable_tracks_for_ids(connection, &collection_track_ids, track_query_cache)?;
    let sortable_tracks_ms = elapsed_ms(sortable_tracks_start);
    let sortable_tracks_resource_end = crate::diagnostics::capture_process_resource_snapshot();
    step_profiles.push(build_diagnostic_step_profile(
        "sortableTracks",
        sortable_tracks_ms,
        sortable_tracks_resource_start.as_ref(),
        sortable_tracks_resource_end.as_ref(),
    ));

    let query_tracks_start = Instant::now();
    let query_tracks_resource_start = crate::diagnostics::capture_process_resource_snapshot();
    let mut result = query_tracks(QueryTracksRequest {
        search_query: request.search_query.clone(),
        type_filter: request.type_filter.clone(),
        // A queue is already ordered by the playback session. Re-sorting it as
        // "recent" used to reverse the order shown by the current-queue page.
        sort_option: if active_collection_key.as_deref() == Some("view:current-queue") {
            String::from("manual")
        } else {
            request.sort_option.clone()
        },
        offset: request.offset,
        limit: request.limit,
        include_track_ids: request.include_track_ids,
        tracks: sortable_tracks,
    })?;
    let query_tracks_ms = elapsed_ms(query_tracks_start);
    let query_tracks_resource_end = crate::diagnostics::capture_process_resource_snapshot();
    step_profiles.push(build_diagnostic_step_profile(
        "queryTracks",
        query_tracks_ms,
        query_tracks_resource_start.as_ref(),
        query_tracks_resource_end.as_ref(),
    ));
    step_profiles.extend(result.diagnostics.step_profiles.clone());
    let process_end = crate::diagnostics::capture_process_resource_snapshot();
    result.diagnostics.connection_ms = connection_ms;
    result.diagnostics.catalog_consistency_ms = catalog_consistency_ms;
    result.diagnostics.library_headers_ms = library_headers_ms;
    result.diagnostics.playlist_headers_ms = playlist_headers_ms;
    result.diagnostics.library_track_ids_ms = library_track_ids_ms;
    result.diagnostics.collection_track_ids_ms = collection_track_ids_ms;
    result.diagnostics.library_track_count = library_track_count;
    result.diagnostics.collection_track_count = collection_track_count;
    result.diagnostics.collection_resolve_ms = collection_resolve_ms;
    result.diagnostics.sortable_tracks_ms = sortable_tracks_ms;
    result.diagnostics.payload_query_ms = sortable_track_diagnostics.payload_query_ms;
    result.diagnostics.payload_deserialize_ms = sortable_track_diagnostics.payload_deserialize_ms;
    result.diagnostics.sortable_project_ms = sortable_track_diagnostics.project_ms;
    result.diagnostics.track_cache_used = sortable_track_diagnostics.cache_used;
    result.diagnostics.track_cache_build_ms = sortable_track_diagnostics.cache_build_ms;
    result.diagnostics.track_cache_entries = sortable_track_diagnostics.cache_entries;
    result.diagnostics.total_ms = elapsed_ms(total_start);
    result.diagnostics.process =
        build_process_resource_diagnostics(process_start.as_ref(), process_end.as_ref());
    result.diagnostics.step_profiles = step_profiles;
    Ok(result)
}
