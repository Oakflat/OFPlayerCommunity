using OFPlayer.WinUI.Core.Playback;

namespace OFPlayer_WinUI.ViewModels;

/// <summary>
/// Up-next reading and direct picks for the immersive search panel. Only the local
/// session queue is offered: rooms, remote devices and Hub control own their queues.
/// </summary>
public sealed partial class MainViewModel
{
    public bool CanBrowseLocalQueue => IsConnected && client is not null &&
        !IsRemoteMode && playback.ActiveTrackId != "external";

    /// <summary>What skip-next would walk, honoring shuffle and repeat. UI thread only.</summary>
    public UpcomingTracks ReadUpcomingTracks(int limit) => CanBrowseLocalQueue
        ? UpcomingTracks.Resolve(GetPlaybackQueueOrder(), playback.ActiveTrackId, repeatMode, limit)
        : UpcomingTracks.Empty;

    /// <summary>The whole-library collection of the browsed library, or null to use the host default.</summary>
    public string? AllTracksCollectionRef => ActiveLibraryId.Length == 0 ? null
        : PlaylistsForLibrary(ActiveLibraryId, includeSystem: true)
            .FirstOrDefault(playlist => playlist.SystemKey == "all-tracks") is { } all ? "playlist:" + all.Id : null;

    /// <summary>
    /// Plays a track without replacing the queue: a queued track is selected in place,
    /// any other track is first inserted after the current one. Like every local pick,
    /// a peer-managed session plays it through the peer executor, never behind it.
    /// </summary>
    public async Task<bool> PlayUpNextTrackAsync(string trackId)
    {
        if (!CanBrowseLocalQueue || client is not { } activeClient) return false;
        await queueEditCompletion;
        if (!currentQueueTrackIds.Contains(trackId, StringComparer.Ordinal))
        {
            if (!CanEditLocalQueue) return false;
            await PlayTracksNextAsync([trackId]);
            if (client != activeClient || !currentQueueTrackIds.Contains(trackId, StringComparer.Ordinal)) return false;
        }

        var result = await activeClient.SendAsync("playback_session_select_track",
            new { trackId, queueTrackIds = currentQueueTrackIds, autoplay = true }, CancellationToken.None);
        if (client != activeClient) return false;
        ApplyCommandResult(result);
        return true;
    }

    /// <summary>Queues a track right after the current one; true once it is actually next.</summary>
    public async Task<bool> QueueUpNextTrackAsync(string trackId)
    {
        if (!CanEditQueueTracks([trackId])) return false;
        await PlayTracksNextAsync([trackId]);
        return ReadUpcomingTracks(1).TrackIds.FirstOrDefault() == trackId;
    }
}
