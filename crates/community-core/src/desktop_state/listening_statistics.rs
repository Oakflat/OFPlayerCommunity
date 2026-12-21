const DEFAULT_LISTENING_STATS_DAYS: usize = 365;
const MAX_LISTENING_STATS_DAYS: usize = 3660;
const DEFAULT_LISTENING_STATS_TRACK_LIMIT: usize = 24;
const MAX_LISTENING_STATS_TRACK_LIMIT: usize = 100;
const DEFAULT_LISTENING_STATS_ARTIST_LIMIT: usize = 12;
const MAX_LISTENING_STATS_ARTIST_LIMIT: usize = 60;
const DEFAULT_LISTENING_STATS_ALBUM_LIMIT: usize = 12;
const MAX_LISTENING_STATS_ALBUM_LIMIT: usize = 60;
const DEFAULT_LISTENING_STATS_ALBUM_TRACK_LIMIT: usize = 6;
const MAX_LISTENING_STATS_ALBUM_TRACK_LIMIT: usize = 20;
const MAX_LISTENING_SEGMENT_SECONDS: f64 = 4.0 * 60.0 * 60.0;
const MAX_OPEN_SEGMENT_WALL_SECONDS: f64 = 12.0 * 60.0 * 60.0;

#[derive(Debug, Clone)]
struct RawListeningHistoryRow {
    track_id: String,
    recorded_at: String,
    payload_json: String,
    title: String,
    display_title: String,
    artist: String,
    artists_json: String,
    album_artist: String,
    album: String,
    track_duration: f64,
    artwork_text: String,
    artwork_path: String,
    artwork_content_hash: String,
    artwork_mime_type: String,
    artwork_byte_length: i64,
}

#[derive(Debug, Clone)]
struct ListeningHistoryEvent {
    track_id: String,
    entry_type: String,
    position: f64,
    duration: f64,
    recorded_at: DateTime<Utc>,
    title: String,
    artist: String,
    artists: Vec<String>,
    album: String,
    album_artist: String,
    artwork: String,
}

#[derive(Debug, Clone, Default)]
struct ListeningStatsDailyAggregate {
    seconds: f64,
    play_count: usize,
}

#[derive(Debug, Clone, Default)]
struct ListeningStatsTrackAggregate {
    track_id: String,
    title: String,
    artist: String,
    artists: Vec<String>,
    album: String,
    album_artist: String,
    artwork: String,
    duration: f64,
    listen_seconds: f64,
    play_count: usize,
}

#[derive(Debug, Clone, Default)]
struct ListeningStatsAlbumAggregate {
    key: String,
    album: String,
    album_artist: String,
    artwork: String,
    listen_seconds: f64,
    play_count: usize,
    track_ids: HashSet<String>,
}

fn normalize_listening_stats_limit(
    value: Option<usize>,
    default_value: usize,
    max_value: usize,
) -> usize {
    value.unwrap_or(default_value).clamp(1, max_value)
}

fn normalized_optional_request_text(value: Option<&str>) -> Option<String> {
    value
        .map(str::trim)
        .filter(|text| !text.is_empty())
        .map(String::from)
}

fn listening_stats_local_date(timestamp: DateTime<Utc>, timezone_offset_minutes: i32) -> NaiveDate {
    (timestamp - Duration::minutes(i64::from(timezone_offset_minutes))).date_naive()
}

fn listening_stats_local_midnight_to_utc(
    date: NaiveDate,
    timezone_offset_minutes: i32,
) -> DateTime<Utc> {
    let offset = Duration::minutes(i64::from(timezone_offset_minutes));
    let local_midnight = date
        .and_hms_opt(0, 0, 0)
        .unwrap_or_else(|| Utc::now().naive_utc());

    DateTime::<Utc>::from_naive_utc_and_offset(local_midnight + offset, Utc)
}

fn listening_stats_date_key(date: NaiveDate) -> String {
    date.format("%Y-%m-%d").to_string()
}

fn parse_listening_stats_timestamp(value: &str) -> Result<DateTime<Utc>, String> {
    DateTime::parse_from_rfc3339(value)
        .map(|timestamp| timestamp.with_timezone(&Utc))
        .map_err(|error| format!("Failed to parse playback history timestamp '{value}': {error}"))
}

fn normalized_history_entry_type(value: Option<String>) -> String {
    value
        .map(|entry_type| entry_type.trim().to_ascii_lowercase())
        .filter(|entry_type| !entry_type.is_empty())
        .unwrap_or_else(|| String::from("played"))
}

fn nonnegative_finite(value: f64) -> f64 {
    if value.is_finite() && value > 0.0 {
        value
    } else {
        0.0
    }
}

fn create_listening_history_event(
    row: RawListeningHistoryRow,
) -> Result<ListeningHistoryEvent, String> {
    let payload = deserialize_value(&row.payload_json, "desktop listening stats history entry")?;
    let position = optional_number_as_f64(&payload, "position")
        .map(nonnegative_finite)
        .unwrap_or_default();
    let payload_duration = optional_number_as_f64(&payload, "duration")
        .map(nonnegative_finite)
        .unwrap_or_default();
    let duration = if payload_duration > 0.0 {
        payload_duration
    } else {
        nonnegative_finite(row.track_duration)
    };
    let title = if row.display_title.trim().is_empty() {
        row.title.trim().to_string()
    } else {
        row.display_title.trim().to_string()
    };
    let credits = serde_json::from_str::<Vec<String>>(&row.artists_json).unwrap_or_default();
    let mut artists = crate::catalog_browse::artist_names(credits.iter().map(String::as_str));
    if artists.is_empty() {
        artists =
            crate::catalog_browse::artist_names([row.artist.as_str(), row.album_artist.as_str()]);
    }

    Ok(ListeningHistoryEvent {
        track_id: row.track_id,
        entry_type: normalized_history_entry_type(optional_text_field(&payload, "type")),
        position,
        duration,
        recorded_at: parse_listening_stats_timestamp(&row.recorded_at)?,
        title,
        artist: row.artist.trim().to_string(),
        artists,
        album: row.album.trim().to_string(),
        album_artist: row.album_artist.trim().to_string(),
        artwork: resolve_stored_track_artwork(
            row.artwork_text,
            row.artwork_path,
            row.artwork_content_hash,
            row.artwork_mime_type,
            row.artwork_byte_length,
        )
        .reference,
    })
}

fn ensure_listening_track_aggregate<'a>(
    tracks: &'a mut HashMap<String, ListeningStatsTrackAggregate>,
    event: &ListeningHistoryEvent,
) -> &'a mut ListeningStatsTrackAggregate {
    let aggregate =
        tracks
            .entry(event.track_id.clone())
            .or_insert_with(|| ListeningStatsTrackAggregate {
                track_id: event.track_id.clone(),
                title: event.title.clone(),
                artist: event.artist.clone(),
                artists: event.artists.clone(),
                album: event.album.clone(),
                album_artist: event.album_artist.clone(),
                artwork: event.artwork.clone(),
                duration: event.duration,
                listen_seconds: 0.0,
                play_count: 0,
            });

    if aggregate.artwork.is_empty() && !event.artwork.is_empty() {
        aggregate.artwork = event.artwork.clone();
    }

    aggregate
}

fn listening_album_key(event: &ListeningHistoryEvent) -> String {
    let album = event.album.trim().to_ascii_lowercase();
    let album_artist = event.album_artist.trim().to_ascii_lowercase();
    let artist = event.artist.trim().to_ascii_lowercase();

    format!(
        "{album}\u{1f}{}\u{1f}{artist}",
        if album_artist.is_empty() {
            artist.as_str()
        } else {
            album_artist.as_str()
        }
    )
}

fn ensure_listening_album_aggregate<'a>(
    albums: &'a mut HashMap<String, ListeningStatsAlbumAggregate>,
    event: &ListeningHistoryEvent,
) -> &'a mut ListeningStatsAlbumAggregate {
    let key = listening_album_key(event);

    let aggregate = albums
        .entry(key.clone())
        .or_insert_with(|| ListeningStatsAlbumAggregate {
            key,
            album: event.album.clone(),
            album_artist: if event.album_artist.is_empty() {
                event.artist.clone()
            } else {
                event.album_artist.clone()
            },
            artwork: event.artwork.clone(),
            listen_seconds: 0.0,
            play_count: 0,
            track_ids: HashSet::new(),
        });

    if aggregate.artwork.is_empty() && !event.artwork.is_empty() {
        aggregate.artwork = event.artwork.clone();
    }

    aggregate
}

fn add_listening_play_count(
    event: &ListeningHistoryEvent,
    daily: &mut BTreeMap<String, ListeningStatsDailyAggregate>,
    tracks: &mut HashMap<String, ListeningStatsTrackAggregate>,
    albums: &mut HashMap<String, ListeningStatsAlbumAggregate>,
    timezone_offset_minutes: i32,
) {
    let date_key = listening_stats_date_key(listening_stats_local_date(
        event.recorded_at,
        timezone_offset_minutes,
    ));

    if let Some(day) = daily.get_mut(&date_key) {
        day.play_count += 1;
    }

    let track = ensure_listening_track_aggregate(tracks, event);
    track.play_count += 1;
    let album = ensure_listening_album_aggregate(albums, event);
    album.play_count += 1;
    album.track_ids.insert(event.track_id.clone());
}

fn add_listening_seconds_to_daily(
    daily: &mut BTreeMap<String, ListeningStatsDailyAggregate>,
    start_at: DateTime<Utc>,
    end_at: DateTime<Utc>,
    listen_seconds: f64,
    timezone_offset_minutes: i32,
) {
    if listen_seconds <= 0.0 {
        return;
    }

    let wall_seconds = (end_at - start_at).num_milliseconds().max(0) as f64 / 1000.0;

    if wall_seconds <= 0.0 {
        let date_key = listening_stats_date_key(listening_stats_local_date(
            start_at,
            timezone_offset_minutes,
        ));

        if let Some(day) = daily.get_mut(&date_key) {
            day.seconds += listen_seconds;
        }
        return;
    }

    let mut segment_start = start_at;

    while segment_start < end_at {
        let local_date = listening_stats_local_date(segment_start, timezone_offset_minutes);
        let next_date = local_date.succ_opt().unwrap_or(local_date);
        let next_midnight_utc =
            listening_stats_local_midnight_to_utc(next_date, timezone_offset_minutes);
        let segment_end = next_midnight_utc.min(end_at);
        let segment_wall = (segment_end - segment_start).num_milliseconds().max(0) as f64 / 1000.0;

        if segment_wall <= 0.0 {
            break;
        }

        let date_key = listening_stats_date_key(local_date);

        if let Some(day) = daily.get_mut(&date_key) {
            day.seconds += listen_seconds * (segment_wall / wall_seconds);
        }

        segment_start = segment_end;
    }
}

fn add_listening_seconds(
    event: &ListeningHistoryEvent,
    listen_seconds: f64,
    segment_end: DateTime<Utc>,
    daily: &mut BTreeMap<String, ListeningStatsDailyAggregate>,
    tracks: &mut HashMap<String, ListeningStatsTrackAggregate>,
    albums: &mut HashMap<String, ListeningStatsAlbumAggregate>,
    timezone_offset_minutes: i32,
) {
    let listen_seconds = listen_seconds.max(0.0);

    if listen_seconds <= 0.0 {
        return;
    }

    add_listening_seconds_to_daily(
        daily,
        event.recorded_at,
        segment_end,
        listen_seconds,
        timezone_offset_minutes,
    );

    let track = ensure_listening_track_aggregate(tracks, event);
    track.listen_seconds += listen_seconds;
    let album = ensure_listening_album_aggregate(albums, event);
    album.listen_seconds += listen_seconds;
    album.track_ids.insert(event.track_id.clone());
}

fn estimate_listening_segment_seconds(
    opened: &ListeningHistoryEvent,
    closing: Option<&ListeningHistoryEvent>,
    segment_end: DateTime<Utc>,
) -> f64 {
    let wall_seconds = (segment_end - opened.recorded_at).num_milliseconds().max(0) as f64 / 1000.0;

    if wall_seconds <= 0.0 {
        return 0.0;
    }

    let mut listen_seconds = wall_seconds;

    if let Some(closing) = closing.filter(|event| event.track_id == opened.track_id) {
        let position_delta = closing.position - opened.position;

        if position_delta.is_finite() && position_delta > 0.0 {
            listen_seconds = position_delta;
        } else if closing.entry_type == "ended" && opened.duration > opened.position {
            listen_seconds = opened.duration - opened.position;
        }
    }

    if opened.duration > opened.position {
        listen_seconds = listen_seconds.min(opened.duration - opened.position);
    }

    listen_seconds
        .min(wall_seconds)
        .clamp(0.0, MAX_LISTENING_SEGMENT_SECONDS)
}

fn close_listening_segment(
    opened: &ListeningHistoryEvent,
    closing: Option<&ListeningHistoryEvent>,
    segment_end: DateTime<Utc>,
    daily: &mut BTreeMap<String, ListeningStatsDailyAggregate>,
    tracks: &mut HashMap<String, ListeningStatsTrackAggregate>,
    albums: &mut HashMap<String, ListeningStatsAlbumAggregate>,
    timezone_offset_minutes: i32,
) {
    let listen_seconds = estimate_listening_segment_seconds(opened, closing, segment_end);

    add_listening_seconds(
        opened,
        listen_seconds,
        segment_end,
        daily,
        tracks,
        albums,
        timezone_offset_minutes,
    );
}
