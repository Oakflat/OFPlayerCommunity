using System.Collections.ObjectModel;
using System.Text.Json;
using OFPlayer.WinUI.Core;
using OFPlayer_WinUI.Models;

namespace OFPlayer_WinUI.ViewModels;

public sealed partial class MainViewModel
{
    private async Task LoadGroupSummaryAsync()
    {
        if (IsArtistDetail) { await LoadArtistAlbumsAsync(); return; }
        if (IsAlbumYearView) { await LoadAlbumYearSummaryAsync(); return; }
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("MainViewModel.Catalog.LoadGroupSummaryAsync");
        var activeClient = client;

        if (activeClient is null || activeGroupKind is null)
        {
            return;
        }

        if (!IsArtistDetail && parentArtist is null && TryHydrateGroupSummaryFromDisk(ActiveLibraryId, activeGroupKind) &&
            IsGroupSummaryCurrent(ActiveLibraryId, activeGroupKind) &&
            groupSummaryCache.TryGetValue((ActiveLibraryId, activeGroupKind), out var upToDate))
        {
            RetirePendingGroupRead();
            var currentKind = activeGroupKind;
            post(() =>
            {
                if (closing || activeClient != client || activeGroupKind != currentKind || IsArtistDetail) return;
                Tracks.Clear();
                ApplyFilteredGroupList(upToDate, currentKind);
                HasMore = false;
                HasPrevious = false;
                TrackWindowOffset = 0;
                RaisePropertyChanged(nameof(LoadedCount));
            });
            return;
        }

        pageRequest?.Cancel();
        pageRequest?.Dispose();
        pageRequest = new CancellationTokenSource();
        var epoch = Interlocked.Increment(ref pageEpoch);
        var token = pageRequest.Token;

        var hasCachedGroups = !IsArtistDetail && parentArtist is null &&
            groupSummaryCache.ContainsKey((ActiveLibraryId, activeGroupKind));
        if (!hasCachedGroups)
        {
            post(() => IsLoadingPage = true);
        }

        try
        {
            var artistDetail = IsArtistDetail;
            var groupKind = artistDetail ? "album" : activeGroupKind;
            var library = ActiveLibraryId;
            var result = await activeClient.SendAsync(
                "desktop_catalog_group_summary",
                new { activeLibrary = ActiveLibraryId, groupKind, artistFilter = parentArtist },
                token);
            var groups = SortGroupEntries(GroupEntry.ListFromJson(result, groupKind), groupKind, ArtistSortOption);
            var catalogRevision = CatalogStructure.ReadCatalogRevision(result);

            if (Interlocked.Read(ref pageEpoch) != epoch)
            {
                return;
            }

            post(() =>
            {
                if (closing || activeClient != client || Interlocked.Read(ref pageEpoch) != epoch) return;
                if (parentArtist is null) RecordGroupSummarySnapshot(library, groupKind, groups, catalogRevision);

                if (!artistDetail)
                {
                    Tracks.Clear();
                    ApplyFilteredGroupList(groups, groupKind);
                    HasMore = false;
                    HasPrevious = false;
                    TrackWindowOffset = 0;
                    InvalidateTrackNavigation();
                    RaisePropertyChanged(nameof(LoadedCount));
                }
                else
                {
                    ReconcileGroups(groups, groupKind);
                }
            });
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested || Interlocked.Read(ref pageEpoch) != epoch || closing)
        {
            // Superseded by a newer query or shutdown.
        }
        catch (Exception error)
        {
            if (Interlocked.Read(ref pageEpoch) == epoch)
            {
                ReportCommandError(error, isCurrent: () => Interlocked.Read(ref pageEpoch) == epoch && activeClient == client);
            }
        }
        finally
        {
            if (Interlocked.Read(ref pageEpoch) == epoch)
            {
                post(() => IsLoadingPage = false);
            }
        }
    }

    private static IReadOnlyList<GroupEntry> SortGroupEntries(IReadOnlyList<GroupEntry> groups, string groupKind, string artistSortOption) =>
        groupKind != "artist"
            ? groups
            : artistSortOption == "track-count"
                ? groups.OrderByDescending(group => group.TrackCount).ThenBy(group => group.Label, StringComparer.CurrentCultureIgnoreCase).ToList()
                : groups.OrderBy(group => group.Label, StringComparer.Ordinal).ToList();

    private void ApplyFilteredGroupList(IReadOnlyList<GroupEntry> allGroups, string groupKind)
    {
        var query = SearchText.Trim();
        var filtered = query.Length == 0
            ? allGroups
            : allGroups.Where(group => group.MatchesSearch(query)).ToList();
        if (client is { } owner) groupPresentation = (owner, ActiveLibraryId, groupKind, null);
        ReconcileGroups(filtered, groupKind);
        TotalCount = filtered.Count;
    }

    private static bool GroupEntryEquals(GroupEntry a, GroupEntry b) =>
        a.Kind == b.Kind && a.Key == b.Key && a.Label == b.Label && a.SummaryText == b.SummaryText &&
        a.TrackCount == b.TrackCount && Math.Abs(a.DurationSeconds - b.DurationSeconds) < 0.01 &&
        a.SampleTrackId == b.SampleTrackId && a.SampleArtwork == b.SampleArtwork && a.SearchHint == b.SearchHint;

    private void ReconcileGroups(IReadOnlyList<GroupEntry> desired, string groupKind)
    {
        if (Groups.Count == desired.Count)
        {
            var identical = true;
            for (var i = 0; i < desired.Count; i++)
            {
                if (!GroupEntryEquals(Groups[i], desired[i])) { identical = false; break; }
            }
            if (identical) return;
        }

        // Switching card kinds (e.g. Albums <-> Artists), populating an empty grid, or large
        // filter/sort shuffles should emit a single Reset rather than hundreds of Add/Remove events.
        if (Groups.Count == 0 || desired.Count == 0 || Groups[0].Kind != groupKind ||
            Math.Abs(Groups.Count - desired.Count) > 16)
        {
            Groups.ReplaceAll(desired);
            return;
        }

        var mismatches = 0;
        var limit = Math.Min(Groups.Count, desired.Count);
        for (var i = 0; i < limit; i++)
        {
            if (Groups[i].Key != desired[i].Key && ++mismatches > 16)
            {
                Groups.ReplaceAll(desired);
                return;
            }
        }

        // Small in-place edit within the same card kind: preserve existing containers/artwork.
        for (var index = 0; index < desired.Count; index++)
        {
            var group = desired[index];
            var existing = -1;
            for (var candidate = index; candidate < Groups.Count; candidate++)
                if (Groups[candidate].Kind == group.Kind && Groups[candidate].Key == group.Key)
                { existing = candidate; break; }
            if (existing < 0) Groups.Insert(index, group);
            else
            {
                if (existing != index) Groups.Move(existing, index);
                if (!GroupEntryEquals(Groups[index], group)) Groups[index] = group;
            }
        }
        while (Groups.Count > desired.Count) Groups.RemoveAt(Groups.Count - 1);
    }

    private async Task LoadArtistAlbumsAsync()
    {
        var activeClient = client;
        var artist = activeGroupKey;
        var library = ActiveLibraryId;
        if (activeClient is null || artist is null || !IsArtistDetail) return;
        var epoch = Interlocked.Increment(ref artistAlbumsEpoch);
        bool IsCurrent() => !closing && client == activeClient && IsArtistDetail && activeGroupKey == artist &&
            ActiveLibraryId == library && Interlocked.Read(ref artistAlbumsEpoch) == epoch;
        try
        {
            // Album cards have their own request lifetime. Sorting/paging songs must not cancel them,
            // and an album response must never cancel or clear the song query.
            var result = await activeClient.SendAsync("desktop_catalog_group_summary",
                new { activeLibrary = library, groupKind = "album", artistFilter = artist }, CancellationToken.None);
            var albums = GroupEntry.ListFromJson(result, "album").Where(album => album.TrackCount > 1)
                .OrderByDescending(album => album.TrackCount).ThenBy(album => album.Label, StringComparer.CurrentCultureIgnoreCase).ToList();
            post(() =>
            {
                if (!IsCurrent()) return;
                Groups.ReplaceAll(albums);
                groupPresentation = (activeClient, library, "album", artist);
            });
        }
        catch (Exception error) { ReportCommandError(error, isCurrent: IsCurrent); }
    }

    private async Task RefreshNavigationAsync()
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("MainViewModel.Catalog.RefreshNavigationAsync");
        if (client is null)
        {
            return;
        }

        var activeClient = client;
        var requestedLibrary = ActiveLibraryId;
        var requestedCollection = ActiveCollectionRef;
        try
        {
            var navigation = await activeClient.SendAsync(
                "desktop_catalog_resolve_navigation",
                new { activeLibrary = requestedLibrary, activeCollectionRef = requestedCollection },
                CancellationToken.None);
            var counts = NavigationCounts.FromJson(navigation);

            post(() =>
            {
                if (closing || activeClient != client || ActiveLibraryId != requestedLibrary || ActiveCollectionRef != requestedCollection) return;
                navigationCounts = counts;
                RaisePropertyChanged(nameof(Counts));
                NavigationChanged?.Invoke();
            });
        }
        catch (Exception error)
        {
            ReportCommandError(error, isCurrent: () => activeClient == client && ActiveLibraryId == requestedLibrary && ActiveCollectionRef == requestedCollection);
        }
    }

    private Task LoadFirstPageAsync() => LoadPageAsync(0, append: false);

    private Task LoadPageAsync(int offset, bool append) =>
        LoadTrackWindowAsync(offset, append, prepend: false, CancellationToken.None);

    private async Task LoadTrackWindowAsync(int offset, bool append, bool prepend,
        CancellationToken cancellationToken, bool refreshIdentity = true)
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("MainViewModel.Catalog.LoadPageAsync");
        var activeClient = client;

        if (activeClient is null)
        {
            return;
        }

        pageRequest?.Cancel();
        pageRequest?.Dispose();
        pageRequest = new CancellationTokenSource();
        var epoch = Interlocked.Increment(ref pageEpoch);
        using var linkedRequest = CancellationTokenSource.CreateLinkedTokenSource(pageRequest.Token, cancellationToken);
        var token = linkedRequest.Token;

        var requestedLibrary = ActiveLibraryId;
        var requestedCollection = ActiveCollectionRef;
        var requestedGroupKind = activeGroupKind;
        var requestedGroupKey = activeGroupKey;
        var requestedArtist = parentArtist;
        var requestedSearch = SearchText;
        var requestedType = TypeFilter;
        var requestedSort = SortOption;
        if (!append && !prepend && refreshIdentity)
        {
            InvalidateTrackNavigation();
        }

        post(() => { if (Interlocked.Read(ref pageEpoch) == epoch) IsLoadingPage = true; });

        try
        {
            var result = requestedGroupKey is null
                ? await activeClient.SendAsync(
                    "desktop_catalog_query_collection_tracks",
                    new
                    {
                        activeLibrary = requestedLibrary,
                        activeCollectionRef = requestedCollection,
                        searchQuery = requestedSearch,
                        typeFilter = requestedType,
                        sortOption = requestedSort,
                        offset,
                        limit = PageSize,
                        includeTrackIds = !append && !prepend,
                    },
                    token)
                : await activeClient.SendAsync(
                    "desktop_catalog_query_group_tracks",
                    new
                    {
                        groupKind = requestedGroupKind,
                        groupKey = requestedGroupKey,
                        artistFilter = requestedArtist,
                        activeLibrary = requestedLibrary,
                        searchQuery = requestedSearch,
                        typeFilter = requestedType,
                        sortOption = requestedSort,
                        offset,
                        limit = PageSize,
                        includeTrackIds = !append && !prepend,
                    },
                    token);
            var page = TrackQueryPage.FromJson(result);

            if (page.Rows.Count > 0 && page.Offset != offset)
                throw new HostProtocolException($"Track page offset mismatch: requested {offset}, received {page.Offset}.");

            if (Interlocked.Read(ref pageEpoch) != epoch || token.IsCancellationRequested)
            {
                // A newer request superseded this response; never overwrite newer state.
                return;
            }

            var applied = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            post(() =>
            {
                try
                {
                    if (closing || activeClient != client || Interlocked.Read(ref pageEpoch) != epoch ||
                        token.IsCancellationRequested || requestedLibrary != ActiveLibraryId ||
                        requestedCollection != ActiveCollectionRef || requestedGroupKind != activeGroupKind ||
                        requestedGroupKey != activeGroupKey || requestedArtist != parentArtist ||
                        requestedSearch != SearchText || requestedType != TypeFilter || requestedSort != SortOption) return;
                    if (!append && !prepend)
                    {
                        Tracks.Clear();
                        currentCollectionTrackIds = page.TrackIds;
                        TrackWindowOffset = offset;
                    }
                    else if (prepend)
                    {
                        TrackWindowOffset = offset;
                    }

                    var albumNumbers = ShowsAlbumTrackNumbers;
                    var addedRows = new List<TrackQueryRow>();
                    for (var position = 0; position < page.Rows.Count; position++)
                    {
                        var row = page.Rows[position] with
                        {
                            IsActive = page.Rows[position].Id == playback.ActiveTrackId,
                            RowNumber = offset + position + 1,
                            ShowAlbumTrackNumber = albumNumbers,
                        };
                        if (prepend) Tracks.Insert(position, row);
                        else Tracks.Add(row);
                        addedRows.Add(row);
                    }
                    _ = CheckLocalFilesAsync(addedRows, token);

                    TotalCount = page.TotalCount;
                    HasPrevious = TrackWindowOffset > 0;
                    HasMore = OFPlayer.WinUI.Core.Catalog.TrackWindowPaging.HasMore(
                        TrackWindowOffset, Tracks.Count, page.TotalCount);
                    AvailableFormats = page.AvailableFormats;
                    RaisePropertyChanged(nameof(LoadedCount));
                }
                catch (Exception error)
                {
                    applied.TrySetException(error);
                }
                finally
                {
                    applied.TrySetResult();
                }
            });
            await applied.Task.WaitAsync(token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested || Interlocked.Read(ref pageEpoch) != epoch || closing)
        {
            // Superseded by a newer query or shutdown.
        }
        catch (Exception error)
        {
            if (Interlocked.Read(ref pageEpoch) == epoch)
            {
                ReportCommandError(error, isCurrent: () => Interlocked.Read(ref pageEpoch) == epoch && activeClient == client);
            }
        }
        finally
        {
            if (Interlocked.Read(ref pageEpoch) == epoch)
            {
                post(() => { if (Interlocked.Read(ref pageEpoch) == epoch) IsLoadingPage = false; });
            }
        }
    }
}
