impl DesktopStateStore {
    pub fn load_catalog_snapshot(
        &mut self,
        track_artwork_mode: Option<&str>,
    ) -> Result<CatalogSnapshot, String> {
        let mut connection = self.connection()?;
        let mut snapshot = ensure_catalog_consistency(&mut connection)?;
        let sortable_track_cache = build_sortable_track_cache_from_records(&snapshot.tracks)?;
        *self.track_query_cache.borrow_mut() = Some(sortable_track_cache);
        self.catalog_consistency_checked.set(true);
        snapshot.tracks = apply_track_artwork_snapshot_mode(
            &connection,
            snapshot.tracks,
            parse_track_artwork_snapshot_mode(track_artwork_mode),
        )?;
        Ok(snapshot)
    }

    pub fn load_catalog_structure(&mut self) -> Result<Value, String> {
        let mut connection = self.connection()?;
        self.ensure_catalog_consistency_ready(&mut connection)?;
        let tx = connection.transaction().map_err(|e| e.to_string())?;
        let shell = load_catalog_shell_snapshot_from_connection(&tx, false)?;
        let mut value = serde_json::to_value(shell)
            .map_err(|error| format!("Failed to encode the desktop catalog structure: {error}"))?;
        value["catalogRevision"] = json!(crate::browse_cache::revision(&tx)?.to_string());
        tx.commit().map_err(|error| error.to_string())?;
        Ok(value)
    }

    /// 分组摘要（W2 专辑/艺术家浏览）。
    pub fn group_summary(&self, active_library: Option<&str>, group_kind: &str) -> Result<Value, String> {
        self.group_summary_filtered(active_library, group_kind, None)
    }

    pub fn group_summary_filtered(&self, active_library: Option<&str>, group_kind: &str, artist_filter: Option<&str>) -> Result<Value, String> {
        let connection = self.connection()?;
        crate::navigation::query_cached_group_summary(
            &connection, active_library, group_kind, artist_filter, &mut self.browse_cache.borrow_mut(),
        )
    }

    pub fn album_year_summary(
        &self,
        active_library: &str,
    ) -> Result<crate::album_year_browse::AlbumYearSummary, String> {
        let connection = self.connection()?;
        let exists: bool = connection.query_row("SELECT EXISTS(SELECT 1 FROM libraries WHERE id=?1)",
            [active_library], |row| row.get(0)).map_err(|e| e.to_string())?;
        if !exists {
            return Err("Library not found.".into());
        }
        let value = crate::browse_cache::get(
            &connection, active_library, crate::browse_cache::YEARS, &mut self.browse_cache.borrow_mut(),
        )?;
        serde::Deserialize::deserialize(&*value).map_err(|error| error.to_string())
    }

    pub fn warm_browse_cache(&self, library: &str) -> Result<(), String> {
        crate::browse_cache::get(&self.connection()?, library, crate::browse_cache::COUNTS,
            &mut self.browse_cache.borrow_mut()).map(|_| ())
    }

    pub fn stored_audio_metadata_overview(
        &self,
        active_library: &str,
    ) -> Result<crate::stored_audio_metadata::StoredAudioMetadataOverview, String> {
        let connection = self.connection()?;
        crate::stored_audio_metadata::summary(&connection, active_library)
    }

    /// 分组内曲目查询（W2）：搜索/排序/分页语义与集合查询一致。
    pub fn query_group_tracks(
        &self,
        request: &crate::desktop_types::GroupTrackQueryRequest,
    ) -> Result<QueryTracksResult, String> {
        let connection = self.connection()?;

        crate::navigation::query_group_tracks_from_connection(
            &connection,
            &request.group_kind,
            &request.group_key,
            request.artist_filter.as_deref(),
            request.active_library.as_deref(),
            &request.search_query,
            &request.type_filter,
            &request.sort_option,
            request.offset,
            request.limit,
            request.include_track_ids,
        )
    }

    pub fn catalog_revision(&self) -> Result<u64, String> {
        let connection = self.connection()?;
        load_state_revision_from_connection(&connection, REVISION_CATALOG_STATE_KEY)
    }

    pub fn put_libraries(&self, records: &[Value]) -> Result<(), String> {
        let mut connection = self.connection()?;
        let transaction = connection.transaction().map_err(|error| {
            format!("Failed to open the desktop libraries transaction: {error}")
        })?;

        upsert_libraries(&transaction, records)?;
        transaction
            .commit()
            .map_err(|error| format!("Failed to commit desktop libraries: {error}"))?;
        self.mark_catalog_structure_changed()?;
        Ok(())
    }

    pub fn delete_libraries(&self, ids: &[String]) -> Result<(), String> {
        let connection = self.connection()?;
        delete_records(&connection, "libraries", ids, "desktop libraries")?;
        self.mark_catalog_structure_changed()?;
        Ok(())
    }

    pub fn put_playlists(&self, records: &[Value]) -> Result<(), String> {
        let mut connection = self.connection()?;
        let transaction = connection.transaction().map_err(|error| {
            format!("Failed to open the desktop playlists transaction: {error}")
        })?;

        for record in records {
            upsert_playlists(&transaction, std::slice::from_ref(record))?;
        }
        transaction
            .commit()
            .map_err(|error| format!("Failed to commit desktop playlists: {error}"))?;
        self.mark_catalog_structure_changed()?;
        Ok(())
    }

    pub fn delete_playlists(&self, ids: &[String]) -> Result<(), String> {
        let mut connection = self.connection()?;
        let transaction = connection.transaction().map_err(|error| {
            format!("Failed to open the desktop playlist deletion transaction: {error}")
        })?;

        for playlist_id in ids {
            let playlist = load_required_playlist_value(&transaction, playlist_id)?;
            assert_user_playlist(&playlist)?;
        }

        delete_records_in_transaction(&transaction, "playlists", ids, "desktop playlists")?;
        transaction
            .commit()
            .map_err(|error| format!("Failed to commit desktop playlists deletion: {error}"))?;
        self.mark_catalog_structure_changed()?;
        Ok(())
    }

    pub fn put_playlist_track_relations(&self, records: &[Value]) -> Result<(), String> {
        let mut connection = self.connection()?;
        let transaction = connection.transaction().map_err(|error| {
            format!("Failed to open the desktop playlist-track relations transaction: {error}")
        })?;

        upsert_playlist_track_relations(&transaction, records)?;
        transaction.commit().map_err(|error| {
            format!("Failed to commit desktop playlist-track relations: {error}")
        })?;
        self.mark_catalog_structure_changed()?;
        Ok(())
    }

    pub fn delete_playlist_track_relations(&self, ids: &[String]) -> Result<(), String> {
        let connection = self.connection()?;
        delete_records(
            &connection,
            "playlist_track_relations",
            ids,
            "desktop playlist-track relations",
        )?;
        self.mark_catalog_structure_changed()?;
        Ok(())
    }

    /// A scalar invalidation key lets Local Control avoid loading a large queue
    /// on each progress tick. The ordinary desktop session remains authoritative.
    pub fn get_track(
        &self,
        track_id: &str,
        include_artwork: bool,
    ) -> Result<Option<Value>, String> {
        Self::get_track_from_connection(&self.connection()?, track_id, include_artwork)
    }

    fn get_track_from_connection(
        connection: &Connection,
        track_id: &str,
        include_artwork: bool,
    ) -> Result<Option<Value>, String> {
        let serialized = connection
            .query_row(
                "SELECT payload_json FROM tracks WHERE id = ?1",
                [track_id],
                |row| row.get::<_, String>(0),
            )
            .optional()
            .map_err(|error| format!("Failed to read desktop track '{track_id}': {error}"))?;

        let track = serialized
            .map(|payload| deserialize_value(&payload, "desktop track"))
            .transpose()?.map(|mut track| {
                let credits = track.get("artists").and_then(Value::as_array).map(|values|
                    crate::catalog_browse::artist_names(values.iter().filter_map(Value::as_str)))
                    .filter(|names| !names.is_empty()).unwrap_or_else(||
                        crate::catalog_browse::artist_names(track.get("artist").and_then(Value::as_str)));
                track["artists"] = json!(credits);
                track
            });

        if include_artwork {
            track
                .map(|track| attach_track_artwork(connection, track))
                .transpose()
        } else {
            Ok(track)
        }
    }

    pub fn queue_track_metadata(&self, track_ids: &[String]) -> Result<Vec<Value>, String> {
        if track_ids.is_empty() {
            return Ok(Vec::new());
        }

        let connection = self.connection()?;
        // Keep a row for every queued ID, even if the catalog entry is no longer available.
        let mut statement = connection
            .prepare(
                "SELECT queued.value, t.title, t.artist, t.album, t.duration
                   FROM json_each(?1) AS queued
                   LEFT JOIN tracks AS t ON t.id = queued.value
                  ORDER BY queued.key",
            )
            .map_err(|error| format!("Failed to prepare queue metadata lookup: {error}"))?;
        let mut tracks = Vec::with_capacity(track_ids.len());
        for batch in track_ids.chunks(1024) {
            let ids = serde_json::to_string(batch).map_err(|error| error.to_string())?;
            let rows = statement
                .query_map([ids], |row| {
                    let duration_ms = row.get::<_, Option<f64>>(4)?
                        .map(|seconds| (seconds.max(0.0) * 1000.0).round() as u64);
                    Ok(json!({
                        "id": row.get::<_, String>(0)?,
                        "title": row.get::<_, Option<String>>(1)?,
                        "artist": row.get::<_, Option<String>>(2)?,
                        "album": row.get::<_, Option<String>>(3)?,
                        "durationMs": duration_ms,
                    }))
                })
                .map_err(|error| format!("Failed to query queue metadata: {error}"))?;
            for row in rows {
                tracks.push(row.map_err(|error| format!("Failed to read queue metadata: {error}"))?);
            }
        }
        Ok(tracks)
    }

    /// Cover image reference plus the digest of the image it came from. Tracks in
    /// one album return the same digest, which is what lets shared artwork be
    /// rendered once and cached by content instead of per track.
    pub fn get_track_artwork_reference(
        &self,
        track_id: &str,
    ) -> Result<Option<crate::artwork_store::TrackArtworkReference>, String> {
        crate::catalog_db::load_track_artwork_reference(&self.connection()?, track_id)
    }

    /// Rendered thumbnail for a track's cover, served from the shared per-image
    /// index when it has been derived before.
    pub fn get_track_artwork_thumbnail(
        &self,
        track_id: &str,
    ) -> Result<Option<Vec<u8>>, String> {
        let connection = self.connection()?;
        let Some((artwork_path, content_hash, updated_at)) = connection
            .query_row(
                "SELECT COALESCE(artwork_path, ''),
                        COALESCE(content_hash, ''),
                        COALESCE(updated_at, 0)
                   FROM track_artwork
                  WHERE track_id = ?1",
                [track_id],
                |row| {
                    Ok((
                        row.get::<_, String>(0)?,
                        row.get::<_, String>(1)?,
                        row.get::<_, i64>(2)?,
                    ))
                },
            )
            .optional()
            .map_err(|error| {
                format!("Failed to read desktop track artwork index '{track_id}': {error}")
            })?
        else {
            return Ok(None);
        };

        let Some(reference) =
            crate::catalog_db::load_track_artwork_reference(&connection, track_id)?
        else {
            return Ok(None);
        };

        crate::artwork_store::artwork_thumbnail_entry(
            &connection,
            artwork_path.trim(),
            &content_hash,
            updated_at,
            &reference.reference,
        )
    }

    /// Number of distinct cover images registered in the artwork index, and how
    /// many of them already hold a rendered thumbnail.
    pub fn artwork_thumbnail_index_stats(&self) -> Result<(u64, u64), String> {
        let connection = self.connection()?;
        let registered = connection
            .query_row("SELECT COUNT(*) FROM artwork_thumbnail", [], |row| {
                row.get::<_, i64>(0)
            })
            .map_err(|error| format!("Failed to count indexed desktop artwork: {error}"))?;
        let rendered = connection
            .query_row(
                "SELECT COUNT(*) FROM artwork_thumbnail WHERE thumbnail_bytes IS NOT NULL",
                [],
                |row| row.get::<_, i64>(0),
            )
            .map_err(|error| format!("Failed to count rendered desktop artwork: {error}"))?;

        Ok((registered.max(0) as u64, rendered.max(0) as u64))
    }

    pub fn track_ids_with_artwork(&self) -> Result<HashSet<String>, String> {
        let connection = self.connection()?;
        let mut statement = connection
            .prepare(
                "SELECT track_id
                   FROM track_artwork
                  WHERE COALESCE(artwork_text, '') <> ''
                     OR COALESCE(artwork_path, '') <> ''",
            )
            .map_err(|error| format!("Failed to prepare desktop artwork lookup: {error}"))?;
        let rows = statement
            .query_map([], |row| row.get::<_, String>(0))
            .map_err(|error| format!("Failed to read desktop artwork lookup: {error}"))?;
        let mut track_ids = HashSet::new();
        for row in rows {
            let track_id =
                row.map_err(|error| format!("Failed to read desktop artwork track id: {error}"))?;
            if !track_id.trim().is_empty() {
                track_ids.insert(track_id);
            }
        }
        Ok(track_ids)
    }

    pub fn put_tracks(&self, records: &[Value]) -> Result<(), String> {
        let mut connection = self.connection()?;
        let tx = connection.transaction_with_behavior(rusqlite::TransactionBehavior::Immediate)
            .map_err(|e| format!("Failed to open desktop tracks transaction: {e}"))?;
        upsert_tracks(&tx, records)?;
        bump_state_revisions_in_connection(&tx, &[REVISION_CATALOG_STATE_KEY, REVISION_NAVIGATION_STATE_KEY])?;
        tx.commit().map_err(|e|format!("Failed to commit desktop tracks: {e}"))?;
        self.catalog_consistency_checked.set(false);
        self.invalidate_track_query_cache();
        Ok(())
    }
}
