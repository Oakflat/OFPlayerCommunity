use crate::{
    providers::{
        self, cover_art, deezer, discogs, fanart, itunes, lastfm, lrclib, mbid, musicbrainz,
        spotify, theaudiodb, wikimedia,
    },
    scoring::*,
    *,
};
use futures_util::{future::join_all, FutureExt};
use std::future::Future;

pub struct MusicScraper {
    config: ScraperConfig,
    http: ScraperHttp,
    spotify: spotify::Spotify,
}

impl MusicScraper {
    pub fn new(config: ScraperConfig) -> Result<Self, String> {
        let http = ScraperHttp::new(&config.proxy)?;
        Ok(Self {
            config,
            http,
            spotify: spotify::Spotify::default(),
        })
    }

    pub fn set_config(&mut self, config: ScraperConfig) -> Result<(), String> {
        if self.config.proxy != config.proxy {
            self.http = self.http.reconfigure(&config.proxy)?;
        }
        let previous = self.config.provider(ProviderId::Spotify);
        let updated = config.provider(ProviderId::Spotify);
        if previous.client_id != updated.client_id
            || previous.client_secret != updated.client_secret
            || !updated.enabled
        {
            self.spotify = spotify::Spotify::default();
        }
        self.config = config;
        Ok(())
    }

    pub fn http(&self) -> &ScraperHttp {
        &self.http
    }

    pub async fn scrape_artist(&self, query: &ArtistQuery) -> ScrapeBundle<ArtistCandidate> {
        use ProviderId::*;
        let locale = self.locale(query.language.as_deref());
        let http = &self.http;
        let enrichment = async {
            let brainz = self
                .run(MusicBrainz, |_| musicbrainz::artist(http, query))
                .await;
            let hinted = query
                .mbid_hint
                .as_deref()
                .and_then(mbid)
                .map(|id| ArtistCandidate {
                    name: query.name.clone(),
                    mbid: id.into(),
                    ..Default::default()
                });
            let mut matches: Vec<_> = brainz
                .0
                .iter()
                .filter(|item| artist_score(item, query) >= 100)
                .collect();
            matches.sort_by_key(|item| std::cmp::Reverse(item.source.confidence));
            let reference = matches
                .first()
                .copied()
                .filter(|first| {
                    matches.get(1).is_none_or(|second| {
                        first.source.confidence > second.source.confidence
                            || artist_score(first, query) > artist_score(second, query)
                    })
                })
                .or(hinted.as_ref());
            let wiki = self.run(Wikimedia, |_| {
                wikimedia::artist(http, query, reference, locale)
            });
            let fanart =
                self.run_with_reference(FanartTv, reference, |key, reference| async move {
                    fanart::artist(http, &key, reference).await
                });
            let (wiki, fanart) = futures_util::join!(wiki, fanart);
            vec![brainz, wiki, fanart]
        };
        let independent = join_all([
            self.run(ITunes, |_| itunes::artist(http, query, locale))
                .boxed(),
            self.run(Deezer, |_| deezer::artist(http, query)).boxed(),
            self.run(TheAudioDb, |cfg| async move {
                theaudiodb::artist(http, api_key(&cfg), query, locale).await
            })
            .boxed(),
            self.run(Discogs, |cfg| async move {
                discogs::artist(http, api_key(&cfg), query).await
            })
            .boxed(),
            self.run(LastFm, |cfg| async move {
                lastfm::artist(http, api_key(&cfg), query, locale).await
            })
            .boxed(),
            self.run(Spotify, |cfg| async move {
                self.spotify.artist(http, &cfg, query).await
            })
            .boxed(),
        ]);
        let (enrichment, independent) = futures_util::join!(enrichment, independent);
        self.finish(
            enrichment.into_iter().chain(independent),
            |item| {
                let matched = artist_score(item, query);
                if matched >= 100 {
                    matched.max(item.source.confidence)
                } else {
                    matched
                }
            },
            merge_artist,
        )
    }

    pub async fn scrape_album(&self, query: &AlbumQuery) -> ScrapeBundle<AlbumCandidate> {
        use ProviderId::*;
        let locale = self.locale(query.language.as_deref());
        let http = &self.http;
        let enrichment = async {
            let brainz = self
                .run(MusicBrainz, |_| musicbrainz::album(http, query))
                .await;
            let hinted = query
                .mbid_hint
                .as_deref()
                .and_then(mbid)
                .map(|id| AlbumCandidate {
                    album: query.album.clone(),
                    artist: query.artist.clone(),
                    mbid: id.into(),
                    release_group_mbid: id.into(),
                    ..Default::default()
                });
            let reference = brainz
                .0
                .iter()
                .filter(|item| album_score(item, query) >= 100)
                .max_by_key(|item| {
                    (
                        album_score(item, query),
                        !item.release_group_mbid.is_empty(),
                    )
                })
                .or(hinted.as_ref());
            let cover = self.run_with_reference(CoverArtArchive, reference, |_, reference| {
                cover_art::album(http, reference)
            });
            let fanart_reference =
                reference.filter(|item| mbid(&item.release_group_mbid).is_some());
            let fanart =
                self.run_with_reference(FanartTv, fanart_reference, |key, reference| async move {
                    fanart::album(http, &key, reference).await
                });
            let (cover, fanart) = futures_util::join!(cover, fanart);
            vec![brainz, cover, fanart]
        };
        let independent = join_all([
            self.run(ITunes, |_| itunes::album(http, query, locale))
                .boxed(),
            self.run(Deezer, |_| deezer::album(http, query)).boxed(),
            self.run(TheAudioDb, |cfg| async move {
                theaudiodb::album(http, api_key(&cfg), query, locale).await
            })
            .boxed(),
            self.run(Discogs, |cfg| async move {
                discogs::album(http, api_key(&cfg), query).await
            })
            .boxed(),
            self.run(LastFm, |cfg| async move {
                lastfm::album(http, api_key(&cfg), query, locale).await
            })
            .boxed(),
            self.run(Spotify, |cfg| async move {
                self.spotify.album(http, &cfg, query).await
            })
            .boxed(),
        ]);
        let (enrichment, independent) = futures_util::join!(enrichment, independent);
        self.finish(
            enrichment.into_iter().chain(independent),
            |item| album_score(item, query),
            merge_album,
        )
    }

    pub async fn scrape_track(&self, query: &TrackQuery) -> ScrapeBundle<TrackCandidate> {
        use ProviderId::*;
        let locale = self.locale(query.language.as_deref());
        let http = &self.http;
        let enrichment = async {
            let (mut tracks, outcome) = self
                .run(MusicBrainz, |_| musicbrainz::track(http, query))
                .await;
            let reference = tracks
                .iter_mut()
                .filter(|track| {
                    track_score(track, query) >= 90
                        && (mbid(&track.release_mbid).is_some()
                            || mbid(&track.release_group_mbid).is_some())
                        && query.album.as_deref().is_none_or(|album| {
                            album.trim().is_empty() || similarity(&track.album, album) == 100
                        })
                })
                .max_by_key(|track| track_score(track, query));
            let release = reference.as_ref().map(|track| AlbumCandidate {
                album: track.album.clone(),
                artist: track.artist.clone(),
                mbid: track.release_mbid.clone(),
                release_group_mbid: track.release_group_mbid.clone(),
                ..Default::default()
            });
            let (covers, cover_outcome) = self
                .run_with_reference(CoverArtArchive, release.as_ref(), |_, release| {
                    cover_art::album(http, release)
                })
                .await;
            if let (Some(track), Some(cover)) = (reference, covers.into_iter().next()) {
                track
                    .source
                    .field_sources
                    .insert("coverUrl".into(), cover.source.attribution("coverUrl"));
                track.cover_url = cover.cover_url;
            }
            [(tracks, outcome), (Vec::new(), cover_outcome)]
        };
        let independent = join_all([
            self.run(ITunes, |_| itunes::track(http, query, locale))
                .boxed(),
            self.run(Deezer, |_| deezer::track(http, query)).boxed(),
            self.run(LastFm, |cfg| async move {
                lastfm::track(http, api_key(&cfg), query).await
            })
            .boxed(),
            self.run(Spotify, |cfg| async move {
                self.spotify.track(http, &cfg, query).await
            })
            .boxed(),
        ]);
        let (enrichment, independent) = futures_util::join!(enrichment, independent);
        self.finish(
            enrichment.into_iter().chain(independent),
            |item| track_score(item, query),
            merge_track,
        )
    }

    pub async fn scrape_lyrics(&self, query: &LyricsQuery) -> ScrapeBundle<LyricsCandidate> {
        let result = self
            .run(ProviderId::Lrclib, |_| lrclib::lyrics(&self.http, query))
            .await;
        self.finish([result], |item| lyrics_score(item, query), merge_lyrics)
    }

    fn locale<'a>(&'a self, value: Option<&'a str>) -> &'a str {
        value
            .filter(|lang| !lang.trim().is_empty())
            .unwrap_or(&self.config.preferred_language)
    }

    async fn run<T, F>(&self, id: ProviderId, fetch: impl FnOnce(ProviderConfig) -> F) -> Channel<T>
    where
        F: Future<Output = providers::Result<Vec<T>>>,
    {
        let provider = self.config.provider(id);
        if !self.config.enabled || !provider.enabled {
            return outcome(id, ProviderStatus::Disabled);
        }
        if !provider.has_credentials() {
            return outcome(id, ProviderStatus::MissingCredentials);
        }
        match fetch(provider).await {
            Ok(items) => {
                let status = if items.is_empty() {
                    ProviderStatus::Miss
                } else {
                    ProviderStatus::Hit
                };
                let count = items.len();
                (
                    items,
                    ProviderOutcome {
                        provider: id,
                        status,
                        candidate_count: count,
                        error: None,
                    },
                )
            }
            Err(error) => (
                Vec::new(),
                ProviderOutcome {
                    provider: id,
                    status: ProviderStatus::Error,
                    candidate_count: 0,
                    error: Some(error.to_string()),
                },
            ),
        }
    }

    async fn run_with_reference<'a, T, R, F>(
        &self,
        id: ProviderId,
        reference: Option<&'a R>,
        fetch: impl FnOnce(String, &'a R) -> F,
    ) -> Channel<T>
    where
        F: Future<Output = providers::Result<Vec<T>>>,
    {
        let provider = self.config.provider(id);
        if self.config.enabled && provider.enabled && provider.has_credentials() {
            if let Some(reference) = reference {
                return self
                    .run(id, |config| {
                        fetch(config.api_key.unwrap_or_default(), reference)
                    })
                    .await;
            }
            return outcome(id, ProviderStatus::MissingIdentifier);
        }
        if !self.config.enabled || !provider.enabled {
            outcome(id, ProviderStatus::Disabled)
        } else {
            outcome(id, ProviderStatus::MissingCredentials)
        }
    }

    fn finish<T: Candidate>(
        &self,
        results: impl IntoIterator<Item = Channel<T>>,
        score: impl Fn(&T) -> u16,
        merge: impl Fn(&[T]) -> Option<T>,
    ) -> ScrapeBundle<T> {
        let (groups, mut outcomes): (Vec<_>, Vec<_>) = results.into_iter().unzip();
        let mut candidates: Vec<_> = groups.into_iter().flatten().collect();
        for item in &mut candidates {
            item.source_mut().confidence = score(item);
        }
        rank(&mut candidates, &self.config);
        outcomes.sort_by_key(|outcome| self.config.provider(outcome.provider).priority);
        let reusable: Vec<_> = candidates
            .iter()
            .filter(|item| !item.is_preview_only())
            .cloned()
            .collect();
        let merged = merge(&reusable);
        ScrapeBundle {
            candidates,
            merged,
            outcomes,
        }
    }
}

type Channel<T> = (Vec<T>, ProviderOutcome);

fn outcome<T>(provider: ProviderId, status: ProviderStatus) -> Channel<T> {
    (
        Vec::new(),
        ProviderOutcome {
            provider,
            status,
            candidate_count: 0,
            error: None,
        },
    )
}

fn api_key(config: &ProviderConfig) -> &str {
    config.api_key.as_deref().unwrap_or_default()
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn missing_keys_and_disabled_channels_do_not_make_requests() {
        let mut config = ScraperConfig::default();
        for provider in &mut config.providers {
            provider.enabled = provider.id.descriptor().requires_key;
        }
        let engine = MusicScraper::new(config).unwrap();
        let runtime = tokio::runtime::Builder::new_current_thread()
            .enable_all()
            .build()
            .unwrap();
        let results = runtime.block_on(engine.scrape_artist(&ArtistQuery {
            name: "Test artist".into(),
            ..Default::default()
        }));
        assert!(results.candidates.is_empty());
        assert!(results.merged.is_none());
        assert!(results.outcomes.iter().all(|outcome| {
            outcome.status
                == if outcome.provider.descriptor().requires_key {
                    ProviderStatus::MissingCredentials
                } else {
                    ProviderStatus::Disabled
                }
        }));
    }
}
