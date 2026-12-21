//! Mainline WinUI's local command contract, backed by Community-owned state.
//! No account, license, pairing, streaming, Together or hosted-cloud commands.
use super::*;
use ofplayer_community_core::{app_paths, external_sources, session_ops::QueueEdit};
use std::sync::atomic::{AtomicBool, Ordering};
pub static IMPORT_CANCELLED: AtomicBool = AtomicBool::new(false);

impl Session {
    pub fn frontend_command(&mut self, command: &str, args: Value) -> Result<Value, String> {
        let alias = match command {
            "desktop_catalog_query_collection_tracks" => "catalog.query",
            "desktop_catalog_resolve_navigation" => "catalog.navigation",
            "desktop_library_create" => "library.create",
            "desktop_library_rename" => "library.rename",
            "desktop_library_delete" => "library.delete",
            "desktop_playlist_create" => "playlist.create",
            "desktop_playlist_rename" => "playlist.rename",
            "desktop_playlist_delete" => "playlist.delete",
            "desktop_playlist_add_track" => "playlist.add",
            "desktop_playlist_remove_track" => "playlist.remove",
            "desktop_track_set_favorite" => "track.favorite",
            "desktop_tracks_delete_from_library" => "track.delete",
            "playback_session_select_track" => "session.select",
            "playback_session_set_queue" => "session.queue",
            "playback_session_play_current" => "playback.play",
            "playback_session_pause" | "playback_pause_loaded" => "playback.pause",
            "playback_seek" | "playback_seek_loaded" => "playback.seek",
            "playback_set_volume" => "playback.volume",
            "playback_list_output_devices" => "output.devices",
            "playback_set_output_device" => "output.select",
            _ => "",
        };
        if !alias.is_empty() {
            return self.command(alias, args);
        }
        match command {
            "desktop_catalog_load_structure" => {
                let mut result = self.state.load_catalog_structure()?;
                // Legacy Community consumers require exactly these two top-level keys.
                if !args.is_null() && args["includeRevision"].as_bool() != Some(true) {
                    result
                        .as_object_mut()
                        .unwrap()
                        .retain(|key, _| matches!(key.as_str(), "libraries" | "playlists"));
                }
                Ok(result)
            }
            "desktop_catalog_load_snapshot" => {
                let mode = args["artworkMode"].as_str().unwrap_or("all");
                if !matches!(mode, "none" | "album-covers" | "all") {
                    return Err("Invalid artworkMode".into());
                }
                let artwork_mode = if args["includeArtwork"].as_bool() == Some(false) {
                    "none"
                } else {
                    mode
                };
                encode(self.state.load_catalog_snapshot(Some(artwork_mode))?)
            }
            "desktop_catalog_album_year_summary" => {
                if !args.as_object().is_some_and(|object| object.len() == 1) {
                    return Err("Album year summary accepts only activeLibrary".into());
                }
                encode(
                    self.state
                        .album_year_summary(text(&args, "activeLibrary")?)?,
                )
            }
            "library_get_stored_metadata_overview" => {
                let id =
                    ofplayer_community_core::stored_audio_metadata::active_library_argument(&args)?;
                encode(self.state.stored_audio_metadata_overview(id)?)
            }
            "desktop_catalog_get_track" => encode(self.state.get_track(
                text(&args, "trackId")?,
                args["includeArtwork"].as_bool().unwrap_or(true),
            )?),
            "desktop_catalog_group_summary" => self.state.group_summary_filtered(
                args["activeLibrary"].as_str(),
                args["groupKind"].as_str().unwrap_or("album"),
                args["artistFilter"].as_str(),
            ),
            "desktop_catalog_query_group_tracks" => {
                encode(self.state.query_group_tracks(&decode(args)?)?)
            }
            "desktop_catalog_update_track" => encode(
                self.state
                    .update_track(text(&args, "trackId")?, &args["patch"])?,
            ),
            "desktop_catalog_local_paths" => {
                let ids: Vec<String> = decode(args["trackIds"].clone())?;
                let mut paths = Vec::new();
                for id in ids {
                    if let Some(t) = self.state.get_track(&id, false)? {
                        if let Some(p) = t["source"]["path"].as_str() {
                            paths.push(json!({"id":id,"path":p}));
                        }
                    }
                }
                Ok(json!(paths))
            }
            "desktop_catalog_relink_local_track" => {
                let id = text(&args, "trackId")?;
                let path = local_file(text(&args, "path")?)?;
                let prior = self.state.get_track(id, false)?.ok_or("Track not found")?;
                let previous = args["previousPath"]
                    .as_str()
                    .or_else(|| prior["source"]["path"].as_str())
                    .ok_or("Missing previous path")?;
                self.state
                    .relink_local_track(id, previous, &path.to_string_lossy())
            }
            "desktop_library_confirm_missing_cleanup" => {
                let scan = self
                    .state
                    .frontend_load_json("community.missingScan")?
                    .ok_or("Missing scan expired")?;
                if scan["id"] != args["missingScanId"] || scan["libraryId"] != args["libraryId"] {
                    return Err("Missing scan changed".into());
                }
                self.state
                    .frontend_save_json("community.missingScan", &Value::Null)?;
                let requested: Vec<String> = decode(args["trackIds"].clone())?;
                let mut ids = Vec::new();
                let mut skipped = Vec::new();
                for id in requested {
                    let candidate = scan["tracks"]
                        .as_array()
                        .and_then(|v| v.iter().find(|t| t["trackId"].as_str() == Some(&id)));
                    let current = self.state.get_track(&id, false)?;
                    if let (Some(old), Some(track)) = (candidate, current) {
                        let path = track["source"]["path"].as_str().unwrap_or("");
                        if track["libraryId"] == scan["libraryId"]
                            && old["sourcePath"].as_str() == Some(path)
                            && matches!(std::fs::metadata(path),Err(e) if e.kind()==std::io::ErrorKind::NotFound)
                        {
                            ids.push(id);
                            continue;
                        }
                    }
                    skipped.push(id);
                }
                let result = self
                    .state
                    .delete_tracks_from_library(&TrackBatchDeleteRequest { track_ids: ids })?;
                self.reconcile()?;
                let mut value = encode(result)?;
                value["skippedTrackIds"] = json!(skipped);
                value["session"] = encode(self.state.load_session_snapshot()?)?;
                Ok(value)
            }
            "desktop_library_reorder" => encode(self.state.reorder_libraries(&decode(args)?)?),
            "desktop_playlist_reorder" => encode(self.state.reorder_playlists(&decode(args)?)?),
            "desktop_playlist_reorder_tracks" => {
                encode(self.state.reorder_playlist_tracks(&decode(args)?)?)
            }
            "desktop_preferences_load" => {
                Ok(json!({"preferences":self.state.load_preferences()?.unwrap_or(json!({}))}))
            }
            "desktop_preferences_save" => self.command("preferences.patch", args["patch"].clone()),
            "desktop_history_load_recent" => {
                let limit = args["limit"].as_u64().unwrap_or(100);
                if !(1..=500).contains(&limit) {
                    return Err("limit must be within 1..=500".into());
                }
                encode(self.state.load_recent_history(limit as usize)?)
            }
            "desktop_history_load_stats" => encode(
                self.state
                    .load_listening_stats(&decode(args.get("request").cloned().unwrap_or(args))?)?,
            ),
            "desktop_storage_analyze" => encode(self.state.analyze_storage_usage()?),
            "desktop_storage_collect_garbage" => encode(self.state.collect_storage_garbage()?),
            "desktop_state_reset_all_data" => {
                self.player.reset();
                encode(self.state.reset_all_data()?)
            }
            "playback_snapshot" => encode(self.player.snapshot()),
            "playback_session_snapshot" => encode(self.state.load_session_snapshot()?),
            "playback_session_sync_catalog" => {
                let saved = self.state.sync_session_with_catalog()?;
                if let Some(id) = saved.current_track_id {
                    if self.player.snapshot().active_track_id.is_none()
                        && self.select(&id, None, false, saved.current_time).is_ok()
                    {
                        return self.snapshot();
                    }
                }
                self.snapshot()
            }
            "playback_session_edit_queue" => {
                let action = QueueEdit::parse(text(&args, "action")?)?;
                let ids: Vec<String> = decode(args["trackIds"].clone())?;
                let revision = args["expectedQueueRevision"]
                    .as_u64()
                    .ok_or("Missing queue revision")?;
                let (session, edited) = self.state.frontend_edit_queue(
                    action,
                    &ids,
                    revision,
                    args["expectedTrackId"].as_str(),
                )?;
                Ok(json!({"session":session,"editedTrackIds":edited}))
            }
            "playback_suspend_output" => {
                let state = self.player.suspend_output()?;
                self.music_suspended = true;
                self.ended = state.ended_counter;
                self.persist()?;
                encode(state)
            }
            "playback_reset" => {
                self.player.pause_confirmed()?;
                self.persist()?;
                self.external_track = None;
                self.music_suspended = false;
                encode(self.player.reset())
            }
            "playback_session_next" => self.adjacent(1),
            "playback_session_previous" => {
                let threshold = args["restartThresholdSeconds"].as_f64().unwrap_or(3.0);
                if !(0.0..=3600.0).contains(&threshold) {
                    return Err("restartThresholdSeconds must be within 0..=3600".into());
                }
                let live = self.player.snapshot();
                let saved = self.state.load_session_snapshot()?;
                if live.active_track_id.is_some()
                    && live.active_track_id == saved.current_track_id
                    && live.current_time > threshold
                {
                    return self.command("playback.seek", json!({"seconds": 0}));
                }
                self.adjacent(-1)
            }
            "playback_session_handle_ended" => {
                self.tick()?;
                self.snapshot()
            }
            "playback_session_queue_track_metadata" => {
                let ids: Vec<String> = decode(args["trackIds"].clone())?;
                encode(self.state.queue_track_metadata(&ids)?)
            }
            "playback_recover_output" => encode(self.player.recover_output()?),
            "playback_play_loaded" => encode(self.player.play()?),
            "playback_play_external" => {
                let path = local_file(text(&args, "path")?)?;
                self.player.load_track(decode(json!({"trackId":"external","path":path.to_string_lossy(),"autoplay":true,"deleteOnRelease":false,"media":{"title":args["title"],"artist":args["artist"]}}))?)?;
                self.external_track = Some(
                    json!({"id":"external","title":args["title"],"artist":args["artist"],"source":{"path":path.to_string_lossy()}}),
                );
                self.music_suspended = false;
                self.snapshot()
            }
            "lyrics_resolve_track" => {
                let id = text(&args, "trackId")?;
                let track = if id == "external" {
                    self.external_track.clone()
                } else {
                    self.state.get_track(id, false)?
                }
                .ok_or("Track not found")?;
                let prefs = self.state.load_preferences()?.unwrap_or(json!({}));
                let request = decode(
                    json!({"trackId":id,"audioPath":track["source"]["path"],"originPath":track["source"].get("originPath").unwrap_or(&track["source"]["originalPath"]),"title":track["title"],"artist":track["artist"],"album":track["album"],"fileName":track["fileName"],"lyricsPath":track["lyricsPath"],"lyricsDirectories":prefs["lyricsScanDirectories"],"positionSeconds":args["positionSeconds"]}),
                )?;
                encode(lyrics::resolve_track_lyrics(request)?)
            }
            "desktop_external_library_load_connections" => Ok(self
                .state
                .frontend_load_json("externalLibraries.connections")?
                .unwrap_or(json!([]))),
            "desktop_external_library_put_connection" => {
                let value = &args["value"];
                let id = text(value, "id")?;
                if !matches!(
                    text(value, "provider")?,
                    "webdav" | "subsonic" | "navidrome"
                ) {
                    return Err("Unsupported provider".into());
                }
                let mut list = self
                    .state
                    .frontend_load_json("externalLibraries.connections")?
                    .unwrap_or(json!([]));
                let entries = list.as_array_mut().ok_or("Invalid saved connections")?;
                entries.retain(|v| v["id"].as_str() != Some(id));
                entries.push(value.clone());
                self.state
                    .frontend_save_json("externalLibraries.connections", &list)?;
                Ok(value.clone())
            }
            "desktop_external_library_delete_connection" => {
                let id = text(&args, "connectionId")?;
                let mut list = self
                    .state
                    .frontend_load_json("externalLibraries.connections")?
                    .unwrap_or(json!([]));
                list.as_array_mut()
                    .ok_or("Invalid saved connections")?
                    .retain(|v| v["id"].as_str() != Some(id));
                self.state
                    .frontend_save_json("externalLibraries.connections", &list)?;
                Ok(list)
            }
            "external_library_provider_capabilities" => {
                let request = args.get("request").unwrap_or(&args);
                encode(
                    ofplayer_community_core::external_sources::provider_capabilities(text(
                        request, "provider",
                    )?),
                )
            }
            "playback_get_audio_engine" => encode(self.player.audio_engine_status()),
            "playback_set_audio_engine" => {
                let engine = text(&args, "engine")?;
                let old = self.player.audio_engine_status().preferred_engine;
                let status = self.player.set_audio_engine(engine)?;
                let mut preferences = self.state.load_preferences()?.unwrap_or(json!({}));
                preferences["audioEngine"] = json!(status.preferred_engine);
                if let Err(error) = self.state.save_preferences(&preferences) {
                    let _ = self.player.set_audio_engine(old);
                    return Err(error);
                }
                encode(status)
            }
            "storage_configure_watch" => {
                let sender = self.watch_sender.clone();
                encode(self.watch.configure_with_sink(
                    std::sync::Arc::new(move |kind, paths| {
                        let _ = sender.send(json!({"kind":kind,"paths":paths}));
                    }),
                    decode(args["request"].clone())?,
                )?)
            }
            "desktop_import_cancel" => {
                IMPORT_CANCELLED.store(true, Ordering::Relaxed);
                Ok(json!({"cancelRequested":true}))
            }
            "diagnostics_log_status" => match self.diagnostics.log_status() {
                Ok(status) => {
                    let mut value = encode(status)?;
                    value["enabled"] = json!(true);
                    value["queued"] = json!(0);
                    Ok(value)
                }
                Err(_) => Ok(
                    json!({"enabled":false,"queued":0,"path":"","directory":"","directoryKind":"unavailable"}),
                ),
            },
            "diagnostics_log_event" => {
                let payload = args.get("request").cloned().unwrap_or(args);
                let mut req: ofplayer_community_core::diagnostics::DiagnosticsLogEventRequest =
                    decode(payload)?;
                if req.category.trim().is_empty() {
                    req.category = String::from("frontend");
                }
                if req.event.trim().is_empty() {
                    req.event = String::from("event");
                }
                let recorded = self.diagnostics.append_event(&req).is_ok();
                Ok(json!({"recorded":recorded}))
            }
            _ => Err("unknown-command".into()),
        }
    }
}

pub fn network_job(command: &str, args: Value) -> Result<Value, String> {
    let rt = tokio::runtime::Builder::new_current_thread()
        .enable_all()
        .build()
        .map_err(|e| e.to_string())?;
    let request = args.get("request").cloned().unwrap_or(args);
    rt.block_on(async {
        match command {
            "external_library_test_connection" => {
                encode(external_sources::test_connection(decode(request)?).await?)
            }
            "external_library_list_libraries" => {
                encode(external_sources::list_libraries(decode(request)?).await?)
            }
            "external_library_list_tracks" => {
                encode(external_sources::list_tracks(decode(request)?).await?)
            }
            "external_library_resolve_playback_source" => encode(
                external_sources::resolve_playback_source(
                    decode(request)?,
                    app_paths::cache_dir()?.join("external-playback"),
                )
                .await?,
            ),
            _ => Err("unknown-command".into()),
        }
    })
}

pub fn import_job(command: &str, args: Value, progress: impl Fn(Value)) -> Result<Value, String> {
    use ofplayer_community_core::{fast_index, playlist_import};
    let library = text(&args, "libraryId")?.to_string();
    let cancel = &IMPORT_CANCELLED;
    let mut state = DesktopStateStore::default();
    state.initialize()?;
    let report_progress = |phase: &str, processed: usize, total: usize, path: &str| {
        progress(json!({
            "phase": phase, "processed": processed, "total": total,
            "percent": processed as f64 * 100.0 / total.max(1) as f64,
            "currentFile": path,
        }));
    };
    if command == "desktop_catalog_refresh_browse_metadata" {
        return state.refresh_browse_metadata(&library, cancel, |done, total, path| {
            report_progress("refreshing", done, total, path);
        });
    }

    let mut directories = Vec::<String>::new();
    let mut discovered = Vec::new();
    let mut scan_stats = fast_index::ScanStats::new();
    let mut tracking = None;
    let mut playlist = None;
    let mut skipped = Vec::new();
    let scanned = command == "desktop_library_scan_import";
    let files: Vec<LibraryImportFileInput> = if scanned {
        directories = decode(args["directories"].clone())?;
        for directory in &mut directories {
            *directory = super::local_path(directory)?.to_string_lossy().into_owned();
        }
        ofplayer_community_core::desktop_state::validate_native_host_scan_roots(&directories)?;
        let scan = storage::scan_audio_files_cancellable(
            storage::ScanDirectoriesRequest {
                directories: directories.clone(),
            },
            cancel,
            |p| {
                report_progress(
                    "scanning",
                    p.directories_processed,
                    p.directories_discovered,
                    &p.current_path,
                )
            },
        )?;
        scan_stats = scan.stats;
        discovered = scan.files.iter().map(|file| file.path.clone()).collect();
        if !cancel.load(Ordering::Relaxed) {
            tracking = Some(state.reconcile_local_files(
                &library,
                &discovered,
                &scan_stats,
                cancel,
                |done, total, path| report_progress("tracking", done, total, path),
            )?);
        }
        scan.files
            .into_iter()
            .map(|file| LibraryImportFileInput {
                source_path: file.path,
                file_name: Some(file.file_name),
                original_path: None,
            })
            .collect()
    } else if command == "desktop_playlist_import_m3u" {
        let parsed = playlist_import::read(&local_file(text(&args, "path")?)?)?;
        skipped = parsed.skipped;
        let paths: Vec<_> = parsed
            .paths
            .into_iter()
            .filter(|path| match local_file(path) {
                Ok(_) => true,
                Err(error) => {
                    skipped.push(json!({"fileName":path,"reason":error}));
                    false
                }
            })
            .collect();
        let files = paths
            .iter()
            .map(|path| LibraryImportFileInput {
                source_path: path.clone(),
                file_name: None,
                original_path: None,
            })
            .collect();
        playlist = Some((parsed.name, paths));
        files
    } else {
        decode(args["files"].clone())?
    };
    if files.len() > 20_000 {
        return Err("Too many files in one import".into());
    }
    if command == "import.files" {
        for file in &files {
            local_file(&file.source_path)?;
        }
    }
    let discovered_total = files.len();
    let files = files
        .into_iter()
        .filter_map(|mut file| match local_file(&file.source_path) {
            Ok(_) => {
                if file
                    .original_path
                    .as_deref()
                    .is_some_and(|path| local_file(path).is_err())
                {
                    file.original_path = None;
                }
                Some(file)
            }
            Err(error) => {
                skipped.push(json!({"fileName":file.file_name,"reason":error}));
                None
            }
        })
        .collect();
    let candidates = state.filter_library_import_candidates(&LibraryImportCandidatesRequest {
        library_id: library.clone(),
        files,
        respect_deleted_import_paths: args["respectDeletedImportPaths"]
            .as_bool()
            .or(scanned.then_some(true)),
    })?;
    let candidate_total = candidates.len();
    let batch = fast_index::prepare(
        storage::PrepareTrackImportsRequest {
            library_id: library.clone(),
            files: candidates
                .into_iter()
                .map(|file| storage::PrepareTrackImportInput {
                    source_path: file.source_path,
                    file_name: file.file_name,
                    original_path: file.original_path,
                })
                .collect(),
        },
        &fast_index::ArtworkBatch::default(),
        cancel,
        |p| report_progress("importing", p.processed, p.total, &p.current_file),
    )?;
    let diagnostics = &batch.diagnostics;
    let skipped_count = skipped.len() + diagnostics.skipped_count;
    skipped.extend(
        batch
            .skipped_files
            .iter()
            .map(|file| json!({"fileName":file.file_name,"reason":file.reason})),
    );
    skipped.truncate(20);
    let request = LibraryPreparedTrackImportRequest {
        library_id: library.clone(),
        tracks: batch.tracks.clone(),
    };
    let (imported, playlist) = state.import_prepared(
        &request,
        playlist
            .as_ref()
            .map(|(name, paths)| (name.as_str(), paths.as_slice())),
        Some((&batch, cancel)),
    )?;
    if command == "import.files" {
        return encode(imported);
    }
    let cancelled = cancel.load(Ordering::Relaxed) && imported.is_empty() && playlist.is_none();
    if !imported.is_empty()
        || tracking
            .as_ref()
            .is_some_and(|report| report.relinked_count > 0)
    {
        if let Err(error) = state.warm_browse_cache(&library) {
            eprintln!("[community-host] could not warm browse cache: {error}");
        }
    }
    let phase = if cancelled {
        "cancelled"
    } else if candidate_total == 0 {
        "empty"
    } else {
        "complete"
    };
    let mut result = json!({
        "phase": phase,
        "discoveredTotal": discovered_total,
        "candidateTotal": candidate_total,
        "metadataFallbackCount": diagnostics.metadata_fallback_count,
        "importedTracks": imported, "skippedCount": skipped_count, "skippedFiles": skipped,
        "cancelled": cancelled,
    });
    if command == "desktop_playlist_import_m3u" {
        result["playlist"] = json!(playlist);
    }
    if let Some(tracking) = tracking {
        result = tracking.decorate(result);
    }
    if scanned && !cancelled {
        let missing = state.preview_missing_local_indexed_tracks_scanned(
            &LocalIndexInvalidationRequest {
                library_id: library.clone(),
                directories,
                discovered_paths: discovered,
            },
            Some(&scan_stats),
        )?;
        let total = missing.missing_tracks.len();
        let tracks = missing
            .missing_tracks
            .into_iter()
            .take(2000)
            .collect::<Vec<_>>();
        let token = (!tracks.is_empty()).then(|| uuid::Uuid::new_v4().to_string());
        let scan = token.as_ref().map_or(
            Value::Null,
            |id| json!({"id":id,"libraryId":library,"tracks":tracks}),
        );
        state.frontend_save_json("community.missingScan", &scan)?;
        result["missingScanId"] = json!(token);
        result["missingTotal"] = json!(total);
        result["missingTracksTruncated"] = json!(total > tracks.len());
        result["missingTracks"] = json!(tracks);
        result["missingLibraryId"] = json!(library);
        result["affectedPlaylistCount"] = json!(missing.affected_playlist_count);
    }
    Ok(result)
}
