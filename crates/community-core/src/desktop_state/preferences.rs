impl DesktopStateStore {
    pub fn load_preferences(&self) -> Result<Option<Value>, String> {
        self.load_json(PREFERENCES_STATE_KEY)
    }

    pub fn save_preferences(&self, value: &Value) -> Result<(), String> {
        self.save_json(PREFERENCES_STATE_KEY, value)?;
        self.mark_preferences_changed()
    }

    /// Hub 激活模式（H1）：只读写持久值，不启动服务、不改变网络或配对状态。
    pub fn load_session(&self) -> Result<Option<Value>, String> {
        self.load_json(SESSION_STATE_KEY)
    }

    #[cfg(test)]
    pub fn save_session(&self, value: &Value) -> Result<(), String> {
        let connection = self.connection()?;
        crate::session_ops::save_session_value_to_connection(&connection, &mut value.clone())?;
        self.mark_session_changed()
    }

    pub fn load_external_library_connections(&self) -> Result<Vec<Value>, String> {
        Ok(self
            .load_json(EXTERNAL_LIBRARY_CONNECTIONS_STATE_KEY)?
            .and_then(|value| value.as_array().cloned())
            .unwrap_or_default())
    }

    pub fn put_external_library_connection(&self, value: &Value) -> Result<Value, String> {
        let connection_id = required_text_field(value, "id", "external library connection")?;
        let mut database = self.connection()?;
        let transaction = database.transaction().map_err(|error| error.to_string())?;
        let mut connections = load_json_from_connection(&transaction, EXTERNAL_LIBRARY_CONNECTIONS_STATE_KEY)?
            .and_then(|value| value.as_array().cloned()).unwrap_or_default();
        let mut saved = false;

        for connection in &mut connections {
            if optional_text_field(connection, "id").as_deref() == Some(connection_id.as_str()) {
                *connection = value.clone();
                saved = true;
                break;
            }
        }

        if !saved {
            connections.push(value.clone());
        }

        save_json_to_connection(&transaction, EXTERNAL_LIBRARY_CONNECTIONS_STATE_KEY, &Value::Array(connections))?;
        transaction.commit().map_err(|error| error.to_string())?;
        Ok(value.clone())
    }

    pub fn delete_external_library_connection(&self, connection_id: &str) -> Result<bool, String> {
        let mut connections = self.load_external_library_connections()?;
        let before_len = connections.len();

        connections.retain(|connection| {
            optional_text_field(connection, "id").as_deref() != Some(connection_id)
        });

        let deleted = connections.len() != before_len;

        if deleted {
            self.save_json(
                EXTERNAL_LIBRARY_CONNECTIONS_STATE_KEY,
                &Value::Array(connections),
            )?;
        }

        Ok(deleted)
    }
}
