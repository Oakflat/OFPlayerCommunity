//! Bounded histograms of stored catalog scalars, not a media scan or a claim
//! about playback support, recording quality, or the current output device.

use rusqlite::{types::ValueRef, Connection};
use serde::Serialize;
use serde_json::Value;

const MAX_LIBRARY_ID_BYTES: usize = 512;
const FORMAT_KEYS: [&str; 18] = [
    "aac", "aifc", "aiff", "alac", "ape", "dff", "dsf", "flac", "m4a", "mp3", "mp4", "ogg", "opus",
    "wav", "wavpack", "wma", "unknown", "other",
];
const SAMPLE_RATES: [i64; 23] = [
    8000, 11025, 12000, 16000, 22050, 24000, 32000, 44100, 48000, 64000, 88200, 96000, 176400,
    192000, 352800, 384000, 705600, 768000, 2822400, 5644800, 11289600, 22579200, 45158400,
];
const SAMPLE_RATE_KEYS: [&str; 25] = [
    "8000", "11025", "12000", "16000", "22050", "24000", "32000", "44100", "48000", "64000",
    "88200", "96000", "176400", "192000", "352800", "384000", "705600", "768000", "2822400",
    "5644800", "11289600", "22579200", "45158400", "unknown", "other",
];
const BIT_DEPTHS: [i64; 7] = [1, 8, 16, 20, 24, 32, 64];
const BIT_DEPTH_KEYS: [&str; 9] = ["1", "8", "16", "20", "24", "32", "64", "unknown", "other"];

#[derive(Debug, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct StoredAudioMetadataOverview {
    pub(crate) schema_version: u32,
    pub(crate) library_id: String,
    // Advisory only: metadata can change without this revision changing.
    pub(crate) catalog_revision: String,
    pub(crate) total_track_count: i64,
    pub(crate) formats: Vec<MetadataBucket>,
    pub(crate) sample_rates: Vec<MetadataBucket>,
    pub(crate) bit_depths: Vec<MetadataBucket>,
}

#[derive(Debug, Serialize)]
pub struct MetadataBucket {
    pub(crate) key: &'static str,
    pub(crate) count: i64,
}

/// Validate the new command without normalizing the opaque library identity.
/// The native host maps these errors to its existing invalid-arguments code.
pub fn active_library_argument(args: &Value) -> Result<&str, String> {
    let object = args
        .as_object()
        .ok_or("Stored audio metadata arguments must be an object.")?;
    if object.keys().any(|key| key != "activeLibrary") {
        return Err("Stored audio metadata overview accepts only activeLibrary.".to_owned());
    }
    let library_id = object
        .get("activeLibrary")
        .and_then(Value::as_str)
        .ok_or("activeLibrary is required and must be a non-empty string.")?;
    validate_library_id(library_id)?;
    Ok(library_id)
}

fn validate_library_id(library_id: &str) -> Result<(), String> {
    if library_id.trim().is_empty() {
        return Err("activeLibrary is required and must be a non-empty string.".to_owned());
    }
    if library_id.len() > MAX_LIBRARY_ID_BYTES {
        return Err("activeLibrary exceeds 512 UTF-8 bytes.".to_owned());
    }
    Ok(())
}

/// Read the library and its stored metadata from one SQLite snapshot.
pub(crate) fn summary(
    connection: &Connection,
    library_id: &str,
) -> Result<StoredAudioMetadataOverview, String> {
    validate_library_id(library_id)?;
    let transaction = connection
        .unchecked_transaction()
        .map_err(|error| format!("Failed to start stored audio metadata snapshot: {error}"))?;
    let library_exists: bool = transaction
        .query_row(
            "SELECT EXISTS(SELECT 1 FROM libraries WHERE id = ?1)",
            [library_id],
            |row| row.get(0),
        )
        .map_err(|error| format!("Failed to read stored audio metadata library: {error}"))?;
    if !library_exists {
        return Err("Library not found.".to_owned());
    }
    let catalog_revision =
        crate::db_helpers::load_json_from_connection(&transaction, "revision.catalog")?
            .and_then(|value| value.as_u64())
            .unwrap_or(0)
            .to_string();

    let mut total_track_count = 0i64;
    let mut formats = [0i64; FORMAT_KEYS.len()];
    let mut sample_rates = [0i64; SAMPLE_RATE_KEYS.len()];
    let mut bit_depths = [0i64; BIT_DEPTH_KEYS.len()];
    {
        // Stream only the three stored scalars. No payload, artwork, file I/O,
        // query projection, sorting, or memory growth with library diversity.
        let mut statement = transaction
            .prepare("SELECT format, sample_rate, bit_depth FROM tracks WHERE library_id = ?1")
            .map_err(|error| format!("Failed to query stored audio metadata: {error}"))?;
        let rows = statement
            .query_map([library_id], |row| {
                Ok((
                    format_bucket(row.get_ref(0)?),
                    numeric_bucket(row.get_ref(1)?, &SAMPLE_RATES),
                    numeric_bucket(row.get_ref(2)?, &BIT_DEPTHS),
                ))
            })
            .map_err(|error| format!("Failed to query stored audio metadata: {error}"))?;
        for row in rows {
            let (format, sample_rate, bit_depth) =
                row.map_err(|error| format!("Failed to read stored audio metadata: {error}"))?;
            increment(&mut total_track_count)?;
            increment(&mut formats[format])?;
            increment(&mut sample_rates[sample_rate])?;
            increment(&mut bit_depths[bit_depth])?;
        }
    }
    let overview = StoredAudioMetadataOverview {
        schema_version: 1,
        library_id: library_id.to_owned(),
        catalog_revision,
        total_track_count,
        formats: buckets(FORMAT_KEYS, formats, total_track_count)?,
        sample_rates: buckets(SAMPLE_RATE_KEYS, sample_rates, total_track_count)?,
        bit_depths: buckets(BIT_DEPTH_KEYS, bit_depths, total_track_count)?,
    };
    transaction
        .commit()
        .map_err(|error| format!("Failed to finish stored audio metadata snapshot: {error}"))?;
    Ok(overview)
}

fn format_bucket(value: ValueRef<'_>) -> usize {
    let ValueRef::Text(mut text) = value else {
        return FORMAT_KEYS.len() - 2;
    };
    // Include VT explicitly; Unicode/HTML whitespace rules are not this policy.
    let is_space = |byte: &u8| matches!(*byte, b' ' | b'\t' | b'\r' | b'\n' | 0x0b | 0x0c);
    while text.first().is_some_and(is_space) {
        text = &text[1..];
    }
    while text.last().is_some_and(is_space) {
        text = &text[..text.len() - 1];
    }
    if text.is_empty() {
        return FORMAT_KEYS.len() - 2;
    }
    let canonical: &[u8] = if text.eq_ignore_ascii_case(b"aif") {
        b"aiff"
    } else if text.eq_ignore_ascii_case(b"wave") {
        b"wav"
    } else if text.eq_ignore_ascii_case(b"wv") {
        b"wavpack"
    } else {
        text
    };
    // Borrowed byte comparisons also safely classify invalid UTF-8 TEXT and
    // giant labels without copying/lowercasing or retaining their contents.
    FORMAT_KEYS[..FORMAT_KEYS.len() - 2]
        .iter()
        .position(|key| canonical.eq_ignore_ascii_case(key.as_bytes()))
        .unwrap_or(FORMAT_KEYS.len() - 1)
}

fn numeric_bucket(value: ValueRef<'_>, known: &[i64]) -> usize {
    match value {
        ValueRef::Integer(value) if value > 0 => known
            .iter()
            .position(|candidate| *candidate == value)
            .unwrap_or(known.len() + 1),
        _ => known.len(),
    }
}

fn increment(count: &mut i64) -> Result<(), String> {
    *count = count
        .checked_add(1)
        .ok_or("Stored audio metadata count exceeds Int64 range.")?;
    Ok(())
}

fn buckets<const N: usize>(
    keys: [&'static str; N],
    counts: [i64; N],
    total: i64,
) -> Result<Vec<MetadataBucket>, String> {
    let sum = counts
        .iter()
        .try_fold(0i64, |sum, count| sum.checked_add(*count))
        .ok_or("Stored audio metadata histogram exceeds Int64 range.")?;
    if sum != total {
        return Err(
            "Stored audio metadata histogram does not conserve its track count.".to_owned(),
        );
    }
    // Exactly 52 fixed buckets plus a <=512-byte ID keep every result bounded,
    // including JSON escaping and maximum-width counts, below the 16 KiB limit.
    Ok(keys
        .into_iter()
        .zip(counts)
        .map(|(key, count)| MetadataBucket { key, count })
        .collect())
}
