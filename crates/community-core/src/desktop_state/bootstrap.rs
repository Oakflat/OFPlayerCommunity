impl DesktopStateStore {
    pub fn resolve_navigation_summary(
        &mut self,
        request: &NavigationQueryRequest,
    ) -> Result<NavigationQueryResult, String> {
        let mut connection = self.connection()?;
        self.ensure_catalog_consistency_ready(&mut connection)?;
        resolve_navigation_summary_from_connection(&connection, request)
    }

    pub fn load_bootstrap_snapshot(
        &mut self,
        request: &DesktopBootstrapRequest,
    ) -> Result<DesktopBootstrapSnapshot, String> {
        let total_start = Instant::now();
        let process_start = capture_process_resource_snapshot();
        let mut step_profiles = Vec::new();

        let connection_start = Instant::now();
        let connection_resource_start = capture_process_resource_snapshot();
        let mut connection = self.connection()?;
        let connection_ms = elapsed_ms(connection_start);
        let connection_resource_end = capture_process_resource_snapshot();
        step_profiles.push(build_diagnostic_step_profile(
            "connection",
            connection_ms,
            connection_resource_start.as_ref(),
            connection_resource_end.as_ref(),
        ));

        let revisions_start = Instant::now();
        let revisions_resource_start = capture_process_resource_snapshot();
        let revisions = load_state_revisions_from_connection(&connection)?;
        let revisions_ms = elapsed_ms(revisions_start);
        let revisions_resource_end = capture_process_resource_snapshot();
        step_profiles.push(build_diagnostic_step_profile(
            "revisions",
            revisions_ms,
            revisions_resource_start.as_ref(),
            revisions_resource_end.as_ref(),
        ));

        let preferences_start = Instant::now();
        let preferences_resource_start = capture_process_resource_snapshot();
        let preferences = load_json_from_connection(&connection, PREFERENCES_STATE_KEY)?;
        let preferences_ms = elapsed_ms(preferences_start);
        let preferences_resource_end = capture_process_resource_snapshot();
        step_profiles.push(build_diagnostic_step_profile(
            "preferences",
            preferences_ms,
            preferences_resource_start.as_ref(),
            preferences_resource_end.as_ref(),
        ));

        let session_start = Instant::now();
        let session_resource_start = capture_process_resource_snapshot();
        let session = load_json_from_connection(&connection, SESSION_STATE_KEY)?;
        let session_ms = elapsed_ms(session_start);
        let session_resource_end = capture_process_resource_snapshot();
        step_profiles.push(build_diagnostic_step_profile(
            "session",
            session_ms,
            session_resource_start.as_ref(),
            session_resource_end.as_ref(),
        ));

        let include_catalog_tracks = request.include_catalog_tracks.unwrap_or(false);
        let include_playlist_track_relations =
            request.include_playlist_track_relations.unwrap_or(true);
        let warm_track_query_cache = request.warm_track_query_cache.unwrap_or(true);
        let catalog_cache_ms = 0;
        let catalog_cache_hit = false;
        let catalog_consistency_start = Instant::now();
        let catalog_consistency_resource_start = capture_process_resource_snapshot();
        let ensured_full_catalog = if include_catalog_tracks {
            let snapshot = ensure_catalog_consistency(&mut connection)?;
            let sortable_track_cache = build_sortable_track_cache_from_records(&snapshot.tracks)?;
            *self.track_query_cache.borrow_mut() = Some(sortable_track_cache);
            self.catalog_consistency_checked.set(true);
            Some(snapshot)
        } else {
            ensure_catalog_shell_consistency(&mut connection)?;

            if warm_track_query_cache && self.track_query_cache.borrow().is_none() {
                let sortable_track_cache = load_sortable_track_cache_from_connection(&connection)?;
                *self.track_query_cache.borrow_mut() = Some(sortable_track_cache);
            }

            self.catalog_consistency_checked.set(true);
            None
        };
        let catalog_consistency_ms = elapsed_ms(catalog_consistency_start);
        let catalog_consistency_resource_end = capture_process_resource_snapshot();
        step_profiles.push(build_diagnostic_step_profile(
            "catalogConsistency",
            catalog_consistency_ms,
            catalog_consistency_resource_start.as_ref(),
            catalog_consistency_resource_end.as_ref(),
        ));
        let track_cache_entries = self
            .track_query_cache
            .borrow()
            .as_ref()
            .map(|cache| cache.len())
            .unwrap_or(0);
        let track_cache_warm_ms = if warm_track_query_cache {
            catalog_consistency_ms
        } else {
            0
        };

        let catalog_load_start = Instant::now();
        let catalog_load_resource_start = capture_process_resource_snapshot();
        let catalog = match ensured_full_catalog {
            Some(snapshot) => snapshot,
            None => load_catalog_shell_snapshot_from_connection(
                &connection,
                include_playlist_track_relations,
            )?,
        };
        let catalog_load_ms = elapsed_ms(catalog_load_start);
        let catalog_load_resource_end = capture_process_resource_snapshot();
        step_profiles.push(build_diagnostic_step_profile(
            "catalogLoad",
            catalog_load_ms,
            catalog_load_resource_start.as_ref(),
            catalog_load_resource_end.as_ref(),
        ));
        let catalog_ms = catalog_consistency_ms + catalog_load_ms;
        let catalog_track_count = catalog.tracks.len();
        let catalog_relation_count = catalog.playlist_track_relations.len();

        let history_start = Instant::now();
        let history_resource_start = capture_process_resource_snapshot();
        let history =
            load_recent_history_from_connection(&connection, request.history_limit.unwrap_or(100))?;
        let history_ms = elapsed_ms(history_start);
        let history_resource_end = capture_process_resource_snapshot();
        step_profiles.push(build_diagnostic_step_profile(
            "history",
            history_ms,
            history_resource_start.as_ref(),
            history_resource_end.as_ref(),
        ));

        let navigation_start = Instant::now();
        let navigation_resource_start = capture_process_resource_snapshot();
        let navigation_request = create_navigation_request_from_preferences(preferences.as_ref());
        let navigation =
            resolve_navigation_summary_from_connection(&connection, &navigation_request)?;
        let navigation_ms = elapsed_ms(navigation_start);
        let navigation_resource_end = capture_process_resource_snapshot();
        step_profiles.push(build_diagnostic_step_profile(
            "navigation",
            navigation_ms,
            navigation_resource_start.as_ref(),
            navigation_resource_end.as_ref(),
        ));
        let manifest = self.load_bootstrap_manifest(&revisions);
        let process_end = capture_process_resource_snapshot();

        Ok(DesktopBootstrapSnapshot {
            manifest,
            preferences,
            session,
            catalog,
            history,
            navigation,
            diagnostics: DesktopBootstrapDiagnostics {
                connection_ms,
                revisions_ms,
                preferences_ms,
                session_ms,
                catalog_cache_hit,
                catalog_cache_ms,
                catalog_consistency_ms,
                catalog_load_ms,
                catalog_ms,
                catalog_tracks_included: include_catalog_tracks,
                catalog_track_count,
                catalog_relation_count,
                track_cache_warm_ms,
                track_cache_entries,
                history_ms,
                navigation_ms,
                total_ms: elapsed_ms(total_start),
                process: build_process_resource_diagnostics(
                    process_start.as_ref(),
                    process_end.as_ref(),
                ),
                step_profiles,
            },
        })
    }

    pub fn reset_all_data(&mut self) -> Result<DesktopStateResetResult, String> {
        let mut connection = self.connection()?;
        let preferences = load_json_from_connection(&connection, PREFERENCES_STATE_KEY)?;
        let storage_root = preferences
            .as_ref()
            .and_then(|value| optional_text_field(value, "storageRoot"))
            .filter(|value| !value.trim().is_empty());
        let cleared_managed_storage = storage_root
            .as_deref()
            .map(storage::clear_managed_storage_root)
            .transpose()?
            .flatten();
        let transaction = connection
            .transaction()
            .map_err(|error| format!("Failed to open the desktop reset transaction: {error}"))?;

        transaction
            .execute("DELETE FROM playlist_track_relations", [])
            .map_err(|error| {
                format!("Failed to clear desktop playlist-track relations during reset: {error}")
            })?;
        transaction
            .execute("DELETE FROM tracks", [])
            .map_err(|error| format!("Failed to clear desktop tracks during reset: {error}"))?;
        transaction
            .execute("DELETE FROM playlists", [])
            .map_err(|error| format!("Failed to clear desktop playlists during reset: {error}"))?;
        transaction
            .execute("DELETE FROM libraries", [])
            .map_err(|error| format!("Failed to clear desktop libraries during reset: {error}"))?;
        transaction
            .execute("DELETE FROM playback_history", [])
            .map_err(|error| {
                format!("Failed to clear desktop playback history during reset: {error}")
            })?;
        transaction
            .execute("DELETE FROM playback_history_latest", [])
            .map_err(|error| {
                format!(
                    "Failed to clear desktop playback history latest projection during reset: {error}"
                )
            })?;
        transaction
            .execute("DELETE FROM app_state", [])
            .map_err(|error| format!("Failed to clear desktop app state during reset: {error}"))?;
        transaction
            .commit()
            .map_err(|error| format!("Failed to commit the desktop reset transaction: {error}"))?;

        self.catalog_consistency_checked.set(false);
        self.invalidate_track_query_cache();

        Ok(DesktopStateResetResult {
            managed_storage_deleted: cleared_managed_storage.is_some(),
            managed_storage_path: cleared_managed_storage.map(|path| path.display().to_string()),
        })
    }

    pub fn analyze_storage_usage(&self) -> Result<StorageUsageSnapshot, String> {
        let connection = self.connection()?;
        let preferences = load_json_from_connection(&connection, PREFERENCES_STATE_KEY)?;
        let database_path = self.database_path.as_ref().ok_or_else(|| {
            String::from("Desktop state database was accessed before initialization completed.")
        })?;

        storage_maintenance::analyze_storage_usage(&connection, database_path, preferences.as_ref())
    }

    pub fn collect_storage_garbage(&self) -> Result<StorageGarbageCollectionResult, String> {
        let connection = self.connection()?;
        let preferences = load_json_from_connection(&connection, PREFERENCES_STATE_KEY)?;
        let database_path = self.database_path.as_ref().ok_or_else(|| {
            String::from("Desktop state database was accessed before initialization completed.")
        })?;

        storage_maintenance::collect_storage_garbage(
            &connection,
            database_path,
            preferences.as_ref(),
        )
    }

    pub fn query_collection_tracks(
        &mut self,
        request: &CollectionTrackQueryRequest,
    ) -> Result<QueryTracksResult, String> {
        let total_start = Instant::now();
        let process_start = capture_process_resource_snapshot();
        let mut step_profiles = Vec::new();

        let connection_start = Instant::now();
        let connection_resource_start = capture_process_resource_snapshot();
        let mut connection = self.connection()?;
        let connection_ms = elapsed_ms(connection_start);
        let connection_resource_end = capture_process_resource_snapshot();
        step_profiles.push(build_diagnostic_step_profile(
            "connection",
            connection_ms,
            connection_resource_start.as_ref(),
            connection_resource_end.as_ref(),
        ));

        let catalog_consistency_start = Instant::now();
        let catalog_consistency_resource_start = capture_process_resource_snapshot();
        self.ensure_catalog_consistency_ready(&mut connection)?;
        let catalog_consistency_ms = elapsed_ms(catalog_consistency_start);
        let catalog_consistency_resource_end = capture_process_resource_snapshot();
        step_profiles.push(build_diagnostic_step_profile(
            "catalogConsistency",
            catalog_consistency_ms,
            catalog_consistency_resource_start.as_ref(),
            catalog_consistency_resource_end.as_ref(),
        ));

        query_collection_tracks_from_connection(
            &connection,
            request,
            &self.track_query_cache,
            total_start,
            process_start,
            connection_ms,
            catalog_consistency_ms,
            step_profiles,
        )
    }
}
