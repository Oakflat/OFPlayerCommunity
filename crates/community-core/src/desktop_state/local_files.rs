impl DesktopStateStore {
    #[cfg(test)]
    pub fn invalidate_missing_local_indexed_tracks(
        &self,
        request: &LocalIndexInvalidationRequest,
    ) -> Result<LocalIndexInvalidationResult, String> {
        let mut connection = self.connection()?;
        let transaction = connection.transaction().map_err(|error| {
            format!("Failed to open the desktop local index invalidation transaction: {error}")
        })?;

        ensure_library_exists(&transaction, &request.library_id)?;

        let existing_tracks = load_library_track_values(&transaction, &request.library_id)?;
        let discovered_paths = request
            .discovered_paths
            .iter()
            .map(|path| normalize_import_path(path))
            .filter(|path| !path.is_empty())
            .collect::<HashSet<_>>();
        let normalized_directories = collect_normalized_scan_directories(&request.directories);
        let mut invalidated_track_ids = Vec::new();
        let mut invalidated_relation_ids = Vec::new();

        for track in &existing_tracks {
            if !is_local_indexed_track(track) {
                continue;
            }

            let Some(source_path) = optional_track_source_text(track, "path") else {
                continue;
            };
            let normalized_source_path = normalize_import_path(&source_path);

            if normalized_source_path.is_empty()
                || discovered_paths.contains(&normalized_source_path)
                || !path_matches_scan_directories(&normalized_source_path, &normalized_directories)
                || PathBuf::from(&source_path).is_file()
            {
                continue;
            }

            let track_id = required_text_field(track, "id", "desktop track")?;
            invalidated_relation_ids
                .extend(load_relation_ids_for_track_delete(&transaction, &track_id)?);
            invalidated_track_ids.push(track_id);
        }

        if invalidated_track_ids.is_empty() {
            transaction.commit().map_err(|error| {
                format!("Failed to commit empty local index invalidation transaction: {error}")
            })?;
            return Ok(LocalIndexInvalidationResult::default());
        }

        delete_records_in_transaction(
            &transaction,
            "playlist_track_relations",
            &invalidated_relation_ids,
            "desktop playlist-track relations",
        )?;
        delete_records_in_transaction(
            &transaction,
            "tracks",
            &invalidated_track_ids,
            "desktop tracks",
        )?;

        let remaining_tracks = load_library_track_values(&transaction, &request.library_id)?;
        let reordered_tracks = normalize_library_track_orders(remaining_tracks)?;
        upsert_tracks(&transaction, &reordered_tracks)?;
        bump_state_revisions_in_connection(
            &transaction,
            &[REVISION_CATALOG_STATE_KEY, REVISION_NAVIGATION_STATE_KEY],
        )?;
        transaction.commit().map_err(|error| {
            format!("Failed to commit local index invalidation transaction: {error}")
        })?;

        self.catalog_consistency_checked.set(false);
        self.invalidate_track_query_cache();

        Ok(LocalIndexInvalidationResult {
            invalidated_track_ids,
            invalidated_relation_ids,
            reordered_tracks,
        })
    }

    /// Native-host scan preview only. This does not mutate catalog or playlist membership.
    #[cfg(test)]
    pub fn preview_missing_local_indexed_tracks(
        &self,
        request: &LocalIndexInvalidationRequest,
    ) -> Result<MissingIndexedTrackReport, String> {
        self.preview_missing_local_indexed_tracks_scanned(request, None)
    }

    pub fn preview_missing_local_indexed_tracks_scanned(
        &self,
        request: &LocalIndexInvalidationRequest,
        scanned: Option<&crate::fast_index::ScanStats>,
    ) -> Result<MissingIndexedTrackReport, String> {
        let mut connection = self.connection()?;
        let transaction = connection.transaction().map_err(|error| error.to_string())?;
        ensure_library_exists(&transaction, &request.library_id)?;
        let discovered = if scanned.is_some() {
            HashSet::new()
        } else {
            request.discovered_paths.iter().map(|path| normalize_scanned_path(path)).collect::<HashSet<_>>()
        };
        let discovered_contains = |path: &str| discovered.contains(path)
            || scanned.is_some_and(|scanned| scanned.contains_key(path));
        let roots = canonical_scan_roots(&request.directories)?;
        let mut result = MissingIndexedTrackReport::default();
        let mut playlists = HashSet::new();
        let mut tracks = transaction.prepare(
            "SELECT id, json_extract(payload_json,'$.title'), json_extract(payload_json,'$.displayTitle'),
                    json_extract(payload_json,'$.source.path')
             FROM tracks WHERE library_id=?1
               AND trim(json_extract(payload_json,'$.source.kind'))='native-file'
               AND json_type(payload_json,'$.source.indexed')='true'
             ORDER BY library_order, imported_at_text, id",
        ).map_err(|e| e.to_string())?;
        let rows = tracks.query_map([&request.library_id], |row| Ok((
            row.get::<_, String>(0)?, row.get::<_, Option<String>>(1)?,
            row.get::<_, Option<String>>(2)?, row.get::<_, Option<String>>(3)?,
        ))).map_err(|e| e.to_string())?;
        for row in rows {
            let (id, title, display_title, path) = row.map_err(|e| e.to_string())?;
            let Some(path) = path.map(|path| path.trim().to_owned()).filter(|path| !path.is_empty()) else { continue };
            let direct = normalize_scan_comparison_path(&path);
            if discovered_contains(&direct) { continue; }
            let normalized = normalize_scanned_path(&path);
            if !path_matches_scan_directories(&normalized, &roots)
                || discovered_contains(&normalized) || !source_path_is_missing(&path) { continue; }
            let mut statement = transaction.prepare(
                "SELECT playlist_id FROM playlist_track_relations WHERE track_id = ?1")
                .map_err(|error| error.to_string())?;
            let relations = statement.query_map([&id], |row| row.get::<_, String>(0))
                .map_err(|error| error.to_string())?;
            let mut relation_count = 0;
            for relation in relations {
                playlists.insert(relation.map_err(|error| error.to_string())?);
                relation_count += 1;
            }
            result.missing_tracks.push(MissingIndexedTrack {
                track_id: id,
                title: display_title.or(title).unwrap_or_else(|| "未命名曲目".into()),
                source_path: path,
                playlist_relation_count: relation_count,
            });
        }
        result.affected_playlist_count = playlists.len();
        Ok(result)
    }

    /// Confirmed native-host cleanup. The caller supplies paths from a completed scan
    /// snapshot; every row and filesystem fact is checked again inside one transaction.
    pub fn cleanup_confirmed_missing_local_indexed_tracks(
        &self,
        library_id: &str,
        directories: &[String],
        selected: &[(String, String)],
    ) -> Result<MissingIndexedTrackCleanupResult, String> {
        require_reachable_scan_roots(directories)?;
        let roots = canonical_scan_roots(directories)?;
        let mut connection = self.connection()?;
        let transaction = connection.transaction().map_err(|error| error.to_string())?;
        ensure_library_exists(&transaction, library_id)?;
        let existing = load_library_track_values(&transaction, library_id)?;
        let by_id = existing.iter().filter_map(|track| track.get("id")
            .and_then(Value::as_str).map(|id| (id.to_string(), track)))
            .collect::<HashMap<_, _>>();
        let mut result = MissingIndexedTrackCleanupResult::default();
        for (id, expected_path) in selected {
            let Some(track) = by_id.get(id) else { result.skipped_track_ids.push(id.clone()); continue; };
            let current_path = optional_track_source_text(track, "path");
            if !is_local_indexed_track(track)
                || current_path.as_deref() != Some(expected_path.as_str())
                || !path_matches_scan_directories(&normalize_scanned_path(expected_path), &roots)
                || !source_path_is_missing(expected_path) {
                result.skipped_track_ids.push(id.clone());
                continue;
            }
            result.deleted_relation_ids.extend(load_relation_ids_for_track_delete(&transaction, id)?);
            result.deleted_track_ids.push(id.clone());
        }
        if !result.deleted_track_ids.is_empty() {
            delete_records_in_transaction(&transaction, "playlist_track_relations",
                &result.deleted_relation_ids, "desktop playlist-track relations")?;
            delete_records_in_transaction(&transaction, "tracks", &result.deleted_track_ids,
                "desktop tracks")?;
            let reordered = normalize_library_track_orders(
                load_library_track_values(&transaction, library_id)?)?;
            upsert_tracks(&transaction, &reordered)?;
            bump_state_revisions_in_connection(&transaction,
                &[REVISION_CATALOG_STATE_KEY, REVISION_NAVIGATION_STATE_KEY])?;
        }
        transaction.commit().map_err(|error| error.to_string())?;
        if !result.deleted_track_ids.is_empty() {
            self.catalog_consistency_checked.set(false);
            self.invalidate_track_query_cache();
        }
        Ok(result)
    }

    pub fn local_track_paths(&self, ids: &[String]) -> Result<Value, String> {
        if ids.len() > 256 { return Err("Too many local path requests".into()); }
        let db = self.connection()?;
        let mut query = db.prepare("SELECT json_extract(payload_json,'$.source.path') FROM tracks WHERE id=?1 AND json_extract(payload_json,'$.source.kind')='native-file' AND json_extract(payload_json,'$.source.indexed')=1").map_err(|e| e.to_string())?;
        let mut paths = Vec::new();
        for id in ids {
            let path: Option<String> = query.query_row([id], |r| r.get(0)).optional().map_err(|e| e.to_string())?.flatten();
            if let Some(path) = path { paths.push(json!({"id": id, "path": path})); }
        }
        Ok(json!(paths))
    }

    pub fn relink_local_track(&self, id: &str, previous: &str, path: &str) -> Result<Value, String> {
        let mut db = self.connection()?;
        let result = crate::file_tracking::relink_selected_file(&mut db, id, previous, path)?;
        self.invalidate_after_background_import();
        Ok(result)
    }

    pub fn update_track(&self, track_id: &str, patch: &Value) -> Result<Option<Value>, String> {
        let mut connection = self.connection()?;
        let transaction = connection
            .transaction_with_behavior(rusqlite::TransactionBehavior::Immediate)
            .map_err(|error| format!("Failed to open desktop track update transaction: {error}"))?;
        let Some(mut current_track) = Self::get_track_from_connection(&transaction, track_id, false)? else {
            return Ok(None);
        };
        let should_clear_artwork = patch
            .get("artwork")
            .and_then(Value::as_str)
            .is_some_and(|value| value.trim().is_empty());
        let should_return_artwork = patch.get("artwork").is_some();

        merge_json_values(&mut current_track, patch);
        upsert_tracks(&transaction, &[current_track.clone()])?;
        if should_clear_artwork {
            delete_track_artwork(&transaction, track_id)?;
        }
        bump_state_revisions_in_connection(&transaction, &[REVISION_CATALOG_STATE_KEY, REVISION_NAVIGATION_STATE_KEY])?;
        transaction
            .commit()
            .map_err(|error| format!("Failed to commit desktop track update: {error}"))?;
        self.invalidate_track_query_cache();
        self.get_track(track_id, should_return_artwork)
    }

    pub fn set_track_favorite(&self, request: &TrackFavoriteRequest) -> Result<Value, String> {
        let mut connection = self.connection()?;
        let transaction = connection.transaction().map_err(|error| {
            format!("Failed to open the desktop track favorite transaction: {error}")
        })?;

        let mut track = load_required_track_value(&transaction, &request.track_id)?;
        let updated_at = current_iso_timestamp();

        set_bool_field(
            &mut track,
            "isFavorite",
            request.is_favorite,
            "desktop track",
        )?;
        set_string_field(&mut track, "updatedAt", updated_at, "desktop track")?;

        upsert_tracks(&transaction, &[track.clone()])?;
        bump_state_revisions_in_connection(&transaction, &[REVISION_CATALOG_STATE_KEY, REVISION_NAVIGATION_STATE_KEY])?;
        transaction
            .commit()
            .map_err(|error| format!("Failed to commit desktop track favorite update: {error}"))?;
        self.invalidate_track_query_cache();

        Ok(track)
    }

    #[cfg(test)]
    pub fn toggle_track_favorite(&self, track_id: &str) -> Result<Value, String> {
        let mut connection = self.connection()?;
        let transaction = connection.transaction().map_err(|error| {
            format!("Failed to open the desktop track favorite toggle transaction: {error}")
        })?;

        let mut track = load_required_track_value(&transaction, track_id)?;
        let is_favorite = required_boolean_field(&track, "isFavorite", "desktop track")?;
        let updated_at = current_iso_timestamp();

        set_bool_field(&mut track, "isFavorite", !is_favorite, "desktop track")?;
        set_string_field(&mut track, "updatedAt", updated_at, "desktop track")?;

        upsert_tracks(&transaction, &[track.clone()])?;
        bump_state_revisions_in_connection(&transaction, &[REVISION_CATALOG_STATE_KEY, REVISION_NAVIGATION_STATE_KEY])?;
        transaction
            .commit()
            .map_err(|error| format!("Failed to commit desktop track favorite toggle: {error}"))?;
        self.invalidate_track_query_cache();

        Ok(track)
    }

    #[cfg(test)]
    pub fn delete_tracks(&self, ids: &[String]) -> Result<(), String> {
        let mut connection = self.connection()?;
        let tx = connection.transaction().map_err(|e| e.to_string())?;
        delete_records_in_transaction(&tx, "tracks", ids, "desktop tracks")?;
        bump_state_revisions_in_connection(&tx, &[REVISION_CATALOG_STATE_KEY, REVISION_NAVIGATION_STATE_KEY])?;
        tx.commit().map_err(|e| e.to_string())?;
        self.invalidate_after_background_import();
        Ok(())
    }
}
