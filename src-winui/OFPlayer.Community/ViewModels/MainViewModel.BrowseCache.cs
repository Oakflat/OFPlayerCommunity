using System.Text.Json;
using OFPlayer.WinUI.Core;
using OFPlayer.WinUI.Core.Catalog;
using OFPlayer_WinUI.Models;
using OFPlayer_WinUI.Services;

namespace OFPlayer_WinUI.ViewModels;

/// <summary>
/// Revision-keyed persistent browse-index cache coordination for local Artists and Albums
/// views. Hydrates instant snapshots across restarts and skips redundant host queries and
/// grid rebuilds whenever the authoritative host catalog revision has not advanced.
/// </summary>
public sealed partial class MainViewModel
{
    private CatalogBrowseCache? browseDiskCache;
    private ulong? authoritativeCatalogRevision;
    private bool browseRevisionAwaitingHost;
    private long catalogStructureEpoch;
    private string? lastEntitlementLockFingerprint;
    private readonly Dictionary<(string LibraryId, string Kind), ulong> groupSummaryRevisions = new();
    private readonly object browseDiskIoGate = new();
    private Task browseDiskIoTail = Task.CompletedTask;
    private long browseDiskWriteGeneration;

    private CatalogBrowseCache? BrowseDiskCache
    {
        get
        {
            var root = hostService?.DataRoot ?? ApplicationDataPaths.Root;
            if (string.IsNullOrWhiteSpace(root)) return null;
            if (browseDiskCache is not null &&
                string.Equals(browseDiskCache.CacheDirectory, Path.Combine(Path.GetFullPath(root), "cache", "browse-index"), StringComparison.OrdinalIgnoreCase))
            {
                return browseDiskCache;
            }
            try { return browseDiskCache = new CatalogBrowseCache(root); }
            catch { return null; }
        }
    }

    private void EnqueueBrowseDiskWrite(Action<CatalogBrowseCache> operation, bool invalidatesPrior = false)
    {
        var cache = BrowseDiskCache;
        if (cache is null) return;
        long generation;
        lock (browseDiskIoGate)
        {
            generation = invalidatesPrior
                ? Interlocked.Increment(ref browseDiskWriteGeneration)
                : Interlocked.Read(ref browseDiskWriteGeneration);
            browseDiskIoTail = browseDiskIoTail.ContinueWith(_ =>
            {
                if (!invalidatesPrior && Interlocked.Read(ref browseDiskWriteGeneration) != generation)
                    return;
                try { operation(cache); }
                catch { }
            }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
        }
    }

    private void RetirePendingGroupRead()
    {
        pageRequest?.Cancel();
        pageRequest?.Dispose();
        pageRequest = null;
        Interlocked.Increment(ref pageEpoch);
        post(() => IsLoadingPage = false);
    }

    private void AcceptHostCatalogRevision(ulong revision)
    {
        browseRevisionAwaitingHost = false;
        authoritativeCatalogRevision = authoritativeCatalogRevision is { } current
            ? Math.Max(current, revision)
            : revision;
    }

    private void OnCatalogStructureRevisionLoaded(CatalogStructure structure, bool forceInvalidateWhenUnknown)
    {
        var revision = structure.CatalogRevision;
        var lockFingerprint = string.Join("|", structure.Libraries
            .OrderBy(l => l.Id, StringComparer.Ordinal)
            .Select(l => $"{l.Id}:{(l.IsLocked ? '1' : '0')}"));
        var lockChanged = lastEntitlementLockFingerprint is not null && lastEntitlementLockFingerprint != lockFingerprint;
        lastEntitlementLockFingerprint = lockFingerprint;

        if (lockChanged)
        {
            if (revision is { } rev)
                AcceptHostCatalogRevision(rev);
            else
                authoritativeCatalogRevision = null;
            groupSummaryCache.Clear();
            groupSummaryRevisions.Clear();
            albumYearSummary = null;
            rowArtworkRequests.Clear();
            rowArtworkOrder.Clear();
            EnqueueBrowseDiskWrite(cache => cache.ClearAll(), invalidatesPrior: true);
            return;
        }

        // Ignore stale structure responses whose revision lags behind already-accepted host state.
        if (revision is { } incoming && authoritativeCatalogRevision is { } accepted && incoming < accepted)
            return;

        var changed = revision is null
            ? forceInvalidateWhenUnknown
            : browseRevisionAwaitingHost || authoritativeCatalogRevision is null || authoritativeCatalogRevision.Value != revision.Value;

        if (revision is { } known)
            AcceptHostCatalogRevision(known);

        if (!changed) return;

        // Only clear entries whose cached revision no longer matches the host revision.
        if (revision is { } current)
        {
            foreach (var key in groupSummaryCache.Keys.ToArray())
            {
                if (!groupSummaryRevisions.TryGetValue(key, out var cachedRev) || cachedRev != current)
                {
                    groupSummaryCache.Remove(key);
                    groupSummaryRevisions.Remove(key);
                }
            }
            if (albumYearSummary is { } existingAlbum && existingAlbum.CatalogRevision != current)
                albumYearSummary = null;
            rowArtworkRequests.Clear();
            rowArtworkOrder.Clear();
            return;
        }

        groupSummaryCache.Clear();
        groupSummaryRevisions.Clear();
        albumYearSummary = null;
        rowArtworkRequests.Clear();
        rowArtworkOrder.Clear();
    }

    private void InvalidateBrowseSummariesForMutation()
    {
        // Fence any in-flight pre-mutation structure/group reads and keep the host as
        // the revision authority until a post-mutation host reply arrives.
        Interlocked.Increment(ref catalogStructureEpoch);
        RetirePendingGroupRead();
        browseRevisionAwaitingHost = true;
        authoritativeCatalogRevision = null;
        groupSummaryCache.Clear();
        groupSummaryRevisions.Clear();
        albumYearSummary = null;
        rowArtworkRequests.Clear();
        rowArtworkOrder.Clear();
        EnqueueBrowseDiskWrite(cache => cache.ClearAll(), invalidatesPrior: true);
    }

    private bool TryReuseCurrentAlbumYearView(NativeHostClient activeClient, string library, long epoch)
    {
        if (!IsAlbumYearSummaryCurrent(library)) return false;
        post(() =>
        {
            if (closing || !IsConnected || !ReferenceEquals(client, activeClient) ||
                Interlocked.Read(ref pageEpoch) != epoch || !IsAlbumYearView || ActiveLibraryId != library)
                return;
            if (ApplyCachedAlbumYearSummaryIfAvailable())
            {
                IsLoadingPage = false;
                RaiseAlbumYearProperties();
            }
        });
        return true;
    }

    private bool IsGroupSummaryCurrent(string libraryId, string groupKind)
    {
        if (browseRevisionAwaitingHost || string.IsNullOrEmpty(libraryId) ||
            !groupSummaryCache.ContainsKey((libraryId, groupKind)))
            return false;
        return authoritativeCatalogRevision is { } expected &&
            groupSummaryRevisions.TryGetValue((libraryId, groupKind), out var cachedRev) &&
            cachedRev == expected;
    }

    private bool IsAlbumYearSummaryCurrent(string libraryId)
    {
        if (browseRevisionAwaitingHost || string.IsNullOrEmpty(libraryId) ||
            !HasCachedAlbumYearSummary || albumYearSummary is not { } summary)
            return false;
        return summary.LibraryId == libraryId &&
            authoritativeCatalogRevision is { } expected &&
            summary.CatalogRevision == expected;
    }

    private static bool IsLibraryLocked(string libraryId) => false;

    private bool TryHydrateGroupSummaryFromDisk(string libraryId, string groupKind)
    {
        if (browseRevisionAwaitingHost || string.IsNullOrEmpty(libraryId) || groupKind == "album" || IsLibraryLocked(libraryId))
            return false;
        if (groupSummaryCache.ContainsKey((libraryId, groupKind))) return true;
        var cached = BrowseDiskCache?.TryLoadGroupSummary(libraryId, groupKind, authoritativeCatalogRevision);
        if (cached is null) return false;

        var entries = cached.Groups.Select(item => new GroupEntry(
            groupKind, item.Key, item.Label, item.TrackCount, item.DurationSeconds)
        {
            SampleTrackId = item.SampleTrackId,
            SampleArtwork = item.SampleArtwork,
            SearchHint = item.SearchHint,
        }).ToList();
        groupSummaryCache[(libraryId, groupKind)] = SortGroupEntries(entries, groupKind, ArtistSortOption);
        groupSummaryRevisions[(libraryId, groupKind)] = cached.CatalogRevision;
        // Never promote a disk snapshot's revision into authoritativeCatalogRevision:
        // only host replies establish authoritative revision.
        return true;
    }

    private bool TryHydrateAlbumYearSummaryFromDisk(string libraryId)
    {
        ObserveAlbumYearOwner();
        if (browseRevisionAwaitingHost || string.IsNullOrEmpty(libraryId) || !AlbumYearOwnerIsLive || IsLibraryLocked(libraryId))
            return false;
        if (HasCachedAlbumYearSummary) return true;
        var cached = BrowseDiskCache?.TryLoadAlbumYearSummary(libraryId, authoritativeCatalogRevision);
        if (cached is null) return false;

        AdoptHydratedAlbumYearSummary(cached);
        return true;
    }

    private void RecordGroupSummarySnapshot(string libraryId, string groupKind, IReadOnlyList<GroupEntry> groups, ulong? revision)
    {
        groupSummaryCache[(libraryId, groupKind)] = groups;
        if (revision is not { } rev) return;
        groupSummaryRevisions[(libraryId, groupKind)] = rev;
        AcceptHostCatalogRevision(rev);

        if (groupKind != "artist") return;
        var snapshot = groups.Select(g => new CachedBrowseGroupItem(
            g.Key, g.Label, g.TrackCount, g.DurationSeconds, g.SampleTrackId, g.SampleArtwork, g.SearchHint)).ToArray();
        EnqueueBrowseDiskWrite(cache => cache.SaveGroupSummary(libraryId, groupKind, rev, snapshot));
    }

    private void RecordAlbumYearSummarySnapshot(AlbumYearSummary summary, JsonElement rawResult)
    {
        AcceptHostCatalogRevision(summary.CatalogRevision);
        var rawJson = rawResult.GetRawText();
        EnqueueBrowseDiskWrite(cache => cache.SaveAlbumYearSummary(summary.LibraryId, rawJson));
    }

    private bool HasCheckedBrowseMetadata(string libraryId)
    {
        if (string.IsNullOrEmpty(libraryId)) return true;
        if (browseRevisionAwaitingHost || authoritativeCatalogRevision is not { } rev) return false;
        if (browseMetadataCheckedRevisions.TryGetValue(libraryId, out var checkedRev) && checkedRev == rev)
            return true;
        if (BrowseDiskCache?.TryLoadBrowseMetadataCheckedRevision(libraryId) == rev)
        {
            browseMetadataCheckedRevisions[libraryId] = rev;
            return true;
        }
        return false;
    }

    private static IReadOnlyList<AlbumYearOption> BuildAlbumYearOptions(AlbumYearSummary summary)
    {
        var options = new List<AlbumYearOption>(summary.YearFacets.Count + 2) { new(null, summary.Groups.Count) };
        foreach (var facet in summary.YearFacets) options.Add(new(facet.Year, facet.Count));
        options.Add(new(0, summary.UnknownAlbumCount)); // Always offered, including zero matches.
        return options.AsReadOnly();
    }

    private void MarkBrowseMetadataChecked(string libraryId)
    {
        if (string.IsNullOrEmpty(libraryId) || authoritativeCatalogRevision is not { } rev) return;
        browseMetadataCheckedRevisions[libraryId] = rev;
        EnqueueBrowseDiskWrite(cache => cache.SaveBrowseMetadataCheckedRevision(libraryId, rev));
    }
}
