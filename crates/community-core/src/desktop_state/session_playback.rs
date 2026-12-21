impl DesktopStateStore {
    pub fn load_session_snapshot(&self) -> Result<SessionStateSnapshot, String> {
        let connection = self.connection()?;
        let mut session=load_session_snapshot_from_connection(&connection)?;
        let available: HashSet<_>=load_all_catalog_track_ids(&connection)?.into_iter().collect();
        session.queue_track_ids.retain(|id|available.contains(id));
        if session.current_track_id.as_ref().is_some_and(|id|!available.contains(id)) {
            session.current_track_id=None; reset_session_playback_state(&mut session);
        }
        Ok(session)
    }

    pub fn update_session_playback_state(
        &self,
        playback: &PlaybackSnapshot,
    ) -> Result<SessionStateSnapshot, String> {
        let connection = self.connection()?;
        let mut session = load_session_snapshot_from_connection(&connection)?;
        let Some(active_track_id) = playback.active_track_id.as_ref() else {
            return Ok(session);
        };

        if !session
            .queue_track_ids
            .iter()
            .any(|queued_track_id| queued_track_id == active_track_id)
        {
            return Ok(session);
        }

        session.current_track_id = Some(active_track_id.clone());
        apply_session_playback_state(
            &mut session,
            playback_status_key(playback.status),
            playback.current_time,
            playback.duration,
        );
        touch_session_snapshot(&mut session);
        save_session_snapshot_to_connection(&connection, &mut session)?;
        self.mark_session_changed()?;
        Ok(session)
    }

    pub fn sync_session_with_catalog(&self) -> Result<SessionStateSnapshot, String> {
        let connection = self.connection()?;
        let mut session = load_session_snapshot_from_connection(&connection)?;
        let available_track_ids = load_all_catalog_track_ids(&connection)?;
        let next_queue_track_ids = if session.queue_initialized && session.queue_track_ids.is_empty() {
            Vec::new()
        } else { build_queue_from_catalog(&session.queue_track_ids, &available_track_ids) };
        let next_current_track_id = if session.current_track_id.as_ref().is_some_and(|track_id| {
            next_queue_track_ids
                .iter()
                .any(|queued_track_id| queued_track_id == track_id)
        }) {
            session.current_track_id.clone()
        } else {
            next_queue_track_ids.first().cloned()
        };

        if session.queue_track_ids != next_queue_track_ids
            || session.current_track_id != next_current_track_id
        {
            let current_track_changed = session.current_track_id != next_current_track_id;
            session.queue_track_ids = next_queue_track_ids;
            session.current_track_id = next_current_track_id;
            if current_track_changed {
                reset_session_playback_state(&mut session);
            }
            touch_session_snapshot(&mut session);
            save_session_snapshot_to_connection(&connection, &mut session)?;
            self.mark_session_changed()?;
        }

        Ok(session)
    }

    pub fn set_session_queue(&self, track_ids: &[String]) -> Result<SessionStateSnapshot, String> {
        let connection = self.connection()?;
        let mut session = load_session_snapshot_from_connection(&connection)?;
        let available_track_id_set = load_all_catalog_track_ids(&connection)?
            .into_iter()
            .collect::<HashSet<_>>();
        let next_queue_track_ids =
            normalize_session_queue_track_ids(track_ids, &available_track_id_set);
        let next_current_track_id = match session.current_track_id.as_ref() {
            Some(track_id)
                if next_queue_track_ids
                    .iter()
                    .any(|queued_track_id| queued_track_id == track_id) =>
            {
                Some(track_id.clone())
            }
            _ => None,
        };

        if !session.queue_initialized || session.queue_track_ids != next_queue_track_ids
            || session.current_track_id != next_current_track_id
        {
            let current_track_changed = session.current_track_id != next_current_track_id;
            session.queue_initialized = true;
            session.queue_track_ids = next_queue_track_ids;
            session.current_track_id = next_current_track_id;
            if current_track_changed {
                reset_session_playback_state(&mut session);
            }
            touch_session_snapshot(&mut session);
            save_session_snapshot_to_connection(&connection, &mut session)?;
            self.mark_session_changed()?;
        }

        Ok(session)
    }

    pub fn select_session_track(
        &self,
        track_id: &str,
        queue_track_ids: Option<&[String]>,
    ) -> Result<SessionStateSnapshot, String> {
        self.prepare_session_track(track_id, queue_track_ids, true)
    }

    /// Validate the candidate without changing the saved queue or current track.
    /// Native playback commits it only after the source has loaded successfully.
    pub fn preview_session_track(
        &self,
        track_id: &str,
        queue_track_ids: Option<&[String]>,
    ) -> Result<SessionStateSnapshot, String> {
        self.prepare_session_track(track_id, queue_track_ids, false)
    }

    fn prepare_session_track(
        &self,
        track_id: &str,
        queue_track_ids: Option<&[String]>,
        persist: bool,
    ) -> Result<SessionStateSnapshot, String> {
        let connection = self.connection()?;
        let mut session = load_session_snapshot_from_connection(&connection)?;
        let available_track_id_set = load_all_catalog_track_ids(&connection)?
            .into_iter()
            .collect::<HashSet<_>>();

        if !available_track_id_set.contains(track_id) {
            return Err(String::from(
                "Selected track was not found in the desktop catalog.",
            ));
        }

        let next_queue_track_ids = if let Some(queue_track_ids) = queue_track_ids {
            let normalized_queue_track_ids =
                normalize_session_queue_track_ids(queue_track_ids, &available_track_id_set);

            if !normalized_queue_track_ids
                .iter()
                .any(|queued_track_id| queued_track_id == track_id)
            {
                return Err(String::from(
                    "Selected track is not available in the supplied playback queue.",
                ));
            }

            normalized_queue_track_ids
        } else {
            if !session
                .queue_track_ids
                .iter()
                .any(|queued_track_id| queued_track_id == track_id)
            {
                return Err(String::from(
                    "Selected track is not available in the current playback queue.",
                ));
            }

            session.queue_track_ids.clone()
        };
        let next_current_track_id = Some(String::from(track_id));

        if session.queue_track_ids != next_queue_track_ids
            || session.current_track_id != next_current_track_id
        {
            let current_track_changed = session.current_track_id != next_current_track_id;
            session.queue_track_ids = next_queue_track_ids;
            session.current_track_id = next_current_track_id;
            if current_track_changed {
                reset_session_playback_state(&mut session);
            }
            if persist {
                touch_session_snapshot(&mut session);
                save_session_snapshot_to_connection(&connection, &mut session)?;
                self.mark_session_changed()?;
            }
        }

        Ok(session)
    }

    pub fn advance_session_to_next_track(&self) -> Result<Option<SessionStateSnapshot>, String> {
        let connection = self.connection()?;
        let mut session = load_session_snapshot_from_connection(&connection)?;
        let Some(next_track_id) = resolve_adjacent_session_track_id(&session, 1) else {
            return Ok(None);
        };

        if session.current_track_id.as_deref() != Some(next_track_id.as_str()) {
            session.current_track_id = Some(next_track_id);
            reset_session_playback_state(&mut session);
            touch_session_snapshot(&mut session);
            save_session_snapshot_to_connection(&connection, &mut session)?;
            self.mark_session_changed()?;
        }

        Ok(Some(session))
    }

    pub fn advance_session_to_previous_track(
        &self,
    ) -> Result<Option<SessionStateSnapshot>, String> {
        let connection = self.connection()?;
        let mut session = load_session_snapshot_from_connection(&connection)?;
        let Some(previous_track_id) = resolve_adjacent_session_track_id(&session, -1) else {
            return Ok(None);
        };

        if session.current_track_id.as_deref() != Some(previous_track_id.as_str()) {
            session.current_track_id = Some(previous_track_id);
            reset_session_playback_state(&mut session);
            touch_session_snapshot(&mut session);
            save_session_snapshot_to_connection(&connection, &mut session)?;
            self.mark_session_changed()?;
        }

        Ok(Some(session))
    }

    pub fn remove_track_from_session_queue(
        &self,
        track_id: &str,
    ) -> Result<SessionStateSnapshot, String> {
        let connection = self.connection()?;
        let mut session = load_session_snapshot_from_connection(&connection)?;
        let next_queue_track_ids = session
            .queue_track_ids
            .iter()
            .filter(|queued_track_id| queued_track_id.as_str() != track_id)
            .cloned()
            .collect::<Vec<_>>();
        let next_current_track_id = match session.current_track_id.as_deref() {
            Some(current_track_id)
                if current_track_id != track_id
                    && next_queue_track_ids
                        .iter()
                        .any(|queued_track_id| queued_track_id == current_track_id) =>
            {
                Some(String::from(current_track_id))
            }
            _ => next_queue_track_ids.first().cloned(),
        };

        if session.queue_track_ids != next_queue_track_ids
            || session.current_track_id != next_current_track_id
        {
            let current_track_changed = session.current_track_id != next_current_track_id;
            session.queue_track_ids = next_queue_track_ids;
            session.current_track_id = next_current_track_id;
            if current_track_changed {
                reset_session_playback_state(&mut session);
            }
            touch_session_snapshot(&mut session);
            save_session_snapshot_to_connection(&connection, &mut session)?;
            self.mark_session_changed()?;
        }

        Ok(session)
    }
}
