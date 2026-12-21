impl DesktopStateStore {
    pub fn load_recent_history(&self, limit: usize) -> Result<Vec<Value>, String> {
        let connection = self.connection()?;
        load_recent_history_from_connection(&connection, limit)
    }

    pub fn load_listening_stats(
        &self,
        request: &ListeningStatsRequest,
    ) -> Result<ListeningStatsSnapshot, String> {
        let connection = self.connection()?;
        load_listening_stats_from_connection(&connection, request)
    }

    pub fn append_history_entry(&self, entry: &Value) -> Result<(), String> {
        let mut connection = self.connection()?;
        let transaction = connection.transaction().map_err(|error| {
            format!("Failed to open the desktop playback history transaction: {error}")
        })?;

        upsert_history_entries(&transaction, std::slice::from_ref(entry))?;
        transaction
            .commit()
            .map_err(|error| format!("Failed to commit desktop playback history: {error}"))?;
        self.mark_history_changed()?;
        Ok(())
    }

    pub fn append_history_entries(&self, entries: &[Value]) -> Result<(), String> {
        if entries.is_empty() {
            return Ok(());
        }

        let mut connection = self.connection()?;
        let transaction = connection.transaction().map_err(|error| {
            format!("Failed to open the desktop playback history batch transaction: {error}")
        })?;

        upsert_history_entries(&transaction, entries)?;
        transaction
            .commit()
            .map_err(|error| format!("Failed to commit desktop playback history batch: {error}"))?;
        self.mark_history_changed()?;
        Ok(())
    }
}
