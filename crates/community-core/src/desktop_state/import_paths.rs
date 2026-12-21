fn optional_track_source_text(track: &Value, field: &str) -> Option<String> {
    track
        .get("source")
        .and_then(Value::as_object)
        .and_then(|source| source.get(field))
        .and_then(Value::as_str)
        .map(str::trim)
        .filter(|text| !text.is_empty())
        .map(String::from)
}

fn optional_track_source_bool(track: &Value, field: &str) -> Option<bool> {
    track
        .get("source")
        .and_then(Value::as_object)
        .and_then(|source| source.get(field))
        .and_then(Value::as_bool)
}

fn required_track_source_text(track: &Value, field: &str) -> Result<String, String> {
    optional_track_source_text(track, field)
        .ok_or_else(|| format!("Prepared desktop track import is missing source.{field}."))
}

fn normalize_import_path(value: &str) -> String {
    let path = value.trim().replace('/', "\\").to_ascii_lowercase();
    if let Some(unc) = path.strip_prefix("\\\\?\\unc\\") { format!("\\\\{unc}") }
    else { path.strip_prefix("\\\\?\\").unwrap_or(&path).to_string() }
}

pub(crate) fn normalize_playlist_import_path(value: &str) -> String { normalize_import_path(value) }

#[cfg(test)]
fn normalize_import_directory(value: &str) -> String {
    normalize_import_path(value)
        .trim_end_matches('\\')
        .to_string()
}

#[cfg(test)]
fn collect_normalized_scan_directories(directories: &[String]) -> Vec<String> {
    let mut normalized = Vec::new();

    for directory in directories {
        let directory = normalize_import_directory(directory);

        if directory.is_empty()
            || normalized
                .iter()
                .any(|current_directory| current_directory == &directory)
        {
            continue;
        }

        normalized.push(directory);
    }

    normalized
}

fn require_reachable_scan_roots(directories: &[String]) -> Result<(), String> {
    if directories.is_empty() { return Err(String::from("No scan directories were supplied.")); }
    for root in directories {
        let path = Path::new(root);
        let metadata = std::fs::metadata(path)
            .map_err(|error| format!("Scan root '{}' is unavailable: {error}", path.display()))?;
        if !metadata.is_dir() { return Err(format!("Scan root '{}' is not a directory.", path.display())); }
        std::fs::read_dir(path)
            .map_err(|error| format!("Scan root '{}' is unreadable: {error}", path.display()))?;
    }
    Ok(())
}

pub fn validate_native_host_scan_roots(directories: &[String]) -> Result<(), String> {
    require_reachable_scan_roots(directories)
}

fn canonical_scan_roots(directories: &[String]) -> Result<Vec<String>, String> {
    require_reachable_scan_roots(directories)?;
    directories.iter().map(|root| {
        std::fs::canonicalize(root)
            .map(|path| normalize_scan_comparison_path(&path.to_string_lossy())
                .trim_end_matches('\\').to_string())
            .map_err(|error| format!("Scan root '{root}' changed during scan: {error}"))
    }).collect()
}

fn normalize_scan_comparison_path(path: &str) -> String {
    let normalized = normalize_import_path(path);
    if let Some(unc) = normalized.strip_prefix("\\\\?\\unc\\") {
        format!("\\\\{unc}")
    } else if let Some(drive) = normalized.strip_prefix("\\\\?\\") {
        drive.to_string()
    } else {
        normalized
    }
}

fn normalize_scanned_path(path: &str) -> String {
    // A deleted file cannot be canonicalized, but its existing parent often can.
    // This expands Windows 8.3 aliases and matches the canonical source.path
    // written by the importer without accepting adjacent path segments.
    let source = Path::new(path);
    if let (Some(parent), Some(name)) = (source.parent(), source.file_name()) {
        if let Ok(parent) = std::fs::canonicalize(parent) {
            return normalize_scan_comparison_path(&parent.join(name).to_string_lossy());
        }
    }
    normalize_scan_comparison_path(path)
}

fn source_path_is_missing(path: &str) -> bool {
    matches!(std::fs::metadata(path), Err(error) if error.kind() == std::io::ErrorKind::NotFound)
}

fn path_matches_scan_directories(normalized_path: &str, normalized_directories: &[String]) -> bool {
    normalized_directories.is_empty()
        || normalized_directories.iter().any(|directory| {
            normalized_path == directory
                || normalized_path
                    .strip_prefix(directory)
                    .is_some_and(|suffix| suffix.starts_with('\\'))
        })
}

fn is_local_indexed_track(track: &Value) -> bool {
    optional_track_source_text(track, "kind")
        .as_deref()
        .is_some_and(|kind| kind == "native-file")
        && optional_track_source_bool(track, "indexed").unwrap_or(false)
}

fn register_import_path_keys(keys: &mut HashSet<String>, track: &Value) {
    if let Some(source_path) = optional_track_source_text(track, "path") {
        let normalized = normalize_import_path(&source_path);

        if !normalized.is_empty() {
            keys.insert(normalized);
        }
    }

    if let Some(original_path) = optional_track_source_text(track, "originPath") {
        let normalized = normalize_import_path(&original_path);

        if !normalized.is_empty() {
            keys.insert(normalized);
        }
    }
}

fn unregister_import_path_keys(keys: &mut HashSet<String>, track: &Value) {
    if let Some(source_path) = optional_track_source_text(track, "path") {
        let normalized = normalize_import_path(&source_path);

        if !normalized.is_empty() {
            keys.remove(&normalized);
        }
    }

    if let Some(original_path) = optional_track_source_text(track, "originPath") {
        let normalized = normalize_import_path(&original_path);

        if !normalized.is_empty() {
            keys.remove(&normalized);
        }
    }
}

fn register_import_path_keys_for_values(
    keys: &mut HashSet<String>,
    normalized_source_path: &str,
    normalized_original_path: &str,
) {
    if !normalized_source_path.is_empty() {
        keys.insert(String::from(normalized_source_path));
    }

    if !normalized_original_path.is_empty() {
        keys.insert(String::from(normalized_original_path));
    }
}

fn matches_existing_import_path(
    known_paths: &HashSet<String>,
    normalized_source_path: &str,
    normalized_original_path: &str,
) -> bool {
    (!normalized_source_path.is_empty() && known_paths.contains(normalized_source_path))
        || (!normalized_original_path.is_empty() && known_paths.contains(normalized_original_path))
}

fn load_deleted_import_path_keys(transaction: &Transaction<'_>) -> Result<HashSet<String>, String> {
    let serialized = transaction
        .query_row(
            "SELECT value_json FROM app_state WHERE key = ?1",
            [DELETED_IMPORT_PATHS_STATE_KEY],
            |row| row.get::<_, String>(0),
        )
        .optional()
        .map_err(|error| {
            format!("Failed to read desktop deleted import path tombstones: {error}")
        })?;
    let Some(serialized) = serialized else {
        return Ok(HashSet::new());
    };
    let value = deserialize_value(&serialized, "desktop deleted import path tombstones")?;
    let keys = value
        .as_array()
        .into_iter()
        .flatten()
        .filter_map(Value::as_str)
        .map(normalize_import_path)
        .filter(|path| !path.is_empty())
        .collect::<HashSet<_>>();

    Ok(keys)
}

fn save_deleted_import_path_keys(
    transaction: &Transaction<'_>,
    keys: &HashSet<String>,
) -> Result<(), String> {
    let mut ordered_keys = keys.iter().cloned().collect::<Vec<_>>();
    ordered_keys.sort();
    let value = Value::Array(ordered_keys.into_iter().map(Value::String).collect());
    let serialized = serialize_value(&value, "desktop deleted import path tombstones")?;
    let updated_at = current_unix_timestamp();

    transaction
        .execute(
            "INSERT INTO app_state (key, value_json, updated_at)
             VALUES (?1, ?2, ?3)
             ON CONFLICT(key) DO UPDATE SET
               value_json = excluded.value_json,
               updated_at = excluded.updated_at",
            params![DELETED_IMPORT_PATHS_STATE_KEY, serialized, updated_at],
        )
        .map_err(|error| {
            format!("Failed to save desktop deleted import path tombstones: {error}")
        })?;

    Ok(())
}

fn remember_deleted_import_paths_for_tracks(
    transaction: &Transaction<'_>,
    tracks: &[Value],
) -> Result<(), String> {
    if tracks.is_empty() {
        return Ok(());
    }

    let mut keys = load_deleted_import_path_keys(transaction)?;
    let previous_len = keys.len();

    for track in tracks {
        register_import_path_keys(&mut keys, track);
    }

    if keys.len() != previous_len {
        save_deleted_import_path_keys(transaction, &keys)?;
    }

    Ok(())
}

fn clear_deleted_import_paths_for_tracks(
    transaction: &Transaction<'_>,
    tracks: &[Value],
) -> Result<(), String> {
    if tracks.is_empty() {
        return Ok(());
    }

    let mut keys = load_deleted_import_path_keys(transaction)?;
    let previous_len = keys.len();

    for track in tracks {
        unregister_import_path_keys(&mut keys, track);
    }

    if keys.len() != previous_len {
        save_deleted_import_path_keys(transaction, &keys)?;
    }

    Ok(())
}

fn normalize_prepared_track_import(
    track: &Value,
    library_id: &str,
    library_order: usize,
) -> Result<Value, String> {
    let mut next_track = track
        .as_object()
        .cloned()
        .ok_or_else(|| String::from("Prepared desktop track import payload must be an object."))?;
    let source_path = required_track_source_text(track, "path")?;
    let original_path =
        optional_track_source_text(track, "originPath").unwrap_or_else(|| source_path.clone());

    next_track.insert(
        String::from("libraryId"),
        Value::String(String::from(library_id)),
    );
    next_track.insert(String::from("libraryOrder"), json!(library_order));

    if normalized_optional_text(next_track.get("importedAt").and_then(Value::as_str)).is_none() {
        next_track.insert(
            String::from("importedAt"),
            Value::String(current_iso_timestamp()),
        );
    }

    let source = next_track
        .entry(String::from("source"))
        .or_insert_with(|| json!({}));

    if let Some(source_object) = source.as_object_mut() {
        source_object.insert(
            String::from("kind"),
            Value::String(String::from("native-file")),
        );
        source_object.insert(String::from("path"), Value::String(source_path));
        source_object.insert(String::from("originPath"), Value::String(original_path));
        source_object.insert(String::from("indexed"), Value::Bool(true));
    }

    Ok(Value::Object(next_track))
}

fn normalize_entity_name(value: &str, fallback_label: &str) -> Result<String, String> {
    let trimmed = value.trim();

    if trimmed.is_empty() {
        Err(format!("{fallback_label} name is required."))
    } else {
        Ok(String::from(trimmed))
    }
}
