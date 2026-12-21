using System.Text.Json;
using Microsoft.UI.Xaml;
using OFPlayer.WinUI.Core.Immersive;
using OFPlayer_WinUI.Models;
using OFPlayer_WinUI.Services;
using OFPlayer_WinUI.ViewModels;

namespace OFPlayer_WinUI.Views.Immersive;

/// <summary>
/// Direct in-process <see cref="MainViewModel"/> queue snapshot, debounced search,
/// cover preview loading, and play/queue-next mutations for <see cref="ImmersiveUpNextLayer"/>.
/// </summary>
public sealed partial class ImmersiveUpNextLayer
{
    private void ScheduleRefresh()
    {
        refreshTimer.Stop();
        refreshTimer.Start();
    }

    private async Task RefreshAsync()
    {
        var vm = viewModel ?? MainViewModel.Active;
        if (vm is null) return;
        var epoch = ++snapshotEpoch;
        try
        {
            var canBrowse = vm.CanBrowseLocalQueue;
            var canEditQueue = vm.CanEditLocalQueue;
            var upcoming = canBrowse ? vm.ReadUpcomingTracks(UpNextLimit) : null;
            var tracks = upcoming is not null ? await ReadTracksAsync(vm, upcoming.TrackIds) : [];
            if (disposed || epoch != snapshotEpoch) return;

            var nextTotal = upcoming?.Total ?? 0;
            var changed = available != canBrowse || canEdit != canEditQueue || upNextTotal != nextTotal || !SameTrackList(upNextTracks, tracks);
            available = canBrowse;
            canEdit = canEditQueue;
            upNextTracks = tracks;
            upNextTotal = nextTotal;

            LayerRoot.Visibility = available ? Visibility.Visible : Visibility.Collapsed;
            if (!available) ClosePanel(animate: false);
            if (!changed) return;
            RenderPeek();
            if (open) RenderPanel();
            UpdateLayoutMetrics(animateCat: false);
            UpdateCatVisual();
        }
        catch (Exception error)
        {
            PreviewLog.Write($"immersive up-next refresh failed: {error.GetType().Name}: {error.Message}");
        }
    }

    private static bool SameTrackList(UpNextTrack[] a, UpNextTrack[] b)
    {
        if (a.Length != b.Length) return false;
        for (var i = 0; i < a.Length; i++)
            if (a[i] != b[i]) return false;
        return true;
    }

    private static async Task<UpNextTrack[]> ReadTracksAsync(MainViewModel vm, IReadOnlyList<string> ids)
    {
        if (ids.Count == 0 || vm.HostClientForBridge is not { } client) return [];
        using var slots = new SemaphoreSlim(RowLookupConcurrency);
        var tasks = ids.Select(async id =>
        {
            await slots.WaitAsync();
            try
            {
                var track = await client.SendAsync("desktop_catalog_get_track", new { trackId = id, includeArtwork = false }, CancellationToken.None);
                if (track.ValueKind != JsonValueKind.Object) return null;
                var row = TrackQueryRow.FromJson(track);
                return new UpNextTrack(row.Id, string.IsNullOrEmpty(row.Title) ? row.Id : row.Title, row.Artist, row.Album, row.DurationSeconds);
            }
            catch { return null; }
            finally { slots.Release(); }
        }).ToArray();
        return (await Task.WhenAll(tasks)).OfType<UpNextTrack>().ToArray();
    }

    private void OnQueryChanged(string nextQuery)
    {
        query = nextQuery;
        RestartSearch();
    }

    private void OnScopeChanged(UpNextScope nextScope)
    {
        if (scope == nextScope) return;
        scope = nextScope;
        RestartSearch();
    }

    private void RestartSearch()
    {
        searchTimer.Stop();
        searchEpoch++;
        var trimmed = query.Trim();
        selectedIndex = trimmed.Length > 0 ? 0 : null;
        if (trimmed.Length == 0)
        {
            searchResults = [];
            resultQuery = string.Empty;
            resultTotal = 0;
            libraryTotal = 0;
            searching = false;
            RenderPanel();
            return;
        }

        searching = true;
        RenderPanel();
        searchTimer.Start();
    }

    private async Task RunSearchAsync(int epoch, string trimmed, UpNextScope target)
    {
        var vm = viewModel ?? MainViewModel.Active;
        if (vm is null || trimmed.Length == 0) return;
        try
        {
            var foundTask = QueryScopeAsync(vm, trimmed, target, SearchLimit);
            var libTask = target == UpNextScope.Queue ? QueryScopeAsync(vm, trimmed, UpNextScope.Library, 1) : null;
            var found = await foundTask;
            var lib = libTask is not null ? await libTask : found;
            if (disposed || epoch != searchEpoch) return;

            searchResults = found.Tracks;
            resultQuery = trimmed;
            resultTotal = found.Total;
            libraryTotal = lib.Total;
        }
        catch
        {
            if (disposed || epoch != searchEpoch) return;
            searchResults = [];
            resultTotal = 0;
            libraryTotal = 0;
            ShowToast(Localization.Get("upNext.searchFailed"), error: true);
        }
        finally
        {
            if (!disposed && epoch == searchEpoch)
            {
                searching = false;
                var rows = CurrentRows();
                selectedIndex = ImmersiveUpNextSearch.SettleSelection(selectedIndex, rows.Length, query.Trim().Length > 0);
                RenderPanel();
            }
        }
    }

    private static async Task<(int Total, UpNextTrack[] Tracks)> QueryScopeAsync(MainViewModel vm, string text, UpNextScope target, int limit)
    {
        if (!vm.CanBrowseLocalQueue || vm.HostClientForBridge is not { } client) return (0, []);
        var library = target == UpNextScope.Library;
        var result = await client.SendAsync("desktop_catalog_query_collection_tracks", new
        {
            activeLibrary = vm.ActiveLibraryId.Length > 0 ? vm.ActiveLibraryId : null,
            activeCollectionRef = library ? vm.AllTracksCollectionRef : "view:current-queue",
            searchQuery = text,
            typeFilter = string.Empty,
            sortOption = library ? "title" : "manual",
            offset = 0,
            limit,
            includeTrackIds = false,
        }, CancellationToken.None);
        var page = TrackQueryPage.FromJson(result);
        var rows = page.Rows.Select(r => new UpNextTrack(r.Id, string.IsNullOrEmpty(r.Title) ? r.Id : r.Title, r.Artist, r.Album, r.DurationSeconds)).ToArray();
        return (page.TotalCount, rows);
    }

    private UpNextTrack[] CurrentRows()
    {
        if (query.Trim().Length > 0) return ImmersiveUpNextSearch.RankTracks(searchResults, resultQuery);
        return scope == UpNextScope.Queue ? upNextTracks : [];
    }

    private void OnSelectionMoved(int delta)
    {
        var count = CurrentRows().Length;
        selectedIndex = ImmersiveUpNextSearch.StepSelection(selectedIndex, count, delta);
        Panel.UpdateSelection(selectedIndex, scrollIntoView: true);
    }

    private async Task RunTrackActionAsync(UpNextTrack track, Func<string, Task<bool>> action, string doneKey, string refusedKey)
    {
        if (pendingTrackId is not null || viewModel is null) return;
        pendingTrackId = track.Id;
        RenderPanel();
        try
        {
            var ok = await action(track.Id);
            ShowToast(ok ? Localization.Format(doneKey, ("title", track.Title)) : Localization.Get(refusedKey), error: !ok);
        }
        catch
        {
            ShowToast(Localization.Get("upNext.actionFailed"), error: true);
        }
        finally
        {
            pendingTrackId = null;
            RenderPanel();
            _ = RefreshAsync();
        }
    }

    private void ShowToast(string message, bool error)
    {
        toastTimer.Stop();
        toast = (message, error);
        RenderPanel();
        toastTimer.Start();
    }

    private async Task LoadPeekCoverAsync(string trackId)
    {
        var vm = viewModel ?? MainViewModel.Active;
        if (vm is null) return;
        try
        {
            var artwork = await vm.LoadRowArtworkAsync(trackId);
            if (disposed || !string.Equals(peekCoverTrackId, trackId, StringComparison.Ordinal)) return;
            if (string.IsNullOrWhiteSpace(artwork))
            {
                PeekCoverImage.Source = null;
                PeekCoverImage.Visibility = Visibility.Collapsed;
                return;
            }
            await ArtworkLoader.ApplyAsync(PeekCoverImage, artwork);
            if (string.Equals(peekCoverTrackId, trackId, StringComparison.Ordinal))
                PeekCoverImage.Visibility = PeekCoverImage.Source is not null ? Visibility.Visible : Visibility.Collapsed;
        }
        catch { }
    }
}
