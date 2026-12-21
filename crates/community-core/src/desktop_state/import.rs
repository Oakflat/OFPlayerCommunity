impl DesktopStateStore {
    pub fn reconcile_local_files(
        &self,
        library: &str,
        discovered: &[String],
        scanned: &crate::fast_index::ScanStats,
        cancel: &std::sync::atomic::AtomicBool,
        progress: impl FnMut(usize, usize, &str),
    ) -> Result<crate::file_tracking::TrackingReport, String> {
        let mut connection = self.connection()?;
        let report = crate::file_tracking::reconcile_scanned(&mut connection, library, discovered, scanned, cancel, progress)?;
        if report.relinked_count > 0 {
            self.invalidate_after_background_import();
        }
        Ok(report)
    }

    pub fn filter_library_import_candidates(
        &self,
        request: &LibraryImportCandidatesRequest,
    ) -> Result<Vec<LibraryImportFileInput>, String> {
        let mut connection = self.connection()?;
        let transaction = connection.transaction().map_err(|error| {
            format!("Failed to open the desktop import candidate filter transaction: {error}")
        })?;

        ensure_library_exists(&transaction, &request.library_id)?;

        let paths = local_import_paths(&transaction, &request.library_id)?;
        let mut known_paths: HashSet<String> = paths.into_keys().collect();
        let deleted_import_paths = if request.respect_deleted_import_paths.unwrap_or(false) {
            load_deleted_import_path_keys(&transaction)?
        } else {
            HashSet::new()
        };
        let mut filtered_files = Vec::new();

        for file in &request.files {
            let source_path = normalized_non_empty_text(&file.source_path)
                .ok_or_else(|| String::from("Import candidate is missing a source path."))?;
            let original_path = normalized_non_empty_text(
                file.original_path
                    .as_deref()
                    .unwrap_or(source_path.as_str()),
            )
            .unwrap_or_else(|| source_path.clone());
            let normalized_source_path = normalize_import_path(&source_path);
            let normalized_original_path = normalize_import_path(&original_path);

            if matches_existing_import_path(
                &known_paths,
                &normalized_source_path,
                &normalized_original_path,
            ) {
                continue;
            }

            if matches_existing_import_path(
                &deleted_import_paths,
                &normalized_source_path,
                &normalized_original_path,
            ) {
                continue;
            }

            register_import_path_keys_for_values(
                &mut known_paths,
                &normalized_source_path,
                &normalized_original_path,
            );
            filtered_files.push(LibraryImportFileInput {
                source_path,
                file_name: normalized_optional_text(file.file_name.as_deref()),
                original_path: Some(original_path),
            });
        }

        Ok(filtered_files)
    }

    pub fn refresh_browse_metadata(
        &self,
        library_id: &str,
        cancel: &std::sync::atomic::AtomicBool,
        mut progress: impl FnMut(usize, usize, &str),
    ) -> Result<Value, String> {
        let mut connection = self.connection()?;
        let candidates = {
            let mut stmt = connection.prepare(
                "SELECT id,CASE WHEN json_type(payload_json,'$.source.path')='text'
                                THEN json_extract(payload_json,'$.source.path') END,file_name FROM tracks
                 WHERE library_id=?1 AND CASE WHEN json_valid(payload_json) THEN json_type(payload_json,'$.artists') IS NULL ELSE 0 END",
            ).map_err(|e| e.to_string())?;
            let rows = stmt.query_map([library_id], |row| Ok((
                row.get::<_, String>(0)?, row.get::<_, Option<String>>(1)?, row.get::<_, Option<String>>(2)?,
            ))).map_err(|e| e.to_string())?;
            rows.collect::<Result<Vec<_>, _>>().map_err(|e| e.to_string())?
        };
        let mut updated = 0;
        let mut skipped = Vec::new();
        let results = crate::fast_index::parallel_map(
            &candidates, cancel, |_: &mut (), index, (_, path, file_name)| {
                let patch = path.as_deref().map(str::trim).filter(|path| !path.is_empty()).map(|path| {
                    crate::metadata::parse_audio_metadata(crate::metadata::ParseAudioMetadataRequest {
                        path: path.to_owned(), file_name: file_name.clone(),
                    }).map(|parsed| {
                        let modified = crate::catalog_browse::modified_at_ms(Path::new(path));
                        (parsed.legacy_artist, parsed.artist, parsed.artists, modified)
                    })
                });
                (index, patch)
            }, |processed, total, (index, _)| {
                if let Some(path) = &candidates[*index].1 {
                    progress(processed, total, path);
                }
            },
        );
        if cancel.load(std::sync::atomic::Ordering::Relaxed) {
            return Ok(json!({"importedTracks":[],"updatedMetadataCount":0,"cancelled":true}));
        }
        let transaction = connection
            .transaction()
            .map_err(|e| format!("Cannot update artist credits: {e}"))?;
        for (index, patch) in results {
            let (id, path, _) = &candidates[index];
            let (Some(path), Some(patch)) = (path.as_deref().map(str::trim), patch) else { continue };
            let (old_credit, artist, artists, modified) = match patch {
                Ok(patch) => patch,
                Err(error) => {
                    skipped.push(json!({"fileName":path,"reason":error.message}));
                    continue;
                }
            };
            // Re-read after file I/O. A deleted song stays deleted, and concurrent edits are preserved.
            let payload: Option<String> = transaction
                .query_row(
                    "SELECT payload_json FROM tracks WHERE id=?1",
                    [id],
                    |row| row.get(0),
                )
                .optional()
                .map_err(|e| format!("Cannot read artist metadata: {e}"))?;
            let Some(payload) = payload else {
                continue;
            };
            let mut current: Value = serde_json::from_str(&payload)
                .map_err(|e| format!("Invalid track metadata: {e}"))?;
            if current.get("artists").is_some()
                || optional_track_source_text(&current, "path").as_deref() != Some(path)
            {
                continue;
            }
            let current_artist = optional_text_field(&current, "artist").unwrap_or_default();
            let names = if current_artist == artist || current_artist == old_credit {
                current["artist"] = json!(artist);
                artists
            } else {
                crate::catalog_browse::artist_names([current_artist.as_str()])
            };
            current["artists"] = json!(names);
            current["modifiedAtMs"] = json!(modified);
            upsert_tracks(&transaction, &[current])?;
            updated += 1;
        }
        if updated > 0 {
            bump_state_revisions_in_connection(
                &transaction,
                &[REVISION_CATALOG_STATE_KEY, REVISION_NAVIGATION_STATE_KEY],
            )?;
        }
        transaction
            .commit()
            .map_err(|e| format!("Cannot save artist credits: {e}"))?;
        if updated > 0 {
            self.catalog_consistency_checked.set(false);
            self.invalidate_track_query_cache();
            if let Err(error) = self.warm_browse_cache(library_id) {
                eprintln!("browse-cache-warm: {error}");
            }
        }
        Ok(json!({"importedTracks":[],"updatedMetadataCount":updated,
            "cancelled":cancel.load(std::sync::atomic::Ordering::Relaxed),
            "skippedCount":skipped.len(),"skippedFiles":skipped.into_iter().take(20).collect::<Vec<_>>()}))
    }

    pub fn import_library_prepared_tracks(
        &self,
        request: &LibraryPreparedTrackImportRequest,
    ) -> Result<Vec<Value>, String> {
        self.import_prepared_with_playlist(request, None)
            .map(|(tracks, _)| tracks)
    }

    pub(crate) fn import_prepared_with_playlist(
        &self,
        request: &LibraryPreparedTrackImportRequest,
        playlist: Option<(&str, &[String])>,
    ) -> Result<(Vec<Value>, Option<Value>), String> {
        self.import_prepared(request, playlist, None)
    }

    pub fn import_prepared(
        &self,
        request: &LibraryPreparedTrackImportRequest,
        playlist: Option<(&str, &[String])>,
        prepared: Option<(&crate::fast_index::PreparedBatch, &std::sync::atomic::AtomicBool)>,
    ) -> Result<(Vec<Value>, Option<Value>), String> {
        use std::sync::atomic::Ordering;

        if prepared.is_some_and(|(_, cancel)| cancel.load(Ordering::SeqCst)) {
            return Ok((Vec::new(), None));
        }
        let batch = prepared.map(|(batch, _)| batch);
        let mut connection = self.connection()?;
        let transaction = connection
            .transaction_with_behavior(rusqlite::TransactionBehavior::Immediate)
            .map_err(|error| {
                format!("Failed to open the desktop track import transaction: {error}")
            })?;

        ensure_library_exists(&transaction, &request.library_id)?;

        let paths = local_import_paths(&transaction, &request.library_id)?;
        let mut known_paths: HashSet<String> = paths.into_keys().collect();
        let mut next_library_order: usize = transaction
            .query_row(
                "SELECT COALESCE(MAX(library_order)+1,0) FROM tracks WHERE library_id=?1",
                [&request.library_id],
                |r| r.get(0),
            )
            .map_err(|e| e.to_string())?;
        let mut imported_tracks = Vec::new();
        for track in &request.tracks {
            let source_path = required_track_source_text(track, "path")?;
            let original_path = optional_track_source_text(track, "originPath")
                .unwrap_or_else(|| source_path.clone());
            let normalized_source_path = normalize_import_path(&source_path);
            let normalized_original_path = normalize_import_path(&original_path);

            if matches_existing_import_path(
                &known_paths,
                &normalized_source_path,
                &normalized_original_path,
            ) {
                continue;
            }

            let normalized_track =
                normalize_prepared_track_import(track, &request.library_id, next_library_order)?;

            register_import_path_keys_for_values(
                &mut known_paths,
                &normalized_source_path,
                &normalized_original_path,
            );
            imported_tracks.push(normalized_track);
            next_library_order += 1;
        }

        clear_deleted_import_paths_for_tracks(&transaction, &imported_tracks)?;
        let new_tracks_first = load_json_from_connection(&transaction, PREFERENCES_STATE_KEY)?
            .and_then(|preferences| preferences.get("newTracksFirst").and_then(Value::as_bool))
            .unwrap_or(false);
        if new_tracks_first && !imported_tracks.is_empty() {
            // Shift only the library's manual order. Playlist relations and the live queue retain their order.
            let mut existing = load_library_track_values(&transaction, &request.library_id)?;
            existing.sort_by_key(|track| {
                track
                    .get("libraryOrder")
                    .and_then(Value::as_u64)
                    .unwrap_or(u64::MAX)
            });
            for (index, track) in existing.iter_mut().enumerate() {
                track["libraryOrder"] = json!(index + imported_tracks.len());
            }
            for (index, track) in imported_tracks.iter_mut().enumerate() {
                track["libraryOrder"] = json!(index);
            }
            upsert_tracks(&transaction, &existing)?;
        }
        let artwork = if let Some(batch) = batch {
            let artwork = batch.describe_artwork(&mut imported_tracks)?;
            crate::catalog_db::upsert_tracks_with_artwork(&transaction, &imported_tracks, &artwork)?;
            artwork
        } else {
            upsert_tracks(&transaction, &imported_tracks)?;
            HashMap::new()
        };
        for track in &imported_tracks {
            let path = required_track_source_text(track, "path")?;
            let id = required_text_field(track, "id", "imported track")?;
            if let Some(batch) = batch {
                let Some(fingerprint) = batch.files.get(&path).and_then(|file| file.fingerprint.as_ref()) else {
                    continue;
                };
                let live = std::fs::metadata(&path).ok().and_then(|stat| crate::file_tracking::stamp(&stat));
                if !live.is_some_and(|(bytes, modified)| bytes == fingerprint.bytes && modified == fingerprint.modified) {
                    continue;
                }
                crate::file_tracking::save(&transaction, &id, &path, fingerprint)?;
            }
        }
        let playlist_receipt = if let Some((name, paths)) = playlist {
            let by_path = local_import_paths(&transaction, &request.library_id)?;
            let mut seen = HashSet::new();
            let ids: Vec<String> = paths
                .iter()
                .filter_map(|path| by_path.get(&normalize_import_path(path)))
                .filter(|id| seen.insert((*id).clone()))
                .cloned()
                .collect();
            if ids.is_empty() {
                None
            } else {
                let name = normalize_entity_name(name, "Playlist")?;
                let order = count_library_playlists(&transaction, &request.library_id)?;
                let playlist = create_user_playlist_value(&request.library_id, &name, order);
                let id = required_text_field(&playlist, "id", "imported playlist")?;
                upsert_playlists(&transaction, std::slice::from_ref(&playlist))?;
                let relations: Vec<Value> = ids
                    .iter()
                    .enumerate()
                    .map(|(index, track)| {
                        create_playlist_track_relation_value(&id, track, index, None)
                    })
                    .collect();
                upsert_playlist_track_relations(&transaction, &relations)?;

                Some(json!({"id":id,"name":name,"trackCount":ids.len()}))
            }
        } else {
            None
        };
        let changed = !imported_tracks.is_empty() || playlist_receipt.is_some();
        if changed {
            bump_state_revisions_in_connection(
                &transaction, &[REVISION_CATALOG_STATE_KEY, REVISION_NAVIGATION_STATE_KEY],
            )?;
        }
        // All reversible database work is done. Honor cancellation before publishing covers.
        if let Some((batch, cancel)) = prepared {
            if cancel.load(Ordering::SeqCst) {
                return Ok((Vec::new(), None));
            }
            batch.write_artwork(&artwork)?;
        }
        transaction.commit().map_err(|error| {
            format!("Failed to commit desktop track import transaction: {error}")
        })?;

        if changed {
            self.invalidate_after_background_import();
        }
        Ok((imported_tracks, playlist_receipt))
    }
}

/// Path filtering and playlist lookup never deserialize artwork or full track payloads.
fn local_import_paths(
    connection: &Connection,
    library: &str,
) -> Result<HashMap<String, String>, String> {
    let mut statement = connection
        .prepare(
            "SELECT id,json_extract(payload_json,'$.source.path'),
        json_extract(payload_json,'$.source.originPath') FROM tracks WHERE library_id=?1",
        )
        .map_err(|e| e.to_string())?;
    let rows = statement
        .query_map([library], |r| {
            Ok((
                r.get::<_, String>(0)?,
                r.get::<_, Option<String>>(1)?,
                r.get::<_, Option<String>>(2)?,
            ))
        })
        .map_err(|e| e.to_string())?;
    let mut paths = HashMap::new();
    for row in rows {
        let (id, path, origin) = row.map_err(|e| e.to_string())?;
        for value in [path, origin].into_iter().flatten() {
            let key = normalize_import_path(&value);
            if !key.is_empty() {
                paths.insert(key, id.clone());
            }
        }
    }
    Ok(paths)
}
