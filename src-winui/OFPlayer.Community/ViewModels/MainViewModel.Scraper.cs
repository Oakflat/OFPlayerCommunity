using System.Text;
using System.Text.Json;
using OFPlayer.WinUI.Core;
using OFPlayer.WinUI.Core.Scraper;
using OFPlayer_WinUI.Models;
using OFPlayer_WinUI.Services;

namespace OFPlayer_WinUI.ViewModels;

public sealed partial class MainViewModel
{
    private static readonly TimeSpan ScraperTimeout = TimeSpan.FromSeconds(45);
    private readonly Dictionary<string, ArtistProfile> artistProfiles = new(StringComparer.Ordinal);
    private readonly HashSet<string> loadedArtistProfiles = new(StringComparer.Ordinal);
    private readonly HashSet<string> attemptedArtistPrefetches = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim scraperProfileWrites = new(1);
    private NativeHostClient? scraperClient;
    private PublicScraperConfig? scraperConfig;
    private IReadOnlyList<ScraperProviderDescriptor>? scraperProviders;
    private int scraperConfigRevision;
    private int artistProfileRevision;

    public event Action<string>? ArtistProfileChanged;
    internal event Action? ScraperConfigChanged;
    internal event Action<TrackQueryRow>? ScrapedTrackSelectionReady;

    internal string? ScraperArtistDetailKey => IsArtistDetail ? ScraperArtistKey(activeGroupKey!) : null;
    internal bool IsScraperAlbumDetail => activeGroupKind == "album" && activeGroupKey is not null;

    // Browse rows use display labels for keys. Use the catalog's normalized artist
    // identity so both a credit link and a grid card address the same profile.
    internal static string ScraperArtistKey(string name) =>
        string.Join(" ", name.Normalize(NormalizationForm.FormKC)
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).ToLowerInvariant();

    internal bool CanScrapeLocalTrack(TrackDetail? track) =>
        IsConnected && track is { IsScraperLocalFile: true, Id.Length: > 0 } &&
        track.Id != "external" && !track.Id.StartsWith("remote/", StringComparison.Ordinal);

    private NativeHostClient? ScraperOwner()
    {
        if (scraperClient == client) return client;
        scraperClient = client;
        scraperConfig = null;
        scraperConfigRevision++;
        scraperProviders = null;
        artistProfiles.Clear();
        loadedArtistProfiles.Clear();
        attemptedArtistPrefetches.Clear();
        artistProfileRevision++;
        return client;
    }

    private NativeHostClient RequireScraperOwner() =>
        ScraperOwner() ?? throw new InvalidOperationException("Native host is disconnected.");

    private static Task<JsonElement> SendScraperAsync(NativeHostClient owner, string command, object? args,
        CancellationToken cancel) => owner.SendAsync(command, args, ScraperTimeout, cancel);

    public async Task<IReadOnlyList<ScraperProviderDescriptor>> ListScraperProvidersAsync(CancellationToken cancel = default)
    {
        var owner = RequireScraperOwner();
        if (scraperProviders is { } cached) return cached;
        var result = ScraperProviderDescriptor.ParseList(await SendScraperAsync(owner, "scraper_list_providers", null, cancel));
        if (owner == client) scraperProviders = result;
        return result;
    }

    public async Task<PublicScraperConfig> GetScraperConfigAsync(CancellationToken cancel = default, bool refresh = false)
    {
        var owner = RequireScraperOwner();
        if (!refresh && scraperConfig is { } cached) return cached;
        var revision = scraperConfigRevision;
        var result = PublicScraperConfig.Parse(await SendScraperAsync(owner, "scraper_get_config", null, cancel));
        if (owner != client) return result;
        if (revision == scraperConfigRevision) scraperConfig = result;
        return scraperConfig ?? result;
    }

    public async Task<PublicScraperConfig> SaveScraperConfigAsync(object patch, CancellationToken cancel = default)
    {
        var owner = RequireScraperOwner();
        var result = PublicScraperConfig.Parse(await SendScraperAsync(owner, "scraper_save_config", new { patch }, cancel));
        if (owner == client)
        {
            var previous = scraperConfig;
            scraperConfig = result;
            scraperConfigRevision++;
            if (previous is null || previous.Enabled != result.Enabled ||
                previous.AutoFetchArtistAvatars != result.AutoFetchArtistAvatars)
            {
                attemptedArtistPrefetches.Clear();
                ScraperConfigChanged?.Invoke();
            }
        }
        return result;
    }

    public async Task<ScraperCacheResult> ClearScraperCacheAsync(bool clearArtistProfiles = false, CancellationToken cancel = default)
    {
        var owner = RequireScraperOwner();
        await scraperProfileWrites.WaitAsync(cancel);
        try
        {
            var result = ScraperCacheResult.Parse(await SendScraperAsync(owner, "scraper_clear_cache", new { clearArtistProfiles }, cancel));
            if (clearArtistProfiles && owner == client)
            {
                artistProfileRevision++;
                var keys = artistProfiles.Keys.ToArray();
                artistProfiles.Clear();
                loadedArtistProfiles.Clear();
                attemptedArtistPrefetches.Clear();
                foreach (var key in keys) ArtistProfileChanged?.Invoke(key);
            }
            return result;
        }
        finally { scraperProfileWrites.Release(); }
    }

    public ArtistProfile? CachedArtistProfile(string artistKey)
    {
        _ = ScraperOwner();
        return artistProfiles.GetValueOrDefault(artistKey);
    }

    internal bool HasAttemptedArtistPrefetch(string artistKey)
    {
        _ = ScraperOwner();
        return attemptedArtistPrefetches.Contains(artistKey);
    }

    internal void MarkArtistPrefetchAttempted(string artistKey)
    {
        _ = ScraperOwner();
        attemptedArtistPrefetches.Add(artistKey);
    }

    public async Task<IReadOnlyDictionary<string, ArtistProfile>> GetArtistProfilesBatchAsync(
        IEnumerable<string> artistKeys, CancellationToken cancel = default)
    {
        var owner = RequireScraperOwner();
        var keys = artistKeys.Where(key => key.Length > 0).Distinct(StringComparer.Ordinal).ToArray();
        foreach (var chunk in keys.Where(key => !loadedArtistProfiles.Contains(key)).Chunk(256))
        {
            var revision = artistProfileRevision;
            var result = ArtistProfile.ParseBatch(await SendScraperAsync(
                owner, "scraper_get_artist_profiles_batch", new { artistKeys = chunk }, cancel));
            if (owner != client) break;
            // A cache-wide clear invalidates the batch. Per-key writes publish
            // their newer values and mark those keys loaded.
            if (revision != artistProfileRevision) continue;
            foreach (var key in chunk.Where(key => !loadedArtistProfiles.Contains(key)))
                PublishArtistProfile(key, result.GetValueOrDefault(key));
        }
        return keys.Where(artistProfiles.ContainsKey).ToDictionary(key => key, key => artistProfiles[key], StringComparer.Ordinal);
    }

    public async Task<ArtistFetch> FetchArtistAsync(string artistKey, string name, bool forceRefresh = false,
        CancellationToken cancel = default)
    {
        var language = await ScraperLanguageAsync(cancel);
        var owner = RequireScraperOwner();
        await scraperProfileWrites.WaitAsync(cancel);
        try
        {
            var result = ArtistFetch.Parse(await SendScraperAsync(owner, "scraper_fetch_artist",
                new { artistKey, query = new { name, language }, forceRefresh }, cancel));
            if (owner == client) PublishArtistProfile(artistKey, result.Profile, mutation: true);
            return result;
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            // The child can finish an RPC after the grid stops waiting. Re-read
            // the profile next time the artist is visible.
            if (owner == client) loadedArtistProfiles.Remove(artistKey);
            throw;
        }
        finally { scraperProfileWrites.Release(); }
    }

    public async Task<ArtistProfile> ApplyArtistProfileAsync(string artistKey, string name,
        ArtistCandidate? candidate = null, string? localAvatarPath = null, CancellationToken cancel = default)
    {
        var owner = RequireScraperOwner();
        await scraperProfileWrites.WaitAsync(cancel);
        try
        {
            var result = ArtistProfile.Parse(await SendScraperAsync(owner, "scraper_apply_artist_profile",
                new { artistKey, name, candidate = candidate?.Raw, localAvatarPath }, cancel));
            if (owner == client) PublishArtistProfile(artistKey, result, mutation: true);
            return result;
        }
        finally { scraperProfileWrites.Release(); }
    }

    public async Task ClearArtistProfileAsync(string artistKey, CancellationToken cancel = default)
    {
        var owner = RequireScraperOwner();
        await scraperProfileWrites.WaitAsync(cancel);
        try
        {
            await SendScraperAsync(owner, "scraper_clear_artist_profile", new { artistKey }, cancel);
            if (owner == client) PublishArtistProfile(artistKey, null, mutation: true);
        }
        finally { scraperProfileWrites.Release(); }
    }

    private void PublishArtistProfile(string key, ArtistProfile? profile, bool mutation = false)
    {
        loadedArtistProfiles.Add(key);
        if (profile is null)
        {
            if (artistProfiles.Remove(key)) ArtistProfileChanged?.Invoke(key);
            return;
        }
        var previous = artistProfiles.GetValueOrDefault(key);
        artistProfiles[key] = profile;
        if (mutation || previous != profile) ArtistProfileChanged?.Invoke(key);
    }

    public async Task<ScrapeBundle<AlbumCandidate>> SearchScraperAlbumAsync(string artist, string album,
        bool forceRefresh = false, CancellationToken cancel = default)
    {
        var language = await ScraperLanguageAsync(cancel);
        return ScrapeBundle<AlbumCandidate>.Parse(await SendScraperAsync(RequireScraperOwner(), "scraper_search_album",
            new { query = new { artist, album, language }, forceRefresh }, cancel));
    }

    public async Task<ScrapeBundle<TrackCandidate>> SearchScraperTrackAsync(string artist, string title, string? album,
        ulong? durationMs, bool forceRefresh = false, CancellationToken cancel = default)
    {
        var language = await ScraperLanguageAsync(cancel);
        return ScrapeBundle<TrackCandidate>.Parse(await SendScraperAsync(RequireScraperOwner(), "scraper_search_track",
            new { query = new { artist, title, album, durationMs, language }, forceRefresh }, cancel));
    }

    public async Task<ScrapeBundle<LyricsCandidate>> SearchScraperLyricsAsync(string artist, string title, string? album,
        ulong? durationMs, bool forceRefresh = false, CancellationToken cancel = default) =>
        ScrapeBundle<LyricsCandidate>.Parse(await SendScraperAsync(RequireScraperOwner(), "scraper_search_lyrics",
            new { query = new { artist, title, album, durationMs }, forceRefresh }, cancel));

    public async Task ApplyTrackMetadataAsync(string trackId, TrackCandidate candidate, bool cacheCover, bool writeToFile)
    {
        var owner = RequireScraperOwner();
        await SendScraperAsync(owner, "scraper_apply_track_metadata",
            new { trackId, candidate = candidate.Raw, cacheCover, writeToFile }, CancellationToken.None);
        if (owner != client) return;

        trackDetailCache.Remove(trackId);
        inspectorDetailCache.Remove(trackId);
        inspectorDetailOrder.Remove(trackId);
        InvalidateBrowseSummariesForMutation();
        groupPresentation = null;

        var location = CaptureCatalogLocation();
        var restoreSelection = selectedTrackId == trackId && !IsMultiSelect;
        var priorSelection = restoreSelection ? FindLoadedTrack(trackId) : null;
        var index = priorSelection is null ? -1 : Tracks.IndexOf(priorSelection);
        var pageOffset = index >= 0 ? (TrackWindowOffset + index) / PageSize * PageSize : 0;
        if (IsGroupListVisible) await LoadGroupSummaryAsync();
        else if (!IsRemoteMode) await (pageOffset == 0 ? LoadFirstPageAsync() : LoadPageAsync(pageOffset, append: false));
        if (owner != client) return;
        if (IsArtistDetail) await LoadGroupSummaryAsync();
        if (restoreSelection && !IsMultiSelect && location == CaptureCatalogLocation() &&
            FindLoadedTrack(trackId) is { } row && ScrapedTrackSelectionReady is { } restore)
            restore(row);
        if (CanNavigateLocalMetadata && playback.ActiveTrackId == trackId) await LoadCurrentTrackDetailAsync(trackId);
    }

    public async Task SaveTrackLyricsAsync(string trackId, LyricsCandidate candidate)
    {
        var owner = RequireScraperOwner();
        await SendScraperAsync(owner, "scraper_save_track_lyrics", new { trackId, candidate = candidate.Raw }, CancellationToken.None);
        if (owner == client && playback.ActiveTrackId == trackId && CanEditPlaybackLyrics)
            await ReloadLyricsAsync(playback.PositionSeconds);
    }

    private async Task<string> ScraperLanguageAsync(CancellationToken cancel)
    {
        var config = await GetScraperConfigAsync(cancel);
        return config.PreferredLanguage == "auto" ? Localization.Resolved : config.PreferredLanguage;
    }
}
