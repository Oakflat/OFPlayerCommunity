//! Revision-keyed browse projections for local catalog data.
use crate::album_year_browse::{AlbumYearFacet, AlbumYearGroup, AlbumYearSummary};
use crate::catalog_browse::{artist_names, text_key};
use rusqlite::{params, Connection, OptionalExtension};
use serde_json::{json, Value};
use std::collections::{BTreeMap, BTreeSet, HashMap, HashSet};
use std::sync::Arc;

pub(crate) const ARTISTS: &str = "artist_summary";
pub(crate) const ALBUMS: &str = "album_summary";
pub(crate) const YEARS: &str = "album_year_summary";
pub(crate) const COUNTS: &str = "nav_group_counts";
const PROJECTIONS: [&str; 4] = [ARTISTS, ALBUMS, YEARS, COUNTS];
const MAX_DURATION: f64 = 900_000_000_000.0;

pub(crate) fn initialize(db: &Connection) -> Result<(), String> {
    db.execute_batch(
        "CREATE TABLE IF NOT EXISTS catalog_browse_cache (
           cache_key TEXT PRIMARY KEY NOT NULL, library_id TEXT NOT NULL,
           catalog_revision INTEGER NOT NULL,
           payload_json TEXT NOT NULL, updated_at INTEGER NOT NULL
         );
         CREATE INDEX IF NOT EXISTS idx_catalog_browse_cache_library
           ON catalog_browse_cache(library_id);
         CREATE TRIGGER IF NOT EXISTS delete_library_browse_cache AFTER DELETE ON libraries
         BEGIN DELETE FROM catalog_browse_cache WHERE library_id=OLD.id; END;",
    )
    .map_err(|e| e.to_string())
}

pub(crate) fn revision(db: &Connection) -> Result<u64, String> {
    Ok(crate::db_helpers::load_json_from_connection(
        db,
        crate::desktop_state::REVISION_CATALOG_STATE_KEY,
    )?
    .and_then(|value| value.as_u64())
    .unwrap_or_default())
}

#[derive(Default)]
pub(crate) struct BrowseCache {
    generation: Option<u64>,
    entries: HashMap<String, Arc<Value>>,
    #[cfg(test)]
    pub(crate) disk_hits: usize,
}

impl BrowseCache {
    pub(crate) fn clear(&mut self) {
        self.generation = None;
        self.entries.clear();
    }
}

pub(crate) fn get(
    db: &Connection,
    library: &str,
    projection: &str,
    cache: &mut BrowseCache,
) -> Result<Arc<Value>, String> {
    let tx = db.unchecked_transaction().map_err(|e| e.to_string())?;
    let generation = revision(&tx)?;
    if cache.generation.as_ref() != Some(&generation) {
        cache.entries.clear();
        cache.generation = Some(generation);
    }
    let key = format!("{projection}:{library}");
    if let Some(value) = cache.entries.get(&key) {
        return Ok(Arc::clone(value));
    }
    let has_table = tx
        .query_row(
            "SELECT EXISTS(SELECT 1 FROM main.sqlite_schema WHERE name='catalog_browse_cache')",
            [],
            |r| r.get::<_, bool>(0),
        )
        .map_err(|e| e.to_string())?;
    // Preserve the full u64 bit pattern in SQLite's signed INTEGER.
    let revision_key = generation as i64;
    if has_table {
        let raw = tx
            .query_row(
                "SELECT payload_json FROM catalog_browse_cache
             WHERE cache_key=?1 AND catalog_revision=?2",
                params![key, revision_key],
                |r| r.get::<_, String>(0),
            )
            .optional()
            .map_err(|e| e.to_string())?;
        if let Some(value) = raw.and_then(|raw| serde_json::from_str::<Value>(&raw).ok()) {
            let value = Arc::new(value);
            cache.entries.insert(key, Arc::clone(&value));
            #[cfg(test)]
            {
                cache.disk_hits += 1;
            }
            return Ok(value);
        }
    }
    let values = build(&tx, library, generation, None)?;
    if has_table && !tx.is_readonly("main").map_err(|e| e.to_string())? {
        let rows: Vec<_> = PROJECTIONS
            .iter()
            .zip(&values)
            .map(|(kind, value)| (format!("{kind}:{library}"), value.to_string()))
            .collect();
        let encoded = serde_json::to_string(&rows).map_err(|e| e.to_string())?;
        let result = tx.execute(
            "INSERT INTO catalog_browse_cache
             SELECT json_extract(value,'$[0]'),?1,?2,json_extract(value,'$[1]'),unixepoch()
             FROM json_each(?3) WHERE true
             ON CONFLICT(cache_key) DO UPDATE SET catalog_revision=excluded.catalog_revision,
               payload_json=excluded.payload_json,
               updated_at=excluded.updated_at",
            params![library, revision_key, encoded],
        );
        if let Err(error) = result.and_then(|_| tx.commit()) {
            eprintln!("browse-cache-write: {error}");
        }
    }
    for (kind, value) in PROJECTIONS.into_iter().zip(values) {
        cache
            .entries
            .insert(format!("{kind}:{library}"), Arc::new(value));
    }
    cache
        .entries
        .get(&key)
        .cloned()
        .ok_or_else(|| format!("Unknown browse projection {projection}"))
}

#[derive(Default)]
struct Group {
    label: String,
    sample: String,
    count: usize,
    duration: f64,
    credits: BTreeSet<String>,
    years: BTreeSet<u16>,
    year_durations: Vec<(String, f64)>,
}

impl Group {
    fn add(&mut self, id: &str, label: &str, duration: f64) {
        if self.count == 0 || id < self.sample.as_str() {
            self.sample = id.to_owned();
            self.label = label.to_owned();
        }
        self.count += 1;
        self.duration = (self.duration + duration).min(f64::MAX);
    }

    fn payload(&self, artwork: &HashMap<String, String>) -> Value {
        json!({
            "key": self.label, "label": self.label, "trackCount": self.count,
            "durationSeconds": self.duration, "sampleTrackId": self.sample,
            "sampleArtwork": artwork.get(&self.sample).map(String::as_str).unwrap_or_default(),
            "artistsText": self.artists_text(),
        })
    }

    fn artists_text(&self) -> String {
        self.credits
            .iter()
            .map(String::as_str)
            .collect::<Vec<_>>()
            .join(" / ")
    }
}

fn sample_artwork<'a>(
    db: &Connection,
    groups: impl Iterator<Item = &'a Group>,
) -> Result<HashMap<String, String>, String> {
    let ids: HashSet<_> = groups.map(|group| &group.sample).collect();
    let ids = serde_json::to_string(&ids).map_err(|e| e.to_string())?;
    let mut stmt = db
        .prepare(
            "SELECT track_id,COALESCE(NULLIF(trim(artwork_path),''),NULLIF(trim(artwork_text),''),'')
         FROM track_artwork WHERE track_id IN (SELECT value FROM json_each(?1))",
        )
        .map_err(|e| e.to_string())?;
    let rows = stmt
        .query_map([ids], |r| Ok((r.get(0)?, r.get(1)?)))
        .map_err(|e| e.to_string())?;
    rows.collect::<Result<_, _>>().map_err(|e| e.to_string())
}

pub(crate) fn build(
    db: &Connection,
    library: &str,
    revision: u64,
    artist_filter: Option<&str>,
) -> Result<[Value; 4], String> {
    let filter = artist_filter.map(text_key);
    let mut artists = BTreeMap::<String, Group>::new();
    let mut albums = BTreeMap::<String, Group>::new();
    let mut nav_artists = HashSet::new();
    let mut query = db
        .prepare(
            "SELECT t.id,t.album,t.artist,t.album_artist,
                CASE WHEN typeof(t.duration) IN ('integer','real') THEN t.duration END,b.artists_json,
                CASE WHEN json_valid(t.payload_json) THEN
                    CASE WHEN json_type(t.payload_json,'$.year')='integer'
                         AND typeof(json_extract(t.payload_json,'$.year'))='integer'
                         THEN json_extract(t.payload_json,'$.year') END END
         FROM tracks t LEFT JOIN track_browse_metadata b ON b.track_id=t.id
         WHERE t.library_id=?1",
        )
        .map_err(|e| e.to_string())?;
    let mut rows = query.query([library]).map_err(|e| e.to_string())?;
    while let Some(row) = rows.next().map_err(|e| e.to_string())? {
        let id = row
            .get_ref(0)
            .map_err(|e| e.to_string())?
            .as_str()
            .map_err(|e| e.to_string())?;
        let album: Option<String> = row.get(1).map_err(|e| e.to_string())?;
        let artist: Option<String> = row.get(2).map_err(|e| e.to_string())?;
        let owner: Option<String> = row.get(3).map_err(|e| e.to_string())?;
        let duration = row
            .get::<_, Option<f64>>(4)
            .map_err(|e| e.to_string())?
            .filter(|v| v.is_finite() && *v > 0.0)
            .unwrap_or(0.0);
        let credits: Option<String> = row.get(5).map_err(|e| e.to_string())?;
        let year: Option<i64> = row.get(6).map_err(|e| e.to_string())?;
        let structured: Vec<String> = credits
            .as_deref()
            .and_then(|raw| serde_json::from_str(raw).ok())
            .unwrap_or_default();
        let mut names = artist_names(structured.iter().map(String::as_str));
        if filter.is_none() && credits.is_some() {
            nav_artists.extend(names.iter().map(|name| text_key(name)));
        }
        if names.is_empty() {
            names = artist_names(
                artist
                    .as_deref()
                    .filter(|v| !v.trim().is_empty())
                    .or(owner.as_deref()),
            );
        }
        if names.is_empty() {
            names.push("未知艺术家".into());
        }
        if filter
            .as_ref()
            .is_some_and(|key| !names.iter().any(|name| text_key(name) == *key))
        {
            continue;
        }
        for name in &names {
            artists
                .entry(text_key(name))
                .or_default()
                .add(id, name, duration);
        }
        let label = album
            .as_deref()
            .map(str::trim)
            .filter(|s| !s.is_empty())
            .unwrap_or("未知专辑");
        let group = albums.entry(text_key(label)).or_default();
        group.add(id, label, duration);
        group.credits.extend(names);
        if let Some(owner) = owner.as_deref().map(str::trim).filter(|s| !s.is_empty()) {
            group.credits.insert(owner.to_owned());
        }
        if let Some(year) = year.filter(|year| (1..=9999).contains(year)) {
            group.years.insert(year as u16);
        }
        if duration > 0.0 {
            group
                .year_durations
                .push((id.to_owned(), duration.min(MAX_DURATION)));
        }
    }

    let artwork = sample_artwork(db, artists.values().chain(albums.values()))?;
    let artist_groups: Vec<_> = artists
        .values()
        .map(|group| group.payload(&artwork))
        .collect();
    let album_groups: Vec<_> = albums
        .values()
        .map(|group| group.payload(&artwork))
        .collect();
    let revision = revision.to_string();
    let counts = json!({"albumCount": albums.len(), "artistCount": nav_artists.len()});
    let years = year_summary(library, &revision, albums, &artwork);
    Ok([
        json!({"catalogRevision": revision, "groups": artist_groups}),
        json!({"catalogRevision": revision, "groups": album_groups}),
        serde_json::to_value(years).map_err(|e| e.to_string())?,
        counts,
    ])
}

fn year_summary(
    library: &str,
    revision: &str,
    albums: BTreeMap<String, Group>,
    artwork: &HashMap<String, String>,
) -> AlbumYearSummary {
    let mut facets = BTreeMap::<u16, usize>::new();
    let mut unknown_album_count = 0;
    let groups = albums
        .into_values()
        .map(|mut album| {
            unknown_album_count += usize::from(album.years.is_empty());
            for year in &album.years {
                *facets.entry(*year).or_default() += 1;
            }
            // Preserve the binary track ID summation order of tag-year results.
            album.year_durations.sort_unstable_by(|a, b| a.0.cmp(&b.0));
            let duration_seconds = album
                .year_durations
                .iter()
                .fold(0.0_f64, |sum, (_, duration)| {
                    (sum + duration).min(MAX_DURATION)
                });
            let artists = album.artists_text();
            AlbumYearGroup {
                sample_artwork: artwork
                    .get(&album.sample)
                    .filter(|s| !s.is_empty())
                    .cloned(),
                artists_text: (!artists.is_empty()).then_some(artists),
                key: album.label.clone(),
                label: album.label,
                track_count: album.count,
                duration_seconds,
                sample_track_id: album.sample,
                years: album.years.into_iter().collect(),
            }
        })
        .collect();
    AlbumYearSummary {
        schema_version: 1,
        library_id: library.to_owned(),
        catalog_revision: revision.to_owned(),
        groups,
        year_facets: facets
            .into_iter()
            .rev()
            .map(|(year, count)| AlbumYearFacet { year, count })
            .collect(),
        unknown_album_count,
    }
}
