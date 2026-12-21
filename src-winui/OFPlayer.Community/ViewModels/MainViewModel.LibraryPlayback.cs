using OFPlayer.WinUI.Core.Playback;
using OFPlayer_WinUI.Models;

namespace OFPlayer_WinUI.ViewModels;

public sealed partial class MainViewModel
{
    public async Task PlayTrackAsync(TrackQueryRow row)
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("MainViewModel.PlayTrackAsync");
        if (client is null || IsLoadingPage || savingTrackOrder || trackDragActive) return;

        var sourceCollection = ActiveCollectionRef;
        var sourceLibrary = ActiveLibraryId;
        IReadOnlyList<string> queue = sourceCollection == "view:current-queue" ? currentQueueTrackIds
            : currentCollectionTrackIds.Count > 0
            ? currentCollectionTrackIds
            : new[] { row.Id };

        try
        {
            if (await OfferMissingFileRecoveryAsync(row)) return;
            await StartLibraryPlaybackAsync(queue, row.Id, sourceCollection, sourceLibrary);
        }
        catch (Exception error)
        {
            ReportCommandError(error);
        }
    }

    public async Task PlayRowsAsync(IReadOnlyList<TrackQueryRow> rows)
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("MainViewModel.PlayRowsAsync");
        if (client is null || rows.Count == 0) return;

        var trackIds = rows.Select(row => row.Id).ToArray();
        var sourceCollection = ActiveCollectionRef;
        var sourceLibrary = ActiveLibraryId;

        try
        {
            await StartLibraryPlaybackAsync(trackIds, null, sourceCollection, sourceLibrary);
        }
        catch (Exception error)
        {
            ReportCommandError(error);
        }
    }

    public async Task PlayAllAsync()
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("MainViewModel.PlayAllAsync");
        if (client is null || savingTrackOrder || trackDragActive) return;

        var sourceCollection = ActiveCollectionRef;
        var sourceLibrary = ActiveLibraryId;
        try
        {
            var idsResult = activeGroupKey is null
                ? await client.SendAsync(
                    "desktop_catalog_query_collection_tracks",
                    new
                    {
                        activeLibrary = ActiveLibraryId,
                        activeCollectionRef = ActiveCollectionRef,
                        searchQuery = searchText,
                        typeFilter = typeFilter,
                        sortOption = sortOption,
                        offset = 0,
                        limit = 1,
                        includeTrackIds = true,
                    },
                    CancellationToken.None)
                : await client.SendAsync(
                    "desktop_catalog_query_group_tracks",
                    new
                    {
                        groupKind = activeGroupKind,
                        groupKey = activeGroupKey,
                        activeLibrary = ActiveLibraryId,
                        searchQuery = searchText,
                        typeFilter = typeFilter,
                        sortOption = sortOption,
                        offset = 0,
                        limit = 1,
                        includeTrackIds = true,
                    },
                    CancellationToken.None);
            var page = TrackQueryPage.FromJson(idsResult);
            if (page.TrackIds.Count == 0) return;
            await StartLibraryPlaybackAsync(page.TrackIds, null, sourceCollection, sourceLibrary);
        }
        catch (Exception error)
        {
            ReportCommandError(error);
        }
    }

    private long libraryPlaybackRequest;

    private async Task StartLibraryPlaybackAsync(IReadOnlyList<string> ids, string? selected,
        string? collection, string library)
    {
        await libraryQueueChange.WaitAsync();
        try
        {
            await queueEditCompletion;
            var activeClient = client;
            if (closing || activeClient is null || ids.Count == 0) return;
            var request = ++libraryPlaybackRequest;
            var queueView = collection == "view:current-queue";
            if (queueView && selected is not null)
            {
                ids = currentQueueTrackIds;
                if (!ids.Contains(selected, StringComparer.Ordinal)) return;
            }
            if (ids.Count == 0) return;

            var startNewShuffle = shuffleEnabled && (selected is null || !queueView);
            var order = startNewShuffle ? PlaybackOrder.CreateShuffled(ids, selected) : null;
            var queue = order ?? ids;
            var first = selected ?? queue[0];

            void OnQueueAccepted(SessionQueueInfo info)
            {
                if (request != libraryPlaybackRequest || info.CurrentTrackId != first) return;
                if (order is not null && shuffleEnabled && info.QueueTrackIds.Count > 0)
                {
                    unshuffledQueueOrder = queueView && unshuffledQueueOrder is { } original
                        ? ShuffleQueueOrder.RestoreOrder(original, ids) : ids.ToArray();
                    _ = SaveShuffleQueuePreferenceAsync();
                }
                if (!queueView)
                {
                    playbackCollectionRef = collection;
                    playbackLibraryId = library;
                }
            }

            var result = await activeClient.SendAsync("playback_session_select_track",
                new { trackId = first, queueTrackIds = queue, autoplay = true }, CancellationToken.None);
            if (activeClient != client) return;
            ApplyCommandResult(result, OnQueueAccepted);
        }
        finally
        {
            libraryQueueChange.Release();
        }
    }
}
