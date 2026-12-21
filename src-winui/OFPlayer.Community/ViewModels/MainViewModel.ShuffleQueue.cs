using System.Text.Json;
using OFPlayer.WinUI.Core;
using OFPlayer.WinUI.Core.Playback;
using OFPlayer_WinUI.Services;

namespace OFPlayer_WinUI.ViewModels;

public sealed partial class MainViewModel
{
    private readonly SemaphoreSlim libraryQueueChange = new(1);
    private IReadOnlyList<string>? unshuffledQueueOrder;

    private IReadOnlyList<string> GetPlaybackQueueOrder() => currentQueueTrackIds;

    private void LoadShuffleQueuePreference(JsonElement preferences)
    {
        unshuffledQueueOrder = shuffleEnabled ? ReadStringList(preferences, "unshuffledQueueOrder") : null;
        if (shuffleEnabled && unshuffledQueueOrder is { Count: 0 } && currentQueueTrackIds.Count > 0)
        {
            // Existing profiles stored the mode but kept their queue in collection order.
            shuffleEnabled = false;
            _ = ChangeLocalPlaybackModeAsync((repeat, _) => (repeat, true));
        }
    }

    private Task SaveShuffleQueuePreferenceAsync() => PersistPreferencesAsync(new
    {
        repeatMode,
        shuffleEnabled,
        unshuffledQueueOrder,
    });

    private async Task ChangeLocalPlaybackModeAsync(Func<string, bool, (string Repeat, bool Shuffle)> change)
    {
        await libraryQueueChange.WaitAsync();
        try
        {
            await queueEditCompletion;
            if (closing) return;
            var (repeat, shuffle) = change(repeatMode, shuffleEnabled);
            if (repeat == repeatMode && shuffle == shuffleEnabled) return;

            var shuffleChanged = shuffle != shuffleEnabled;
            if (shuffleChanged)
            {
                if (IsConnected && playback.ActiveTrackId != "external" &&
                    currentQueueTrackIds.Count > 0 && client is { } activeClient)
                {
                    if (savingTrackOrder || trackDragActive) return;
                    var original = currentQueueTrackIds;
                    var restored = unshuffledQueueOrder ?? original;
                    var next = shuffle ? PlaybackOrder.CreateShuffled(original, playback.ActiveTrackId)
                        : ShuffleQueueOrder.RestoreOrder(restored, original);
                    if (!original.SequenceEqual(next))
                        await ReplaceQueueForShuffleAsync(activeClient, next);
                    if (closing || activeClient != client) return;
                    unshuffledQueueOrder = shuffle ? original : null;
                }
                else if (!shuffle)
                {
                    unshuffledQueueOrder = null;
                }
            }

            (repeatMode, shuffleEnabled) = (repeat, shuffle);
            RaisePlaybackMode();
            playbackQueueVersion++;
            PublishWebPlayback();
            if (shuffleChanged) await SaveShuffleQueuePreferenceAsync();
            else await PersistPreferencesAsync(new { repeatMode });
        }
        catch (Exception error)
        {
            ReportCommandError(error);
        }
        finally
        {
            libraryQueueChange.Release();
        }
    }

    private async Task ReplaceQueueForShuffleAsync(NativeHostClient owner, IReadOnlyList<string> ids)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        queueEditCompletion = completion.Task;
        editingQueue = true;
        RaisePropertyChanged(nameof(IsEditingQueue));
        try
        {
            SessionQueueInfo info;
            try
            {
                info = SessionQueueInfo.FromJson(await owner.SendAsync(
                    "playback_session_set_queue", new { trackIds = ids }, CancellationToken.None));
            }
            catch (HostRequestTimeoutException)
            {
                info = SessionQueueInfo.FromJson(await owner.SendAsync(
                    "playback_session_snapshot", null, CancellationToken.None));
                await ApplyQueueOnUiAsync(owner, () => ApplySessionQueue(info));
                if (!info.QueueTrackIds.SequenceEqual(ids)) throw;
                return;
            }
            await ApplyQueueOnUiAsync(owner, () => ApplySessionQueue(info));
        }
        finally
        {
            editingQueue = false;
            RaisePropertyChanged(nameof(IsEditingQueue));
            completion.TrySetResult();
        }
    }
}
