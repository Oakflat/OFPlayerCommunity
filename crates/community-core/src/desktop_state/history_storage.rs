fn load_recent_history_from_connection(
    connection: &Connection,
    limit: usize,
) -> Result<Vec<Value>, String> {
    let query_limit = if limit == 0 {
        100_i64
    } else {
        i64::try_from(limit).unwrap_or(i64::MAX)
    };

    load_payloads(
        connection,
        "SELECT payload_json FROM playback_history ORDER BY recorded_at_text DESC, id DESC LIMIT ?1",
        [query_limit],
        "desktop playback history",
    )
}

fn upsert_history_entries(transaction: &Transaction<'_>, entries: &[Value]) -> Result<(), String> {
    if entries.is_empty() {
        return Ok(());
    }

    let mut statement = transaction
        .prepare(
            "INSERT INTO playback_history (id, track_id, recorded_at_text, payload_json, updated_at)
             VALUES (?1, ?2, ?3, ?4, ?5)
             ON CONFLICT(id) DO UPDATE SET
               track_id = excluded.track_id,
               recorded_at_text = excluded.recorded_at_text,
               payload_json = excluded.payload_json,
               updated_at = excluded.updated_at",
        )
        .map_err(|error| format!("Failed to prepare desktop playback history upsert: {error}"))?;
    let mut latest_statement = transaction
        .prepare(
            "INSERT INTO playback_history_latest
               (track_id, latest_history_id, recorded_at_text, updated_at)
             VALUES (?1, ?2, ?3, ?4)
             ON CONFLICT(track_id) DO UPDATE SET
               latest_history_id = excluded.latest_history_id,
               recorded_at_text = excluded.recorded_at_text,
               updated_at = excluded.updated_at
             WHERE excluded.recorded_at_text > playback_history_latest.recorded_at_text
                OR (
                  excluded.recorded_at_text = playback_history_latest.recorded_at_text
                  AND excluded.latest_history_id > playback_history_latest.latest_history_id
                )",
        )
        .map_err(|error| {
            format!("Failed to prepare desktop playback history latest projection upsert: {error}")
        })?;

    for entry in entries {
        let id = required_text_field(entry, "id", "desktop playback history entry")?;
        let track_id = optional_text_field(entry, "trackId");
        let recorded_at =
            required_text_field(entry, "recordedAt", "desktop playback history entry")?;
        let payload_json = serialize_value(entry, "desktop playback history entry")?;
        let updated_at = current_unix_timestamp();

        statement
            .execute(params![id, track_id, recorded_at, payload_json, updated_at])
            .map_err(|error| {
                format!("Failed to upsert desktop playback history entry '{id}': {error}")
            })?;

        if entry
            .get("type")
            .and_then(Value::as_str)
            .unwrap_or("played")
            == "played"
        {
            if let Some(track_id) = track_id
                .as_deref()
                .map(str::trim)
                .filter(|value| !value.is_empty())
            {
                latest_statement
                    .execute(params![track_id, id, recorded_at, updated_at])
                    .map_err(|error| {
                        format!(
                            "Failed to upsert desktop playback history latest projection for '{id}': {error}"
                        )
                    })?;
            }
        }
    }

    Ok(())
}
