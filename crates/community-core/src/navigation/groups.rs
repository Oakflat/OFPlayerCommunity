#[cfg(test)]
pub(crate) fn query_group_summary_from_connection(
    connection: &Connection,
    active_library: Option<&str>,
    group_kind: &str,
    artist_filter: Option<&str>,
) -> Result<Value, String> {
    query_cached_group_summary(connection, active_library, group_kind, artist_filter, &mut Default::default())
}

pub(crate) fn query_cached_group_summary(
    connection: &Connection,
    active_library: Option<&str>,
    group_kind: &str,
    artist_filter: Option<&str>,
    cache: &mut crate::browse_cache::BrowseCache,
) -> Result<Value, String> {
    use crate::browse_cache::{self, ALBUMS, ARTISTS};
    let Some(library_id) = resolve_group_library_id(connection, active_library)? else {
        return Ok(serde_json::json!({
            "groups": [], "catalogRevision": browse_cache::revision(connection)?.to_string(),
        }));
    };
    if artist_filter.is_some() {
        let tx = connection.unchecked_transaction().map_err(|e| e.to_string())?;
        let [artists, albums, _, _] = browse_cache::build(
            &tx, &library_id, browse_cache::revision(&tx)?, artist_filter,
        )?;
        return Ok(if group_kind == "artist" { artists } else { albums });
    }
    let kind = if group_kind == "artist" { ARTISTS } else { ALBUMS };
    browse_cache::get(connection, &library_id, kind, cache).map(|value| (*value).clone())
}

/// 分组内曲目查询（W2）：复用集合查询的搜索/排序/分页语义。
#[allow(clippy::too_many_arguments)]
pub(crate) fn query_group_tracks_from_connection(
    connection: &Connection,
    group_kind: &str,
    group_key: &str,
    artist_filter: Option<&str>,
    active_library: Option<&str>,
    search_query: &str,
    type_filter: &str,
    sort_option: &str,
    offset: Option<usize>,
    limit: Option<usize>,
    include_track_ids: Option<bool>,
) -> Result<QueryTracksResult, String> {
    let mut tracks = Vec::new();
    let group_key = crate::catalog_browse::text_key(group_key);
    let artist_key = artist_filter.map(crate::catalog_browse::text_key);

    if let Some(library_id) = resolve_group_library_id(connection, active_library)? {
        let (cache, _) = load_sortable_track_cache(connection, Some(&library_id))?;
        let mut matching = cache
            .values()
            .filter(|track| track.library_id == library_id)
            .filter(|track| {
                artist_key.as_ref().is_none_or(|artist| {
                    group_labels_for_track(track, "artist")
                        .iter()
                        .any(|label| crate::catalog_browse::text_key(label) == *artist)
                })
            })
            .filter(|track| {
                group_labels_for_track(track, group_kind)
                    .iter()
                    .any(|label| crate::catalog_browse::text_key(label) == group_key)
            })
            .collect::<Vec<_>>();
        matching.sort_by(|left, right| left.id.cmp(&right.id));

        tracks = matching
            .into_iter()
            .enumerate()
            .map(|(index, track)| {
                let mut project = track.clone();
                project.original_index = index as u32;
                project
            })
            .collect();
    }

    query_tracks(QueryTracksRequest {
        search_query: String::from(search_query),
        type_filter: String::from(type_filter),
        sort_option: String::from(sort_option),
        offset,
        limit,
        include_track_ids,
        tracks,
    })
}

fn group_labels_for_track(track: &SortableTrack, group_kind: &str) -> Vec<String> {
    if group_kind == "artist" && !track.artists.is_empty() {
        return track.artists.clone();
    }
    let raw = if group_kind == "artist" {
        track
            .artist
            .as_deref()
            .or(track.album_artist.as_deref())
            .unwrap_or("")
    } else {
        track.album.as_deref().unwrap_or("")
    };
    let trimmed = raw.trim();

    if trimmed.is_empty() {
        if group_kind == "artist" {
            vec![String::from("未知艺术家")]
        } else {
            vec![String::from("未知专辑")]
        }
    } else {
        if group_kind == "artist" {
            crate::catalog_browse::artist_names([trimmed])
        } else {
            vec![String::from(trimmed)]
        }
    }
}

fn resolve_group_library_id(
    connection: &Connection,
    active_library: Option<&str>,
) -> Result<Option<String>, String> {
    if let Some(library_id) = active_library
        .map(str::trim)
        .filter(|value| !value.is_empty())
    {
        return connection
            .query_row("SELECT id FROM libraries WHERE id=?1", [library_id], |row| row.get(0))
            .optional()
            .map_err(|error| format!("Failed to resolve the desktop group library: {error}"));
    }

    match connection.query_row(
        "SELECT id FROM libraries ORDER BY order_index ASC, created_at_text ASC, id ASC LIMIT 1",
        [],
        |row| row.get::<_, String>(0),
    ) {
        Ok(id) => Ok(Some(id)),
        Err(rusqlite::Error::QueryReturnedNoRows) => Ok(None),
        Err(error) => Err(format!(
            "Failed to resolve the desktop group library: {error}"
        )),
    }
}
