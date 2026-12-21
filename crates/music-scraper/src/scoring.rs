use crate::*;
use icu_normalizer::properties::CanonicalCombiningClassMap;
use icu_normalizer::DecomposingNormalizer;

pub fn normalize(value: &str) -> String {
    let folded = value.to_lowercase();
    let mut content = folded.as_str();
    while content.ends_with([')', ']']) {
        let delimiter = if content.ends_with(')') { '(' } else { '[' };
        let Some((prefix, suffix)) = content.rsplit_once(delimiter) else {
            break;
        };
        if !["feat", "ft.", "featuring", "remaster", "live"]
            .iter()
            .any(|noise| suffix.trim().starts_with(noise))
        {
            break;
        }
        content = prefix.trim_end();
    }
    let marks = CanonicalCombiningClassMap::new();
    DecomposingNormalizer::new_nfd()
        .normalize_iter(content.chars())
        .filter(|&ch| marks.get_u8(ch) == 0 && ch.is_alphanumeric())
        .collect()
}

pub fn similarity(actual: &str, expected: &str) -> u16 {
    let actual = normalize(actual);
    let expected = normalize(expected);
    if expected.is_empty() || actual.is_empty() {
        return 0;
    }
    if actual == expected {
        return 100;
    }
    if expected.chars().count().min(actual.chars().count()) >= 4
        && (actual.contains(&expected) || expected.contains(&actual))
    {
        return 65;
    }
    0
}

pub fn duration_bonus(actual: Option<u64>, expected: Option<u64>) -> i16 {
    match actual.zip(expected).map(|(a, b)| a.abs_diff(b)) {
        Some(0..=2_000) => 12,
        Some(2_001..=5_000) => 5,
        Some(5_001..=12_000) | None => 0,
        _ => -30,
    }
}

pub(crate) fn artist_score(candidate: &ArtistCandidate, query: &ArtistQuery) -> u16 {
    if query
        .mbid_hint
        .as_deref()
        .is_some_and(|id| id.eq_ignore_ascii_case(&candidate.mbid))
    {
        return 120;
    }
    similarity(&candidate.name, &query.name)
}

pub(crate) fn album_score(candidate: &AlbumCandidate, query: &AlbumQuery) -> u16 {
    if query.mbid_hint.as_deref().is_some_and(|id| {
        id.eq_ignore_ascii_case(&candidate.mbid)
            || id.eq_ignore_ascii_case(&candidate.release_group_mbid)
    }) {
        return 120;
    }
    similarity(&candidate.album, &query.album).min(similarity(&candidate.artist, &query.artist))
        + if candidate.year.is_some() && candidate.year == query.year_hint {
            8
        } else {
            0
        }
}

pub(crate) fn track_score(candidate: &TrackCandidate, query: &TrackQuery) -> u16 {
    if let Some(expected) = query
        .isrc
        .as_deref()
        .map(str::trim)
        .filter(|id| !id.is_empty())
    {
        if !candidate.isrc.is_empty() {
            return if expected.eq_ignore_ascii_case(&candidate.isrc) {
                125
            } else {
                0
            };
        }
    }
    song_score(
        (
            &candidate.title,
            &candidate.artist,
            &candidate.album,
            candidate.duration_ms,
        ),
        &query.title,
        &query.artist,
        query.album.as_deref(),
        query.duration_ms,
    )
}

pub(crate) fn lyrics_score(candidate: &LyricsCandidate, query: &LyricsQuery) -> u16 {
    song_score(
        (
            &candidate.title,
            &candidate.artist,
            &candidate.album,
            candidate.duration_ms,
        ),
        &query.title,
        &query.artist,
        query.album.as_deref(),
        query.duration_ms,
    ) + if candidate.synced_lyrics.is_empty() {
        0
    } else {
        3
    }
}

fn song_score(
    candidate: (&str, &str, &str, Option<u64>),
    expected_title: &str,
    expected_artist: &str,
    expected_album: Option<&str>,
    expected_duration: Option<u64>,
) -> u16 {
    let (title, artist, album, duration) = candidate;
    let mut score =
        similarity(title, expected_title).min(similarity(artist, expected_artist)) as i16;
    if let Some(expected) = expected_album.filter(|value| !value.trim().is_empty()) {
        if !album.is_empty() {
            score += if similarity(album, expected) == 100 {
                8
            } else {
                -15
            };
        }
    }
    (score + duration_bonus(duration, expected_duration)).max(0) as u16
}

pub(crate) fn rank<T: Candidate>(items: &mut [T], config: &ScraperConfig) {
    let priorities: std::collections::BTreeMap<_, _> = PROVIDERS
        .iter()
        .map(|item| (item.id, config.provider(item.id).priority))
        .collect();
    items.sort_by_key(|item| {
        (
            std::cmp::Reverse(item.source().confidence),
            priorities[&item.source().provider],
        )
    });
}

trait Populated {
    fn populated(&self) -> bool;
}

impl Populated for String {
    fn populated(&self) -> bool {
        !self.trim().is_empty()
    }
}
impl<T> Populated for Vec<T> {
    fn populated(&self) -> bool {
        !self.is_empty()
    }
}
impl<T> Populated for Option<T> {
    fn populated(&self) -> bool {
        self.is_some()
    }
}

macro_rules! merge {
    ($name:ident, $ty:ty, $($field:ident => $key:literal),+) => {
        pub fn $name(candidates: &[$ty]) -> Option<$ty> {
            let mut ranked: Vec<_> = candidates.iter().filter(|item| item.source.confidence >= 85).collect();
            ranked.sort_by_key(|item| std::cmp::Reverse(item.source.confidence));
            let mut merged = (*ranked.first()?).clone();
            $(
                if let Some(item) = ranked.iter().find(|item| item.$field.populated()) {
                    merged.$field = item.$field.clone();
                    merged.source.field_sources.insert($key.into(), item.source.attribution($key));
                }
            )+
            Some(merged)
        }
    }
}

merge!(merge_artist, ArtistCandidate, name => "name", avatar_url => "avatarUrl", banner_url => "bannerUrl",
    bio => "bio", genres => "genres", country => "country", mbid => "mbid", wikidata_id => "wikidataId",
    url_relations => "urlRelations");
merge!(merge_album, AlbumCandidate, album => "album", artist => "artist", year => "year", cover_url => "coverUrl",
    description => "description", genres => "genres", styles => "styles", label => "label", mbid => "mbid",
    release_group_mbid => "releaseGroupMbid");
merge!(merge_track, TrackCandidate, title => "title", artist => "artist", album => "album", album_artist => "albumArtist",
    duration_ms => "durationMs", track_number => "trackNumber", disc_number => "discNumber", year => "year",
    isrc => "isrc", genres => "genres", cover_url => "coverUrl", mbid => "mbid");

pub fn merge_lyrics(candidates: &[LyricsCandidate]) -> Option<LyricsCandidate> {
    // Keep plain and timed lines from one recording. Never blend instrumental and vocal versions.
    candidates
        .iter()
        .filter(|item| {
            item.source.confidence >= 85
                && (item.instrumental
                    || item.synced_lyrics.populated()
                    || item.plain_lyrics.populated())
        })
        .max_by_key(|item| (item.source.confidence, item.synced_lyrics.populated()))
        .cloned()
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn normalizes_credits_and_accents_without_discarding_cjk() {
        assert_eq!(
            normalize("Beyoncé – Déjà Vu (feat. Jay-Z) [Live]"),
            "beyoncedejavu"
        );
        assert_eq!(normalize("宇多田 ヒカル"), "宇多田ヒカル");
        assert!(duration_bonus(Some(100), Some(900)) > duration_bonus(Some(100), Some(20_000)));
    }

    #[test]
    fn merge_uses_highest_matching_confidence_for_each_field() {
        let candidates = [
            ArtistCandidate {
                name: "Artist".into(),
                source: CandidateSource {
                    confidence: 100,
                    ..Default::default()
                },
                ..Default::default()
            },
            ArtistCandidate {
                avatar_url: "portrait".into(),
                source: CandidateSource {
                    provider: ProviderId::Wikimedia,
                    confidence: 95,
                    ..Default::default()
                },
                ..Default::default()
            },
            ArtistCandidate {
                bio: "Wrong artist".into(),
                source: CandidateSource {
                    confidence: 65,
                    ..Default::default()
                },
                ..Default::default()
            },
        ];
        let merged = merge_artist(&candidates).unwrap();
        assert_eq!(merged.avatar_url, "portrait");
        assert_eq!(
            merged.source.attribution("avatarUrl").provider,
            ProviderId::Wikimedia
        );
        assert!(merged.bio.is_empty());
        assert_eq!(candidates.len(), 3);
    }
}
