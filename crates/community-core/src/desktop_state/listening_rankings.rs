fn listening_track_rank_from_aggregate(
    aggregate: &ListeningStatsTrackAggregate,
) -> ListeningStatsTrackRank {
    ListeningStatsTrackRank {
        track_id: aggregate.track_id.clone(),
        title: aggregate.title.clone(),
        artist: aggregate.artist.clone(),
        album: aggregate.album.clone(),
        album_artist: aggregate.album_artist.clone(),
        artwork: aggregate.artwork.clone(),
        duration: aggregate.duration,
        listen_seconds: aggregate.listen_seconds,
        play_count: aggregate.play_count,
    }
}

fn sort_listening_track_ranks(tracks: &mut [ListeningStatsTrackRank]) {
    tracks.sort_by(|left, right| {
        right
            .listen_seconds
            .partial_cmp(&left.listen_seconds)
            .unwrap_or(std::cmp::Ordering::Equal)
            .then_with(|| right.play_count.cmp(&left.play_count))
            .then_with(|| left.title.cmp(&right.title))
    });
}

fn build_listening_stats_summary(
    daily: &BTreeMap<String, ListeningStatsDailyAggregate>,
    tracks: &HashMap<String, ListeningStatsTrackAggregate>,
    albums: &HashMap<String, ListeningStatsAlbumAggregate>,
    artist_count: usize,
) -> ListeningStatsSummary {
    let mut active_days = 0;
    let mut current_streak = 0;
    let mut longest_streak_days = 0;
    let mut peak_day: Option<String> = None;
    let mut peak_day_seconds = 0.0;
    let mut total_seconds = 0.0;
    let mut play_count = 0;

    for (date, aggregate) in daily {
        total_seconds += aggregate.seconds;
        play_count += aggregate.play_count;

        if aggregate.seconds > 0.0 {
            active_days += 1;
            current_streak += 1;
            longest_streak_days = longest_streak_days.max(current_streak);
        } else {
            current_streak = 0;
        }

        if aggregate.seconds > peak_day_seconds {
            peak_day_seconds = aggregate.seconds;
            peak_day = Some(date.clone());
        }
    }

    ListeningStatsSummary {
        total_seconds,
        play_count,
        track_count: tracks
            .values()
            .filter(|track| track.listen_seconds > 0.0 || track.play_count > 0)
            .count(),
        album_count: albums
            .values()
            .filter(|album| album.listen_seconds > 0.0 || album.play_count > 0)
            .count(),
        artist_count,
        active_days,
        peak_day,
        peak_day_seconds,
        longest_streak_days,
    }
}

fn build_listening_artist_ranks(
    tracks: &HashMap<String, ListeningStatsTrackAggregate>,
) -> Vec<ListeningStatsArtistRank> {
    // One track aggregate already combines all its history events. Traversing
    // tracks in ID order makes artwork, display names and sums deterministic.
    let mut listened_tracks = tracks
        .values()
        .filter(|track| track.listen_seconds > 0.0 || track.play_count > 0)
        .collect::<Vec<_>>();
    listened_tracks.sort_unstable_by(|left, right| left.track_id.cmp(&right.track_id));

    let mut artists = HashMap::new();
    for track in listened_tracks {
        for artist in &track.artists {
            let key = crate::catalog_browse::text_key(artist);
            let rank = artists
                .entry(key.clone())
                .or_insert_with(|| ListeningStatsArtistRank {
                    key,
                    artist: artist.clone(),
                    ..Default::default()
                });
            if rank.artwork.is_empty() {
                rank.artwork.clone_from(&track.artwork);
            }
            rank.listen_seconds += track.listen_seconds;
            rank.play_count += track.play_count;
            rank.track_count += 1;
        }
    }

    let mut ranks = artists.into_values().collect::<Vec<_>>();
    ranks.sort_by(|left, right| {
        right
            .listen_seconds
            .total_cmp(&left.listen_seconds)
            .then_with(|| right.play_count.cmp(&left.play_count))
            .then_with(|| left.artist.cmp(&right.artist))
    });
    ranks
}

fn build_listening_album_groups(
    albums: HashMap<String, ListeningStatsAlbumAggregate>,
    tracks: &HashMap<String, ListeningStatsTrackAggregate>,
    album_limit: usize,
    album_track_limit: usize,
) -> Vec<ListeningStatsAlbumGroup> {
    let mut groups = albums
        .into_values()
        .filter(|album| album.listen_seconds > 0.0 || album.play_count > 0)
        .map(|album| {
            let mut album_tracks = album
                .track_ids
                .iter()
                .filter_map(|track_id| tracks.get(track_id))
                .map(listening_track_rank_from_aggregate)
                .collect::<Vec<_>>();
            sort_listening_track_ranks(&mut album_tracks);
            album_tracks.truncate(album_track_limit);

            ListeningStatsAlbumGroup {
                key: album.key,
                album: album.album,
                album_artist: album.album_artist,
                artwork: album.artwork,
                listen_seconds: album.listen_seconds,
                play_count: album.play_count,
                track_count: album.track_ids.len(),
                tracks: album_tracks,
            }
        })
        .collect::<Vec<_>>();

    groups.sort_by(|left, right| {
        right
            .listen_seconds
            .partial_cmp(&left.listen_seconds)
            .unwrap_or(std::cmp::Ordering::Equal)
            .then_with(|| right.play_count.cmp(&left.play_count))
            .then_with(|| left.album.cmp(&right.album))
    });
    groups.truncate(album_limit);
    groups
}

fn load_listening_stats_from_connection(
    connection: &Connection,
    request: &ListeningStatsRequest,
) -> Result<ListeningStatsSnapshot, String> {
    let days = normalize_listening_stats_limit(
        request.days,
        DEFAULT_LISTENING_STATS_DAYS,
        MAX_LISTENING_STATS_DAYS,
    );
    let track_limit = normalize_listening_stats_limit(
        request.track_limit,
        DEFAULT_LISTENING_STATS_TRACK_LIMIT,
        MAX_LISTENING_STATS_TRACK_LIMIT,
    );
    let artist_limit = normalize_listening_stats_limit(
        request.artist_limit,
        DEFAULT_LISTENING_STATS_ARTIST_LIMIT,
        MAX_LISTENING_STATS_ARTIST_LIMIT,
    );
    let album_limit = normalize_listening_stats_limit(
        request.album_limit,
        DEFAULT_LISTENING_STATS_ALBUM_LIMIT,
        MAX_LISTENING_STATS_ALBUM_LIMIT,
    );
    let album_track_limit = normalize_listening_stats_limit(
        request.album_track_limit,
        DEFAULT_LISTENING_STATS_ALBUM_TRACK_LIMIT,
        MAX_LISTENING_STATS_ALBUM_TRACK_LIMIT,
    );
    let timezone_offset_minutes = request.timezone_offset_minutes.unwrap_or(0);
    let library_id = normalized_optional_request_text(request.library_id.as_deref());
    let today = listening_stats_local_date(Utc::now(), timezone_offset_minutes);
    let start_date = today
        .checked_sub_signed(Duration::days(days.saturating_sub(1) as i64))
        .unwrap_or(today);
    let start_at =
        listening_stats_local_midnight_to_utc(start_date, timezone_offset_minutes).to_rfc3339();
    let mut daily = BTreeMap::new();

    for day_offset in 0..days {
        let date = start_date
            .checked_add_signed(Duration::days(day_offset as i64))
            .unwrap_or(today);
        daily.insert(
            listening_stats_date_key(date),
            ListeningStatsDailyAggregate::default(),
        );
    }

    let mut statement = connection
        .prepare(
            "SELECT history.track_id,
                    history.recorded_at_text,
                    history.payload_json,
                    tracks.title,
                    tracks.display_title,
                    tracks.artist,
                    tracks.album_artist,
                    tracks.album,
                    tracks.duration,
                    COALESCE(track_artwork.artwork_text, ''),
                    COALESCE(track_artwork.artwork_path, ''),
                    COALESCE(track_artwork.content_hash, ''),
                    COALESCE(track_artwork.mime_type, ''),
                    COALESCE(track_artwork.byte_length, 0),
                    COALESCE(browse.artists_json, '')
             FROM playback_history history
             INNER JOIN tracks ON tracks.id = history.track_id
             LEFT JOIN track_artwork ON track_artwork.track_id = tracks.id
             LEFT JOIN track_browse_metadata browse ON browse.track_id = tracks.id
             WHERE history.recorded_at_text >= ?1
               AND (?2 IS NULL OR tracks.library_id = ?2)
             ORDER BY history.recorded_at_text ASC, history.id ASC",
        )
        .map_err(|error| format!("Failed to prepare desktop listening stats query: {error}"))?;
    let rows = statement
        .query_map(params![start_at, library_id.as_deref()], |row| {
            Ok(RawListeningHistoryRow {
                track_id: row.get::<_, String>(0)?,
                recorded_at: row.get::<_, String>(1)?,
                payload_json: row.get::<_, String>(2)?,
                title: row.get::<_, String>(3)?,
                display_title: row.get::<_, String>(4)?,
                artist: row.get::<_, String>(5)?,
                album_artist: row.get::<_, String>(6)?,
                album: row.get::<_, String>(7)?,
                track_duration: row.get::<_, f64>(8)?,
                artwork_text: row.get::<_, String>(9)?,
                artwork_path: row.get::<_, String>(10)?,
                artwork_content_hash: row.get::<_, String>(11)?,
                artwork_mime_type: row.get::<_, String>(12)?,
                artwork_byte_length: row.get::<_, i64>(13)?,
                artists_json: row.get::<_, String>(14)?,
            })
        })
        .map_err(|error| format!("Failed to query desktop listening stats history: {error}"))?;
    let mut events = Vec::new();

    for row in rows {
        let row = row.map_err(|error| {
            format!("Failed to read desktop listening stats history row: {error}")
        })?;
        events.push(create_listening_history_event(row)?);
    }

    let mut tracks: HashMap<String, ListeningStatsTrackAggregate> = HashMap::new();
    let mut albums: HashMap<String, ListeningStatsAlbumAggregate> = HashMap::new();
    let mut opened: Option<ListeningHistoryEvent> = None;

    for event in events {
        if let Some(opened_event) = opened.as_ref() {
            let should_close = event.entry_type == "played"
                || event.entry_type == "paused"
                || event.entry_type == "ended"
                || event.track_id != opened_event.track_id;

            if should_close {
                close_listening_segment(
                    opened_event,
                    Some(&event),
                    event.recorded_at,
                    &mut daily,
                    &mut tracks,
                    &mut albums,
                    timezone_offset_minutes,
                );
                opened = None;
            }
        }

        if event.entry_type == "played" {
            add_listening_play_count(
                &event,
                &mut daily,
                &mut tracks,
                &mut albums,
                timezone_offset_minutes,
            );
            opened = Some(event);
        }
    }

    if let Some(opened_event) = opened.as_ref() {
        let now = Utc::now();
        let wall_seconds =
            (now - opened_event.recorded_at).num_milliseconds().max(0) as f64 / 1000.0;

        if wall_seconds > 0.0 && wall_seconds <= MAX_OPEN_SEGMENT_WALL_SECONDS {
            close_listening_segment(
                opened_event,
                None,
                now,
                &mut daily,
                &mut tracks,
                &mut albums,
                timezone_offset_minutes,
            );
        }
    }

    let mut top_artists = build_listening_artist_ranks(&tracks);
    let summary = build_listening_stats_summary(&daily, &tracks, &albums, top_artists.len());
    top_artists.truncate(artist_limit);
    let mut top_tracks = tracks
        .values()
        .filter(|track| track.listen_seconds > 0.0 || track.play_count > 0)
        .map(listening_track_rank_from_aggregate)
        .collect::<Vec<_>>();
    sort_listening_track_ranks(&mut top_tracks);
    top_tracks.truncate(track_limit);

    let daily = daily
        .into_iter()
        .map(|(date, aggregate)| ListeningStatsDailyBucket {
            date,
            seconds: aggregate.seconds,
            play_count: aggregate.play_count,
        })
        .collect();
    let album_groups =
        build_listening_album_groups(albums, &tracks, album_limit, album_track_limit);

    Ok(ListeningStatsSnapshot {
        generated_at: current_iso_timestamp(),
        library_id,
        days,
        summary,
        daily,
        top_tracks,
        top_artists,
        album_groups,
    })
}

#[cfg(test)]
mod listening_stats_tests {
    use super::*;

    #[test]
    fn listening_stats_credits_each_artist_and_counts_distinct_tracks() {
        let connection = Connection::open_in_memory().unwrap();
        initialize_schema(&connection).unwrap();
        connection
            .execute_batch(
                "INSERT INTO tracks
                    (id, library_id, library_order, imported_at_text, is_favorite, title,
                     display_title, artist, file_name, format, duration, payload_json, updated_at)
                 VALUES
                    ('duet', 'library', 0, '', 0, 'Duet', '', 'Combined credit', 'duet.flac',
                     'FLAC', 180, '{\"artists\":[\"Alice\",\"Bob\",\"alice\"]}', 0),
                    ('solo', 'library', 1, '', 0, 'Solo', '', 'BOB; Cara', 'solo.flac',
                     'FLAC', 180, '{}', 0);
                 DELETE FROM track_browse_metadata WHERE track_id = 'solo';",
            )
            .unwrap();

        let yesterday = Utc::now().date_naive().pred_opt().unwrap();
        let start = listening_stats_local_midnight_to_utc(yesterday, 0) + Duration::hours(1);
        for (index, (track, at, kind, position)) in [
            ("duet", 0, "played", 0),
            ("duet", 30, "paused", 30),
            ("duet", 60, "played", 0),
            ("duet", 70, "paused", 10),
            ("solo", 90, "played", 0),
            ("solo", 110, "paused", 20),
        ]
        .into_iter()
        .enumerate()
        {
            connection
                .execute(
                    "INSERT INTO playback_history VALUES (?1, ?2, ?3, ?4, 0)",
                    params![
                        index.to_string(),
                        track,
                        (start + Duration::seconds(at)).to_rfc3339(),
                        json!({"type": kind, "position": position}).to_string(),
                    ],
                )
                .unwrap();
        }

        let request = ListeningStatsRequest {
            library_id: Some("library".into()),
            days: Some(3),
            artist_limit: Some(2),
            track_limit: Some(1),
            ..Default::default()
        };
        let result = load_listening_stats_from_connection(&connection, &request).unwrap();
        assert_eq!(result.summary.artist_count, 3);
        assert_eq!(result.summary.play_count, 3);
        assert_eq!(result.summary.total_seconds, 60.0);
        assert_eq!(result.top_tracks.len(), 1);
        let artists = result
            .top_artists
            .iter()
            .map(|row| {
                (
                    row.key.as_str(),
                    row.listen_seconds,
                    row.play_count,
                    row.track_count,
                )
            })
            .collect::<Vec<_>>();
        assert_eq!(artists, [("bob", 60.0, 3, 2), ("alice", 40.0, 2, 1)]);
    }

    #[test]
    fn listening_stats_artist_ties_use_play_count_then_name() {
        let tracks = [
            ("one", "Zara", 50.0, 4),
            ("two", "Bea", 50.0, 4),
            ("three", "Ada", 50.0, 1),
            ("four", "Mina", 100.0, 1),
        ]
        .into_iter()
        .map(|(id, artist, listen_seconds, play_count)| {
            (
                id.to_owned(),
                ListeningStatsTrackAggregate {
                    track_id: id.to_owned(),
                    artists: vec![artist.to_owned()],
                    artwork: format!("{id}.jpg"),
                    listen_seconds,
                    play_count,
                    ..Default::default()
                },
            )
        })
        .collect();

        let ranks = build_listening_artist_ranks(&tracks);
        let names = ranks
            .iter()
            .map(|row| row.artist.as_str())
            .collect::<Vec<_>>();
        assert_eq!(names, ["Mina", "Bea", "Zara", "Ada"]);
        assert_eq!(ranks[0].artwork, "four.jpg");
    }
}
