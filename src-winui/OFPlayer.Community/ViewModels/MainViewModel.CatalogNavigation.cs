using System.Collections.ObjectModel;
using System.Text.Json;
using OFPlayer.WinUI.Core;
using OFPlayer_WinUI.Models;

namespace OFPlayer_WinUI.ViewModels;

public sealed partial class MainViewModel
{
    public Task SelectLibraryAsync(string libraryId)
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("MainViewModel.Catalog.SelectLibraryAsync");
        var available = PlaylistsForLibrary(libraryId, includeSystem: true);
        var initial = available.FirstOrDefault(playlist => playlist.SystemKey == "all-tracks")
            ?? available.FirstOrDefault();
        return initial is not null ? SelectPlaylistAsync(libraryId, initial.Id)
            : SelectCollectionInternalAsync(libraryId, "view:recent-imports", Services.Localization.Get("nav.recentImports"));
    }

    public Task SelectPlaylistAsync(string libraryId, string playlistId)
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("MainViewModel.Catalog.SelectPlaylistAsync");
        var playlist = playlists.FirstOrDefault(node => node.Id == playlistId && node.LibraryId == libraryId);
        var title = playlist?.SystemKey == "all-tracks" ? Services.Localization.Get("nav.allSongs")
            : playlist?.Name ?? Services.Localization.Get("nav.playlist");

        return SelectCollectionInternalAsync(libraryId, $"playlist:{playlistId}", title);
    }

    public Task SelectViewAsync(string viewKey)
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("MainViewModel.Catalog.SelectViewAsync");
        var title = ViewTitle(viewKey);

        if (viewKey is "albums" or "artists")
        {
            return SelectGroupViewInternalAsync(viewKey == "albums" ? "album" : "artist", title);
        }

        return SelectCollectionInternalAsync(ActiveLibraryId, $"view:{viewKey}", title);
    }

    /// <summary>Opens one album/artist group and pages its tracks.</summary>
    public Task OpenGroupAsync(GroupEntry entry) => OpenGroupCoreAsync(entry, linkedMetadata: false);

    private async Task OpenGroupCoreAsync(GroupEntry entry, bool linkedMetadata)
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("MainViewModel.Catalog.OpenGroupAsync");
        var activeClient = client;
        var activeLifetime = lifetime;
        var navigation = CaptureAlbumYearNavigation();
        var presentation = linkedMetadata ? null : CaptureAlbumYearCardPresentation();
        var appliedNavigation = navigation;
        var library = ActiveLibraryId;
        var collection = ActiveCollectionRef;
        var originKind = activeGroupKind;
        var originKey = activeGroupKey;
        var originArtist = parentArtist;
        bool IsCurrent() => !closing && IsConnected && client == activeClient && ReferenceEquals(lifetime, activeLifetime) &&
            IsAlbumYearNavigationCurrent(navigation) && IsAlbumYearCardCurrent(presentation) && ActiveLibraryId == library &&
            ActiveCollectionRef == collection && activeGroupKind == originKind && activeGroupKey == originKey &&
            parentArtist == originArtist && (linkedMetadata || groupPresentation is { } owner && owner.Client == activeClient &&
            owner.Library == library && owner.Kind == entry.Kind && owner.Artist == originArtist &&
            (IsGroupListVisible && entry.Kind == activeGroupKind || IsArtistDetail && entry.Kind == "album") &&
            Groups.Any(group => ReferenceEquals(group, entry)));
        if (activeClient is null || !IsCurrent()) return;
        var applied = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        post(() =>
        {
            if (!IsCurrent()) { applied.TrySetResult(false); return; }
            if (linkedMetadata)
            {
                if (activeGroupKind != entry.Kind || activeGroupKey != entry.Key)
                    linkedGroupReturn = new(entry.Kind, entry.Key, CaptureCatalogLocation());
                collection = ActiveCollectionRef = $"view:{entry.Kind}s";
                parentArtist = parentArtistLabel = null;
                TypeFilter = string.Empty;
                SortOption = collectionSorting.Resolve(collection);
            }
            RetireAlbumYearPresentation();
            appliedNavigation = CaptureAlbumYearNavigation();
            Interlocked.Increment(ref artistAlbumsEpoch);
            searchDebounce?.Cancel();
            SearchText = string.Empty;
            if (entry.Kind == "artist")
            {
                parentArtist = entry.Key;
                parentArtistLabel = entry.Label;
                activeGroupKind = "artist";
                activeGroupKey = entry.Key;
                groupPresentation = null;
                Groups.Clear();
            }
            else
            {
                activeGroupKind = entry.Kind;
                activeGroupKey = entry.Key;
            }
            PageTitle = entry.Label;
            if (linkedMetadata) NavigationChanged?.Invoke();
            RaisePropertyChanged(nameof(IsGroupListVisible));
            RaisePropertyChanged(nameof(IsInsideGroup));
            InvalidateTrackNavigation();
            applied.TrySetResult(true);
        });
        try { if (!await applied.Task.WaitAsync(activeLifetime?.Token ?? CancellationToken.None)) return; }
        catch (OperationCanceledException) when (closing || activeLifetime?.IsCancellationRequested == true) { return; }
        if (closing || !IsConnected || activeClient != client || !ReferenceEquals(lifetime, activeLifetime) ||
            !IsAlbumYearNavigationCurrent(appliedNavigation) || ActiveLibraryId != library || ActiveCollectionRef != collection ||
            activeGroupKind != entry.Kind || activeGroupKey != entry.Key) return;

        await LoadFirstPageAsync();
        if (entry.Kind == "artist" && activeClient == client && ReferenceEquals(lifetime, activeLifetime) &&
            IsAlbumYearNavigationCurrent(appliedNavigation) && IsArtistDetail && activeGroupKey == entry.Key && ActiveLibraryId == library)
            await LoadGroupSummaryAsync();
    }

    /// <summary>Returns from a group back to its group list.</summary>
    public async Task BackToGroupsAsync()
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("MainViewModel.Catalog.BackToGroupsAsync");
        if (AtLinkedGroup && linkedGroupReturn is { } link)
        {
            await RestoreCatalogLocationAsync(link.Origin);
            return;
        }
        var activeClient = client;
        var activeLifetime = lifetime;
        var navigation = CaptureAlbumYearNavigation();
        var appliedNavigation = navigation;
        var library = ActiveLibraryId;
        var collection = ActiveCollectionRef;
        var originKind = activeGroupKind;
        var originKey = activeGroupKey;
        var originArtist = parentArtist;
        if (activeClient is null || originKind is null || closing || !IsConnected) return;
        var returnsToArtist = originKind == "album" && originArtist is not null;
        var expectedKind = returnsToArtist ? "artist" : originKind;
        var expectedKey = returnsToArtist ? originArtist : null;
        var applied = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        post(() =>
        {
            if (closing || !IsConnected || activeClient != client || !ReferenceEquals(lifetime, activeLifetime) ||
                !IsAlbumYearNavigationCurrent(navigation) || library != ActiveLibraryId || collection != ActiveCollectionRef ||
                originKind != activeGroupKind || originKey != activeGroupKey || originArtist != parentArtist)
            { applied.TrySetResult(false); return; }
            RetireAlbumYearPresentation();
            appliedNavigation = CaptureAlbumYearNavigation();
            Interlocked.Increment(ref artistAlbumsEpoch);
            searchDebounce?.Cancel();
            SearchText = string.Empty;
            activeGroupKind = expectedKind;
            activeGroupKey = expectedKey;
            groupPresentation = null;
            if (!returnsToArtist)
            {
                parentArtist = null;
                parentArtistLabel = null;
                // Keep the mainline's immediate cached artist-list return while
                // its fresh read is pending. Album-root cards use their own fence.
                if (expectedKind != "album" && TryHydrateGroupSummaryFromDisk(library, expectedKind) &&
                    groupSummaryCache.TryGetValue((library, expectedKind), out var cached))
                    ApplyFilteredGroupList(cached, expectedKind);
                else if (expectedKind == "album" && TryHydrateAlbumYearSummaryFromDisk(library) &&
                    ApplyCachedAlbumYearSummaryIfAvailable())
                    RaiseAlbumYearProperties();
                else if (Groups.Count > 0 && Groups[0].Kind != expectedKind)
                {
                    Groups.Clear();
                    TotalCount = 0;
                }
            }
            PageTitle = parentArtist is not null ? parentArtistLabel ?? parentArtist
                : ViewTitle(activeGroupKind == "artist" ? "artists" : "albums");
            RaisePropertyChanged(nameof(IsGroupListVisible));
            RaisePropertyChanged(nameof(IsInsideGroup));
            InvalidateTrackNavigation();
            applied.TrySetResult(true);
        });
        try { if (!await applied.Task.WaitAsync(activeLifetime?.Token ?? CancellationToken.None)) return; }
        catch (OperationCanceledException) when (closing || activeLifetime?.IsCancellationRequested == true) { return; }
        if (closing || !IsConnected || activeClient != client || !ReferenceEquals(lifetime, activeLifetime) ||
            !IsAlbumYearNavigationCurrent(appliedNavigation) || library != ActiveLibraryId || collection != ActiveCollectionRef ||
            expectedKind != activeGroupKind || expectedKey != activeGroupKey) return;

        if (IsArtistDetail)
        {
            var artist = activeGroupKey;
            await LoadFirstPageAsync();
            if (activeClient != client || !ReferenceEquals(lifetime, activeLifetime) ||
                !IsAlbumYearNavigationCurrent(appliedNavigation) || !IsArtistDetail || activeGroupKey != artist || ActiveLibraryId != library) return;
        }
        else if ((expectedKind == "album" && IsAlbumYearSummaryCurrent(library)) ||
                 (expectedKind != "album" && IsGroupSummaryCurrent(library, expectedKind)))
        {
            RetirePendingGroupRead();
            return;
        }
        await LoadGroupSummaryAsync();
    }
    private async Task SelectCollectionInternalAsync(string libraryId, string? collectionRef, string title)
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("MainViewModel.Catalog.SelectCollectionInternalAsync");
        if (!await ApplyAlbumYearNavigationAsync(() =>
        {
            linkedGroupReturn = null;
            if (ActiveLibraryId != libraryId || ActiveCollectionRef != collectionRef || activeGroupKind is not null)
            {
                searchDebounce?.Cancel();
                SearchText = string.Empty;
            }
            ActiveLibraryId = libraryId;
            ActiveCollectionRef = collectionRef;
            SortOption = collectionSorting.Resolve(collectionRef);
            PageTitle = title;
            parentArtist = null;
            parentArtistLabel = null;
            groupPresentation = null;
            activeGroupKind = null;
            activeGroupKey = null;
            // Keep the hidden group containers alive for a return to this browser.
            RaisePropertyChanged(nameof(IsGroupListVisible));
            RaisePropertyChanged(nameof(IsInsideGroup));
            InvalidateTrackNavigation();
            // Navigation is usable as soon as its local destination is known.
            // Optional counts must not gate the All Songs entry or its selection.
            NavigationChanged?.Invoke();
        })) return;

        await Task.WhenAll(RefreshNavigationAsync(), LoadFirstPageAsync());
    }

    private async Task SelectGroupViewInternalAsync(string groupKind, string title)
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("MainViewModel.Catalog.SelectGroupViewInternalAsync");
        void EnterGroupView()
        {
            linkedGroupReturn = null;
            if (IsRemoteMode) CloseRemote();
            var targetCollectionRef = $"view:{groupKind}s";
            if (ActiveCollectionRef != targetCollectionRef || activeGroupKey is not null)
            {
                searchDebounce?.Cancel();
                SearchText = string.Empty;
            }
            ActiveCollectionRef = targetCollectionRef;
            SortOption = collectionSorting.Resolve(ActiveCollectionRef);
            PageTitle = title;
            parentArtist = null;
            parentArtistLabel = null;
            groupPresentation = null;
            activeGroupKind = groupKind;
            activeGroupKey = null;
            if (groupKind == "album" && TryHydrateAlbumYearSummaryFromDisk(ActiveLibraryId) &&
                ApplyCachedAlbumYearSummaryIfAvailable())
            {
            }
            else if (groupKind != "album" && TryHydrateGroupSummaryFromDisk(ActiveLibraryId, groupKind) &&
                groupSummaryCache.TryGetValue((ActiveLibraryId, groupKind), out var cached))
            {
                ApplyFilteredGroupList(cached, groupKind);
            }
            else if (Groups.Count > 0 && Groups[0].Kind != groupKind)
            {
                Groups.Clear();
                TotalCount = 0;
            }
            RaisePropertyChanged(nameof(IsGroupListVisible));
            RaisePropertyChanged(nameof(IsInsideGroup));
            InvalidateTrackNavigation();
        }

        if (groupKind == "album" && !IsRemoteMode && activeGroupKind == "artist" && IsConnected &&
            !TryHydrateAlbumYearSummaryFromDisk(ActiveLibraryId))
        {
            // Keep the artist view intact until the album read can publish the destination in one UI turn.
            await LoadAlbumYearSummaryAsync(EnterGroupView);
            if (IsAlbumYearView) await RefreshNavigationAsync();
            return;
        }

        if (!await ApplyAlbumYearNavigationAsync(() =>
        {
            EnterGroupView();
            NavigationChanged?.Invoke();
        })) return;
        var summaryCurrent = groupKind == "album"
            ? IsAlbumYearSummaryCurrent(ActiveLibraryId)
            : IsGroupSummaryCurrent(ActiveLibraryId, groupKind);
        if (summaryCurrent)
        {
            RetirePendingGroupRead();
            await RefreshNavigationAsync();
        }
        else
            await Task.WhenAll(RefreshNavigationAsync(), LoadGroupSummaryAsync());
        var currentLibrary = ActiveLibraryId;
        if (groupKind == "artist" && activeGroupKind == "artist" && CanImport &&
            !string.IsNullOrEmpty(currentLibrary) && !HasCheckedBrowseMetadata(currentLibrary))
        {
            var outcome = await RunImportAsync("desktop_catalog_refresh_browse_metadata", new { libraryId = currentLibrary },
                Services.Localization.Get("import.artists.refresh"), quietWhenNoChanges: true);
            if (outcome == ImportOutcome.Succeeded)
                MarkBrowseMetadataChecked(currentLibrary);
        }
    }

    internal sealed record CatalogLocation(string Library, string? Collection, string Title, string? Kind,
        string? Key, string? Artist, string? ArtistLabel, string Search, string Filter, string Sort,
        LinkedGroupReturn? Previous);
    internal sealed record LinkedGroupReturn(string Kind, string Key, CatalogLocation Origin);
    private LinkedGroupReturn? linkedGroupReturn;
    private bool AtLinkedGroup => linkedGroupReturn is { } link &&
        link.Kind == activeGroupKind && link.Key == activeGroupKey;

    internal CatalogLocation CaptureCatalogLocation() => new(ActiveLibraryId, ActiveCollectionRef, PageTitle,
        activeGroupKind, activeGroupKey, parentArtist, parentArtistLabel, SearchText, TypeFilter, SortOption,
        linkedGroupReturn);

    internal async Task RestoreCatalogLocationAsync(CatalogLocation origin)
    {
        if (client is null || !IsConnected || closing) return;
        var library = libraries.FirstOrDefault(item => item.Id == origin.Library);
        if (library?.IsLocked == true || library is null && ActiveLibraryId != origin.Library) return;
        if (origin.Collection?.StartsWith("playlist:", StringComparison.Ordinal) == true &&
            !playlists.Any(p => !p.IsLocked && p.LibraryId == origin.Library && $"playlist:{p.Id}" == origin.Collection))
        {
            await SelectLibraryAsync(origin.Library);
            return;
        }
        if (!await ApplyAlbumYearNavigationAsync(() =>
        {
            searchDebounce?.Cancel();
            Interlocked.Increment(ref artistAlbumsEpoch);
            groupPresentation = null;
            ActiveLibraryId = origin.Library;
            ActiveCollectionRef = origin.Collection;
            activeGroupKind = origin.Kind;
            activeGroupKey = origin.Key;
            parentArtist = origin.Artist;
            parentArtistLabel = origin.ArtistLabel;
            linkedGroupReturn = origin.Previous;
            SearchText = origin.Search;
            TypeFilter = origin.Filter;
            SortOption = origin.Sort;
            PageTitle = origin.Title;
            RaisePropertyChanged(nameof(IsGroupListVisible));
            RaisePropertyChanged(nameof(IsInsideGroup));
            InvalidateTrackNavigation();
            NavigationChanged?.Invoke();
        })) return;
        if (IsGroupListVisible) await LoadGroupSummaryAsync();
        else if (IsArtistDetail) await Task.WhenAll(LoadFirstPageAsync(), LoadGroupSummaryAsync());
        else await LoadFirstPageAsync();
    }
}
