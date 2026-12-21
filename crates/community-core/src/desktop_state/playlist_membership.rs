impl DesktopStateStore {
    pub fn add_track_to_playlist(
        &self,
        request: &PlaylistTrackMutationRequest,
    ) -> Result<PlaylistTrackMutationResult, String> {
        let mut connection = self.connection()?;
        let transaction = connection.transaction().map_err(|error| {
            format!("Failed to open the desktop add-track-to-playlist transaction: {error}")
        })?;

        let playlist = load_required_playlist_value(&transaction, &request.playlist_id)?;
        assert_user_playlist(&playlist)?;
        let track = load_required_track_value(&transaction, &request.track_id)?;
        ensure_track_matches_playlist_library(&track, &playlist)?;

        let existing_relations = load_playlist_relation_values(&transaction, &request.playlist_id)?;

        if let Some(existing_relation) = existing_relations
            .iter()
            .find(|relation| {
                relation_track_id(relation).as_deref() == Some(request.track_id.as_str())
            })
            .cloned()
        {
            return Ok(PlaylistTrackMutationResult {
                relation: Some(existing_relation),
                relations: existing_relations,
            });
        }

        let insert_index = request
            .index
            .map(|index| index.min(existing_relations.len()))
            .unwrap_or(existing_relations.len());
        let mut next_relations = existing_relations;

        next_relations.insert(
            insert_index,
            create_playlist_track_relation_value(
                &request.playlist_id,
                &request.track_id,
                insert_index,
                None,
            ),
        );

        let normalized_relations = normalize_playlist_relation_orders(next_relations)?;
        let relation = normalized_relations
            .iter()
            .find(|relation| {
                relation_track_id(relation).as_deref() == Some(request.track_id.as_str())
            })
            .cloned();

        upsert_playlist_track_relations(&transaction, &normalized_relations)?;
        transaction.commit().map_err(|error| {
            format!("Failed to commit desktop add-track-to-playlist transaction: {error}")
        })?;
        self.mark_catalog_structure_changed()?;

        Ok(PlaylistTrackMutationResult {
            relation,
            relations: normalized_relations,
        })
    }

    pub fn remove_track_from_playlist(
        &self,
        request: &PlaylistTrackRemoveRequest,
    ) -> Result<PlaylistTrackRemoveResult, String> {
        let mut connection = self.connection()?;
        let transaction = connection.transaction().map_err(|error| {
            format!("Failed to open the desktop remove-track-from-playlist transaction: {error}")
        })?;

        let playlist = load_required_playlist_value(&transaction, &request.playlist_id)?;
        assert_user_playlist(&playlist)?;

        let current_relations = load_playlist_relation_values(&transaction, &request.playlist_id)?;
        let relation_to_delete = current_relations
            .iter()
            .find(|relation| {
                relation_track_id(relation).as_deref() == Some(request.track_id.as_str())
            })
            .cloned();

        let Some(relation_to_delete) = relation_to_delete else {
            return Ok(PlaylistTrackRemoveResult {
                deleted_relation_id: None,
                relations: current_relations,
            });
        };

        let deleted_relation_id =
            required_text_field(&relation_to_delete, "id", "desktop playlist-track relation")?;
        let normalized_relations = normalize_playlist_relation_orders(
            current_relations
                .into_iter()
                .filter(|relation| {
                    relation_id(relation).as_deref() != Some(deleted_relation_id.as_str())
                })
                .collect(),
        )?;

        delete_records_in_transaction(
            &transaction,
            "playlist_track_relations",
            std::slice::from_ref(&deleted_relation_id),
            "desktop playlist-track relations",
        )?;
        upsert_playlist_track_relations(&transaction, &normalized_relations)?;
        transaction.commit().map_err(|error| {
            format!("Failed to commit desktop remove-track-from-playlist transaction: {error}")
        })?;
        self.mark_catalog_structure_changed()?;

        Ok(PlaylistTrackRemoveResult {
            deleted_relation_id: Some(deleted_relation_id),
            relations: normalized_relations,
        })
    }

    pub fn reorder_playlist_tracks(
        &self,
        request: &PlaylistTrackReorderRequest,
    ) -> Result<Vec<Value>, String> {
        let mut connection = self.connection()?;
        let transaction = connection.transaction().map_err(|error| {
            format!("Failed to open the desktop playlist-track reorder transaction: {error}")
        })?;

        let playlist = load_required_playlist_value(&transaction, &request.playlist_id)?;
        if playlist.get("kind").and_then(Value::as_str) == Some("system")
            && playlist.get("systemKey").and_then(Value::as_str) == Some("all-tracks")
        {
            // "All tracks" is backed by libraryOrder, not playlist relations.
            // Other system playlists remain immutable.
            let library_id = required_text_field(&playlist, "libraryId", "desktop playlist")?;
            let mut tracks = load_library_track_values(&transaction, &library_id)?;
            let positions: HashMap<&str, usize> = request.ordered_track_ids.iter()
                .enumerate().map(|(index, id)| (id.as_str(), index)).collect();
            tracks.sort_by_key(|track| track.get("id").and_then(Value::as_str)
                .and_then(|id| positions.get(id)).copied().unwrap_or(usize::MAX));
            let tracks = normalize_library_track_orders(tracks)?;
            upsert_tracks(&transaction, &tracks)?;
            transaction.commit().map_err(|error| format!("Failed to commit library-track order: {error}"))?;
            self.mark_catalog_structure_changed()?;
            return Ok(tracks);
        }
        assert_user_playlist(&playlist)?;

        let current_relations = load_playlist_relation_values(&transaction, &request.playlist_id)?;
        let reordered_relations =
            reorder_playlist_relation_values(current_relations, &request.ordered_track_ids)?;

        upsert_playlist_track_relations(&transaction, &reordered_relations)?;
        transaction.commit().map_err(|error| {
            format!("Failed to commit desktop playlist-track reorder transaction: {error}")
        })?;
        self.mark_catalog_structure_changed()?;

        Ok(reordered_relations)
    }

    #[cfg(test)]
    pub fn delete_track_from_library(
        &self,
        request: &TrackDeleteRequest,
    ) -> Result<TrackDeleteResult, String> {
        let mut connection = self.connection()?;
        let transaction = connection.transaction().map_err(|error| {
            format!("Failed to open the desktop delete-track-from-library transaction: {error}")
        })?;

        let track = load_required_track_value(&transaction, &request.track_id)?;
        let library_id = required_text_field(&track, "libraryId", "desktop track")?;
        let deleted_relation_ids =
            load_relation_ids_for_track_delete(&transaction, &request.track_id)?;

        remember_deleted_import_paths_for_tracks(&transaction, std::slice::from_ref(&track))?;
        delete_records_in_transaction(
            &transaction,
            "playlist_track_relations",
            &deleted_relation_ids,
            "desktop playlist-track relations",
        )?;
        delete_records_in_transaction(
            &transaction,
            "tracks",
            std::slice::from_ref(&request.track_id),
            "desktop tracks",
        )?;

        let remaining_tracks = load_library_track_values(&transaction, &library_id)?;
        let reordered_tracks = normalize_library_track_orders(remaining_tracks)?;
        upsert_tracks(&transaction, &reordered_tracks)?;
        bump_state_revisions_in_connection(&transaction, &[REVISION_CATALOG_STATE_KEY, REVISION_NAVIGATION_STATE_KEY])?;
        transaction.commit().map_err(|error| {
            format!("Failed to commit desktop delete-track-from-library transaction: {error}")
        })?;
        self.invalidate_after_background_import();

        Ok(TrackDeleteResult {
            deleted_track_id: request.track_id.clone(),
            deleted_relation_ids,
            library_id,
            reordered_tracks,
        })
    }

    pub fn delete_tracks_from_library(
        &self,
        request: &TrackBatchDeleteRequest,
    ) -> Result<TrackBatchDeleteResult, String> {
        let mut normalized_track_ids = Vec::new();
        let mut seen_track_ids = HashSet::new();

        for track_id in &request.track_ids {
            let normalized = track_id.trim();

            if normalized.is_empty() || !seen_track_ids.insert(normalized.to_string()) {
                continue;
            }

            normalized_track_ids.push(normalized.to_string());
        }

        if normalized_track_ids.is_empty() {
            return Ok(TrackBatchDeleteResult::default());
        }

        let mut connection = self.connection()?;
        let transaction = connection.transaction().map_err(|error| {
            format!("Failed to open the desktop batch delete-tracks transaction: {error}")
        })?;

        let mut deleted_tracks = Vec::with_capacity(normalized_track_ids.len());
        let mut deleted_relation_ids = Vec::new();
        let mut library_ids = Vec::new();
        let mut seen_library_ids = HashSet::new();

        for track_id in &normalized_track_ids {
            let track = load_required_track_value(&transaction, track_id)?;
            let library_id = required_text_field(&track, "libraryId", "desktop track")?;

            if seen_library_ids.insert(library_id.clone()) {
                library_ids.push(library_id);
            }

            deleted_relation_ids
                .extend(load_relation_ids_for_track_delete(&transaction, track_id)?);
            deleted_tracks.push(track);
        }

        deleted_relation_ids.sort();
        deleted_relation_ids.dedup();

        remember_deleted_import_paths_for_tracks(&transaction, &deleted_tracks)?;
        delete_records_in_transaction(
            &transaction,
            "playlist_track_relations",
            &deleted_relation_ids,
            "desktop playlist-track relations",
        )?;
        delete_records_in_transaction(
            &transaction,
            "tracks",
            &normalized_track_ids,
            "desktop tracks",
        )?;

        let mut reordered_tracks = Vec::new();

        for library_id in &library_ids {
            let remaining_tracks = load_library_track_values(&transaction, library_id)?;
            let library_reordered_tracks = normalize_library_track_orders(remaining_tracks)?;

            if !library_reordered_tracks.is_empty() {
                upsert_tracks(&transaction, &library_reordered_tracks)?;
                reordered_tracks.extend(library_reordered_tracks);
            }
        }

        transaction.commit().map_err(|error| {
            format!("Failed to commit desktop batch delete-tracks transaction: {error}")
        })?;
        self.mark_catalog_structure_changed()?;

        Ok(TrackBatchDeleteResult {
            deleted_track_ids: normalized_track_ids,
            deleted_relation_ids,
            library_ids,
            reordered_tracks,
        })
    }
}
