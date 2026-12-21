use super::*;

fn player_with_current_state() -> PlaybackManager {
    let mut player = PlaybackManager::new();
    player.active_track = Some(LoadedTrack {
        id: "current".into(),
        path: "existing.wav".into(),
        duration: 60.0,
        sample_rate_hint: None,
        bit_depth: None,
        delete_on_release: false,
        media: SystemMediaMetadata::default(),
    });
    player.current_time = 12.5;
    player.status = PlaybackStatus::Playing;
    player.volume = 0.7;
    player
}
fn request(path: PathBuf) -> LoadTrackRequest {
    LoadTrackRequest {
        track_id: "candidate".into(),
        path: path.to_string_lossy().into(),
        autoplay: false,
        start_time: None,
        duration_hint: None,
        sample_rate: None,
        bit_depth: None,
        volume: Some(0.1),
        delete_on_release: Some(false),
        media: None,
    }
}
fn assert_unchanged(player: &PlaybackManager) {
    assert_eq!(player.active_track.as_ref().unwrap().id, "current");
    assert_eq!(player.status, PlaybackStatus::Playing);
    assert_eq!(player.current_time, 12.5);
    assert_eq!(player.volume, 0.7);
    assert!(player.error.is_none());
}
#[test]
fn missing_file_does_not_mutate_existing_player() {
    let mut player = player_with_current_state();
    let missing =
        std::env::temp_dir().join(format!("ofplayer-missing-{}.wav", uuid::Uuid::new_v4()));
    assert!(player.load_track(request(missing)).is_err());
    assert_unchanged(&player);
}
#[test]
fn corrupt_decoder_input_does_not_mutate_existing_player_or_open_output() {
    let temp = std::env::temp_dir().canonicalize().unwrap();
    let root = temp.join(format!("ofplayer-decoder-test-{}", uuid::Uuid::new_v4()));
    std::fs::create_dir(&root).unwrap();
    let file = root.join("corrupt.mp3");
    std::fs::write(&file, b"not an encoded audio file").unwrap();
    let mut player = player_with_current_state();
    let result = player.load_track(request(file));
    assert_eq!(root.canonicalize().unwrap().parent(), Some(temp.as_path()));
    std::fs::remove_dir_all(&root).unwrap();
    assert!(result.is_err());
    assert_unchanged(&player);
    assert!(player.output_stream.is_none());
}

#[test]
fn installed_source_advances_revision_even_at_identical_paused_position() {
    let mut player = PlaybackManager::new();
    player.status = PlaybackStatus::Paused;
    let mut revision = player.playback_revision;
    // No mock load branch, decoder, output device, host or credential store:
    // exercise the production source-install boundary used by load_track.
    for id in ["first", "second", "second"] {
        player.install_loaded_track(
            LoadedTrack {
                id: id.into(),
                path: PathBuf::from("unused.wav"),
                duration: 60.0,
                sample_rate_hint: Some(48_000),
                bit_depth: Some(16),
                delete_on_release: false,
                media: SystemMediaMetadata::default(),
            },
            0.0,
        );
        player.set_runtime_position(0.0, false);
        assert!(
            player.playback_revision > revision,
            "a new source, including a reload, must invalidate old progress"
        );
        revision = player.playback_revision;
        assert_eq!(player.active_track.as_ref().unwrap().id, id);
        assert_eq!(player.status, PlaybackStatus::Paused);
        assert_eq!(player.current_time, 0.0);
        player.set_runtime_position(0.0, false);
        assert_eq!(
            player.playback_revision, revision,
            "an unchanged position/status must not manufacture another generation"
        );
    }
}

#[test]
fn decoder_failure_wins_over_natural_end_without_an_audio_device() {
    struct FailingSource {
        remaining: usize,
        error: Arc<Mutex<Option<String>>>,
    }
    impl Iterator for FailingSource {
        type Item = f32;
        fn next(&mut self) -> Option<Self::Item> {
            if self.remaining > 0 {
                self.remaining -= 1;
                Some(0.0)
            } else {
                *self.error.lock().unwrap() = Some("truncated DSD frame".into());
                None
            }
        }
    }
    impl Source for FailingSource {
        fn current_span_len(&self) -> Option<usize> {
            None
        }
        fn channels(&self) -> u16 {
            1
        }
        fn sample_rate(&self) -> u32 {
            1_000
        }
        fn total_duration(&self) -> Option<Duration> {
            Some(Duration::from_millis(2))
        }
    }
    let failure = Arc::new(Mutex::new(None));
    let (sink, mut output) = Sink::new();
    sink.append(FailingSource {
        remaining: 2,
        error: failure.clone(),
    });
    let mut playback = PlaybackManager::new();
    playback.active_track = Some(LoadedTrack {
        id: "damaged-dsf".into(),
        path: PathBuf::from("synthetic.dsf"),
        duration: 1.0,
        sample_rate_hint: Some(2_822_400),
        bit_depth: Some(1),
        delete_on_release: false,
        media: SystemMediaMetadata::default(),
    });
    playback.sink = Some(sink);
    playback.source_decode_error = Some(failure);
    playback.status = PlaybackStatus::Playing;
    playback.current_time = 1.0;
    playback.playback_anchor_time = 1.0;
    playback.playback_anchor_started_at = Some(Instant::now());

    for _ in 0..100 {
        let _ = output.next();
        if playback.sink.as_ref().unwrap().empty() {
            break;
        }
    }
    assert!(playback.sink.as_ref().unwrap().empty());

    let snapshot = playback.snapshot();
    assert_eq!(snapshot.status, PlaybackStatus::Paused);
    assert!(snapshot.error.unwrap().contains("truncated DSD frame"));
    assert_eq!(snapshot.ended_counter, 0);
    assert_eq!(snapshot.ended_track_id, None);
    assert_eq!(playback.snapshot().ended_counter, 0);
}

#[test]
fn drained_unknown_duration_preserves_observed_position_and_ends_once() {
    let (sink, mut output) = Sink::new();
    sink.append(rodio::buffer::SamplesBuffer::new(1, 1_000, vec![0.0; 20]));
    let mut playback = PlaybackManager::new();
    playback.active_track = Some(LoadedTrack {
        id: "unknown-duration".into(),
        path: PathBuf::from("synthetic.wav"),
        duration: 0.0,
        sample_rate_hint: None,
        bit_depth: None,
        delete_on_release: false,
        media: SystemMediaMetadata::default(),
    });
    playback.sink = Some(sink);
    playback.set_runtime_position(2.5, true);
    assert_eq!(playback.snapshot().ended_counter, 0);
    for _ in 0..100 {
        let _ = output.next();
        if playback.sink.as_ref().unwrap().empty() {
            break;
        }
    }
    assert!(playback.sink.as_ref().unwrap().empty());
    let first = playback.snapshot();
    assert_eq!(first.ended_counter, 1);
    let snapshot = playback.snapshot();
    assert_eq!(snapshot.status, PlaybackStatus::Paused);
    assert!(snapshot.current_time >= 2.5);
    assert_eq!(snapshot.ended_counter, 1);
    assert_eq!(snapshot.ended_track_id.as_deref(), Some("unknown-duration"));
}

#[test]
fn metadata_duration_does_not_end_while_sink_still_has_samples() {
    let (sink, mut output) = Sink::new();
    sink.append(rodio::buffer::SamplesBuffer::new(1, 1_000, vec![0.0; 20]));
    let mut playback = PlaybackManager::new();
    playback.active_track = Some(LoadedTrack {
        id: "padded-container".into(),
        path: PathBuf::from("synthetic.wav"),
        duration: 0.01,
        sample_rate_hint: None,
        bit_depth: None,
        delete_on_release: false,
        media: SystemMediaMetadata::default(),
    });
    playback.sink = Some(sink);
    playback.set_runtime_position(0.02, true);
    let before_drain = playback.snapshot();
    assert_eq!(before_drain.status, PlaybackStatus::Playing);
    assert_eq!(before_drain.ended_counter, 0);
    assert!(!playback.track_has_completed());

    for _ in 0..100 {
        let _ = output.next();
        if playback.sink.as_ref().unwrap().empty() {
            break;
        }
    }
    assert!(playback.sink.as_ref().unwrap().empty());
    let after_drain = playback.snapshot();
    assert_eq!(after_drain.status, PlaybackStatus::Paused);
    assert_eq!(after_drain.ended_counter, 1);
}

#[test]
fn video_suspend_preserves_loaded_music_position() {
    let mut player = PlaybackManager::new();
    player.inject_test_playback(
        Some("current".into()),
        37.25,
        180.0,
        PlaybackStatus::Playing,
    );
    let state = player.suspend_output().unwrap();
    assert_eq!(state.active_track_id.as_deref(), Some("current"));
    assert_eq!(state.current_time, 37.25);
    assert_eq!(state.status, PlaybackStatus::Paused);
}
