use super::*;
use serde_json::json;

fn connection() -> Connection {
    let connection = Connection::open_in_memory().unwrap();
    ensure_schema(&connection).unwrap();
    connection
}

fn patch(value: serde_json::Value) -> ConfigPatch {
    serde_json::from_value(value).unwrap()
}

#[test]
fn scraper_config_preserves_and_masks_secrets() {
    let mut connection = connection();
    let initial = patch(
        json!({"proxy":{"mode":"custom","url":"https://user:proxy-fixture@localhost:1234/"},
        "providers":[{"id":"lastfm","apiKey":"key-fixture"},{"id":"spotify","clientId":"id-fixture","clientSecret":"secret-fixture"}]}),
    );
    let view = serde_json::to_value(save_config(&mut connection, initial).unwrap()).unwrap();
    let public = view.to_string();
    assert!(!public.contains("fixture"));
    assert_eq!(view["proxy"]["url"], "https://localhost:1234");
    let spotify = view["providers"]
        .as_array()
        .unwrap()
        .iter()
        .find(|p| p["id"] == "spotify")
        .unwrap();
    assert_eq!(spotify["hasClientId"], true);
    assert_eq!(spotify["hasClientSecret"], true);
    let update = patch(
        json!({"proxy":{"mode":"custom","url":"https://localhost:1234"},
        "providers":[{"id":"lastfm","apiKey":null,"priority":9},{"id":"spotify","enabled":false,"clientSecret":null}]}),
    );
    save_config(&mut connection, update).unwrap();
    let saved = config(&connection).unwrap();
    assert!(saved.provider(ProviderId::Spotify).has_credentials());
    assert!(saved.provider(ProviderId::LastFm).has_credentials());
    assert!(saved
        .proxy
        .url
        .as_deref()
        .is_some_and(|url| url.contains("proxy-fixture")));
    save_config(
        &mut connection,
        patch(json!({"providers":[{"id":"lastfm","clearApiKey":true},
        {"id":"spotify","clientId":""}]})),
    )
    .unwrap();
    let saved = config(&connection).unwrap();
    assert!(!saved.provider(ProviderId::LastFm).has_credentials());
    assert!(!saved.provider(ProviderId::Spotify).has_credentials());
}

#[test]
fn scraper_profiles_support_batch_and_manual_override() {
    let mut connection = connection();
    let mut artist = ArtistProfile {
        artist_key: "artist".into(),
        display_name: "Artist".into(),
        genres: vec!["Rock".into()],
        ..Default::default()
    };
    save_profile(&connection, &artist).unwrap();
    let batch = profiles(&connection, &["artist".into(), "missing".into()]).unwrap();
    assert_eq!(batch.len(), 1);
    assert_eq!(batch["artist"].genres, ["Rock"]);
    artist.is_manual_override = true;
    artist.avatar_path = "manual.jpg".into();
    save_profile(&connection, &artist).unwrap();
    artist.is_manual_override = false;
    artist.avatar_path.clear();
    save_profile(&connection, &artist).unwrap();
    assert_eq!(
        profile(&connection, "artist").unwrap().unwrap().avatar_path,
        "manual.jpg"
    );
    assert_eq!(clear_cache(&mut connection, true).unwrap(), (0, 0));
    assert!(delete_profile(&connection, "artist").unwrap());
    assert!(profile(&connection, "artist").unwrap().is_none());
}

#[test]
fn scraper_cache_expires_hits_and_misses() {
    let mut connection = connection();
    save_cache(&connection, "hit", "album", &vec!["cover"], true, 5, 10).unwrap();
    save_cache(
        &connection,
        "miss",
        "album",
        &Vec::<String>::new(),
        false,
        5,
        7,
    )
    .unwrap();
    assert_eq!(
        cache::<Vec<String>>(&connection, "hit", 9)
            .unwrap()
            .unwrap(),
        ["cover"]
    );
    assert!(cache::<Vec<String>>(&connection, "hit", 10)
        .unwrap()
        .is_none());
    assert!(cache::<Vec<String>>(&connection, "miss", 6)
        .unwrap()
        .unwrap()
        .is_empty());
    assert!(cache::<Vec<String>>(&connection, "miss", 7)
        .unwrap()
        .is_none());
    assert_eq!(clear_cache(&mut connection, false).unwrap(), (2, 0));
}
