impl DesktopStateStore {
    pub fn create_library(
        &self,
        request: &LibraryCreateRequest,
    ) -> Result<LibraryCreateResult, String> {
        let mut connection = self.connection()?;
        let transaction = connection.transaction().map_err(|error| {
            format!("Failed to open the desktop library creation transaction: {error}")
        })?;

        let normalized_name = normalize_entity_name(&request.name, "Library")?;
        let order = count_libraries(&transaction)?;
        let library = create_library_value(&normalized_name, order);
        let library_id = required_text_field(&library, "id", "desktop library")?;
        let default_playlist = create_default_playlist_value(&library_id, 0, None);

        upsert_libraries(&transaction, std::slice::from_ref(&library))?;
        upsert_playlists(&transaction, std::slice::from_ref(&default_playlist))?;
        transaction
            .commit()
            .map_err(|error| format!("Failed to commit desktop library creation: {error}"))?;
        self.mark_catalog_structure_changed()?;

        Ok(LibraryCreateResult {
            library,
            default_playlist,
        })
    }

    pub fn rename_library(&self, request: &LibraryRenameRequest) -> Result<Value, String> {
        let mut connection = self.connection()?;
        let transaction = connection.transaction().map_err(|error| {
            format!("Failed to open the desktop library rename transaction: {error}")
        })?;

        let normalized_name = normalize_entity_name(&request.name, "Library")?;
        let mut library = load_required_library_value(&transaction, &request.library_id)?;
        let updated_at = current_iso_timestamp();

        set_string_field(&mut library, "name", normalized_name, "desktop library")?;
        set_string_field(&mut library, "updatedAt", updated_at, "desktop library")?;

        upsert_libraries(&transaction, &[library.clone()])?;
        transaction
            .commit()
            .map_err(|error| format!("Failed to commit desktop library rename: {error}"))?;
        self.mark_catalog_structure_changed()?;

        Ok(library)
    }

    pub fn delete_library(
        &self,
        request: &LibraryDeleteRequest,
    ) -> Result<LibraryDeleteResult, String> {
        let mut connection = self.connection()?;
        let transaction = connection.transaction().map_err(|error| {
            format!("Failed to open the desktop library deletion transaction: {error}")
        })?;

        let library = load_required_library_value(&transaction, &request.library_id)?;
        assert_library_can_be_deleted(&library)?;

        let library_playlists = load_library_playlist_values(&transaction, &request.library_id)?;
        let deleted_playlist_ids = library_playlists
            .iter()
            .map(|playlist| required_text_field(playlist, "id", "desktop playlist"))
            .collect::<Result<Vec<_>, _>>()?;
        let deleted_tracks = load_library_track_values(&transaction, &request.library_id)?;
        let deleted_track_ids = deleted_tracks
            .iter()
            .map(|track| required_text_field(track, "id", "desktop track"))
            .collect::<Result<Vec<_>, _>>()?;
        let deleted_relation_ids = load_relation_ids_for_library_delete(
            &transaction,
            &deleted_playlist_ids,
            &deleted_track_ids,
        )?;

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
            &deleted_track_ids,
            "desktop tracks",
        )?;
        delete_records_in_transaction(
            &transaction,
            "playlists",
            &deleted_playlist_ids,
            "desktop playlists",
        )?;
        delete_records_in_transaction(
            &transaction,
            "libraries",
            std::slice::from_ref(&request.library_id),
            "desktop libraries",
        )?;

        let remaining_libraries = load_library_values(&transaction)?;
        let reordered_libraries = reorder_libraries(remaining_libraries, &[])?;
        upsert_libraries(&transaction, &reordered_libraries)?;
        transaction
            .commit()
            .map_err(|error| format!("Failed to commit desktop library deletion: {error}"))?;
        self.mark_catalog_structure_changed()?;

        Ok(LibraryDeleteResult {
            deleted_library_id: request.library_id.clone(),
            deleted_playlist_ids,
            deleted_track_ids,
            deleted_relation_ids,
            fallback_library_id: reordered_libraries
                .first()
                .and_then(|library| library_id(library).ok()),
            libraries: reordered_libraries,
        })
    }

    pub fn reorder_libraries(&self, request: &LibraryReorderRequest) -> Result<Vec<Value>, String> {
        let mut connection = self.connection()?;
        let transaction = connection.transaction().map_err(|error| {
            format!("Failed to open the desktop library reorder transaction: {error}")
        })?;

        let current_libraries = load_library_values(&transaction)?;
        let reordered_libraries =
            reorder_libraries(current_libraries, &request.ordered_library_ids)?;

        upsert_libraries(&transaction, &reordered_libraries)?;
        transaction
            .commit()
            .map_err(|error| format!("Failed to commit desktop library reorder: {error}"))?;
        self.mark_catalog_structure_changed()?;

        Ok(reordered_libraries)
    }

    pub fn create_playlist(&self, request: &PlaylistCreateRequest) -> Result<Value, String> {
        let mut connection = self.connection()?;
        let transaction = connection.transaction().map_err(|error| {
            format!("Failed to open the desktop playlist creation transaction: {error}")
        })?;

        ensure_library_exists(&transaction, &request.library_id)?;

        let normalized_name = normalize_entity_name(&request.name, "Playlist")?;
        let order = count_library_playlists(&transaction, &request.library_id)?;
        let playlist = create_user_playlist_value(&request.library_id, &normalized_name, order);

        upsert_playlists(&transaction, std::slice::from_ref(&playlist))?;
        transaction
            .commit()
            .map_err(|error| format!("Failed to commit desktop playlist creation: {error}"))?;
        self.mark_catalog_structure_changed()?;

        Ok(playlist)
    }

    pub fn rename_playlist(&self, request: &PlaylistRenameRequest) -> Result<Value, String> {
        let mut connection = self.connection()?;
        let transaction = connection.transaction().map_err(|error| {
            format!("Failed to open the desktop playlist rename transaction: {error}")
        })?;

        let normalized_name = normalize_entity_name(&request.name, "Playlist")?;
        let mut playlist = load_required_playlist_value(&transaction, &request.playlist_id)?;
        let updated_at = current_iso_timestamp();

        assert_user_playlist(&playlist)?;
        set_string_field(&mut playlist, "name", normalized_name, "desktop playlist")?;
        set_string_field(&mut playlist, "updatedAt", updated_at, "desktop playlist")?;

        upsert_playlists(&transaction, &[playlist.clone()])?;
        transaction
            .commit()
            .map_err(|error| format!("Failed to commit desktop playlist rename: {error}"))?;
        self.mark_catalog_structure_changed()?;

        Ok(playlist)
    }

    pub fn delete_playlist(
        &self,
        request: &PlaylistDeleteRequest,
    ) -> Result<PlaylistDeleteResult, String> {
        let mut connection = self.connection()?;
        let transaction = connection.transaction().map_err(|error| {
            format!("Failed to open the desktop playlist deletion transaction: {error}")
        })?;

        let playlist = load_required_playlist_value(&transaction, &request.playlist_id)?;
        assert_user_playlist(&playlist)?;
        let library_id = required_text_field(&playlist, "libraryId", "desktop playlist")?;
        let relation_values = load_playlist_relation_values(&transaction, &request.playlist_id)?;
        let deleted_relation_ids = relation_values
            .iter()
            .map(|relation| required_text_field(relation, "id", "desktop playlist-track relation"))
            .collect::<Result<Vec<_>, _>>()?;

        delete_records_in_transaction(
            &transaction,
            "playlist_track_relations",
            &deleted_relation_ids,
            "desktop playlist-track relations",
        )?;
        delete_records_in_transaction(
            &transaction,
            "playlists",
            std::slice::from_ref(&request.playlist_id),
            "desktop playlists",
        )?;

        let remaining_playlists = load_library_playlist_values(&transaction, &library_id)?;
        let reordered_playlists = reorder_library_playlists(remaining_playlists, &[])?;

        upsert_playlists(&transaction, &reordered_playlists)?;
        transaction
            .commit()
            .map_err(|error| format!("Failed to commit desktop playlist deletion: {error}"))?;
        self.mark_catalog_structure_changed()?;

        Ok(PlaylistDeleteResult {
            deleted_playlist_id: request.playlist_id.clone(),
            deleted_relation_ids,
            library_id,
            playlists: reordered_playlists,
        })
    }

    pub fn reorder_playlists(
        &self,
        request: &PlaylistReorderRequest,
    ) -> Result<Vec<Value>, String> {
        let mut connection = self.connection()?;
        let transaction = connection.transaction().map_err(|error| {
            format!("Failed to open the desktop playlist reorder transaction: {error}")
        })?;

        ensure_library_exists(&transaction, &request.library_id)?;

        let current_playlists = load_library_playlist_values(&transaction, &request.library_id)?;
        let reordered_playlists =
            reorder_library_playlists(current_playlists, &request.ordered_playlist_ids)?;

        upsert_playlists(&transaction, &reordered_playlists)?;
        transaction
            .commit()
            .map_err(|error| format!("Failed to commit desktop playlist reorder: {error}"))?;
        self.mark_catalog_structure_changed()?;

        Ok(reordered_playlists)
    }
}
