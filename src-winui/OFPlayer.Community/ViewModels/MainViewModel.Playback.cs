using System.Text.Json;
using OFPlayer.WinUI.Core.Playback;
using OFPlayer_WinUI.Models;
using OFPlayer_WinUI.Services;

namespace OFPlayer_WinUI.ViewModels;

/// <summary>
/// Local playback orchestration: repeat/shuffle order, queue-correct selection,
/// current-track detail (cover + technical metadata), volume memory and output-device management.
/// </summary>
public sealed partial class MainViewModel
{
    private string repeatMode = PlaybackOrder.RepeatAll;
    private bool shuffleEnabled;
    private TrackDetail? currentTrackDetail;
    private readonly Dictionary<string, TrackDetail> trackDetailCache = new();
    private PlaybackOutputDevicesSnapshot outputDevices = PlaybackOutputDevicesSnapshot.Empty;
    private bool isDetailsOpen = true;

    public string RepeatMode => repeatMode;
    public bool ShuffleEnabled => shuffleEnabled;

    public TrackDetail? CurrentTrackDetail
    {
        get => currentTrackDetail?.Id == playback.ActiveTrackId ? currentTrackDetail : null;
        private set => SetProperty(ref currentTrackDetail, value);
    }

    public IReadOnlyList<PlaybackOutputDevice> OutputDevices => outputDevices.Devices;
    public string? ActiveOutputDeviceId => outputDevices.ActiveDeviceId;

    public bool IsDetailsOpen
    {
        get => isDetailsOpen;
        set => SetProperty(ref isDetailsOpen, value);
    }

    public string RepeatPolicyStatus => string.Empty;
    public string ShuffleLabel => Localization.Get(ShuffleEnabled ? "player.shuffle.on" : "player.shuffle.off");
    public string RepeatModeLabel => Localization.Get(
        RepeatMode == PlaybackOrder.RepeatOne ? "player.repeat.one"
        : RepeatMode == PlaybackOrder.RepeatAll ? "player.repeat.all"
        : "player.repeat.off");

    public void ToggleShuffle() => _ = ChangeLocalPlaybackModeAsync((repeat, shuffle) => (repeat, !shuffle));

    public void CycleRepeatMode()
    {
        static string NextRepeat(string repeat) => repeat switch
        {
            PlaybackOrder.RepeatAll => PlaybackOrder.RepeatOne,
            PlaybackOrder.RepeatOne => PlaybackOrder.RepeatNone,
            _ => PlaybackOrder.RepeatAll,
        };
        _ = ChangeLocalPlaybackModeAsync((repeat, shuffle) => (NextRepeat(repeat), shuffle));
    }

    private void RaisePlaybackMode()
    {
        RaisePropertyChanged(nameof(RepeatMode));
        RaisePropertyChanged(nameof(ShuffleEnabled));
        RaisePropertyChanged(nameof(ShuffleLabel));
        RaisePropertyChanged(nameof(RepeatModeLabel));
        RaisePropertyChanged(nameof(PlayModeLabel));
    }

    public string PlayModeLabel => Localization.Get(
        ShuffleEnabled
            ? "player.mode.shuffle"
            : RepeatMode switch
            {
                PlaybackOrder.RepeatOne => "player.mode.repeatOne",
                PlaybackOrder.RepeatNone => "player.mode.inOrder",
                _ => "player.mode.repeatAll",
            });

    public bool OutputUsesSystemDefault => outputDevices.PrefersSystemDefault ||
        string.IsNullOrEmpty(outputDevices.ActiveDeviceName);

    public string OutputDeviceLabel => OutputUsesSystemDefault
        ? Localization.Get("player.output.system")
        : outputDevices.ActiveDeviceName!;

    public void CyclePlayMode()
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("MainViewModel.Playback.CyclePlayMode");
        _ = ChangeLocalPlaybackModeAsync(PlaybackModeCycle.Next);
    }

    private string? ResolveOrderTrackId(int step, string reason, string? endedTrack = null) =>
        PlaybackOrder.Resolve(GetPlaybackQueueOrder(), endedTrack ?? playback.ActiveTrackId,
            repeatMode, step, reason);

    private async Task PlaySkipAsync(int step, string reason, string? endedTrack = null)
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("MainViewModel.Playback.PlaySkipAsync");
        await queueEditCompletion;
        if (endedTrack is not null && endedTrack != playback.ActiveTrackId) return;
        if (client is null) return;

        var nextTrackId = ResolveOrderTrackId(step, reason, endedTrack);
        if (nextTrackId is null)
        {
            if (reason == PlaybackOrder.ReasonEnded)
                await RunPlaybackCommandAsync("playback_session_pause", new { });
            return;
        }

        try
        {
            var result = await client.SendAsync(
                "playback_session_select_track",
                new { trackId = nextTrackId, autoplay = true },
                CancellationToken.None);
            ApplyCommandResult(result);
        }
        catch (Exception error)
        {
            ReportCommandError(error);
        }
    }

    private async Task PlayPreviousInternalAsync()
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("MainViewModel.Playback.PlayPreviousInternalAsync");
        if (playback.PositionSeconds > 3 && playback.ActiveTrackId is not null)
        {
            await SeekAsync(0);
            return;
        }
        await PlaySkipAsync(-1, PlaybackOrder.ReasonUser);
    }

    public string PlaybackTitle => currentTrackDetail is { } detail && detail.Id == playback.ActiveTrackId
        ? detail.Title
        : FindLoadedTrack(playback.ActiveTrackId)?.Title
            ?? (playback.ActiveTrackId == "external" && !string.IsNullOrEmpty(externalPlaybackLabel)
                ? externalPlaybackLabel : Localization.Get(IsConnected ? "player.idle" : "player.notReady"));

    public string PlaybackArtist => currentTrackDetail is { } detail && detail.Id == playback.ActiveTrackId
        ? detail.Artist : FindLoadedTrack(playback.ActiveTrackId)?.Artist ?? string.Empty;

    public string? PlaybackArtwork => currentTrackDetail is { } detail && detail.Id == playback.ActiveTrackId
        ? detail.Artwork : FindLoadedTrack(playback.ActiveTrackId)?.ArtworkPath;

    private string BuildPlaybackLabel()
    {
        var detail = currentTrackDetail;
        if (detail is not null && detail.Id == playback.ActiveTrackId)
        {
            var artistPart = string.IsNullOrEmpty(detail.Artist) ? string.Empty : $" · {detail.Artist}";
            return $"{detail.Title}{artistPart} · {TimeSpan.FromSeconds(playback.PositionSeconds):m\\:ss}";
        }

        var row = FindLoadedTrack(playback.ActiveTrackId);
        if (row is null)
        {
            if (!string.IsNullOrEmpty(externalPlaybackLabel) &&
                string.Equals(playback.ActiveTrackId, "external", StringComparison.Ordinal))
            {
                return $"{externalPlaybackLabel} · {TimeSpan.FromSeconds(playback.PositionSeconds):m\\:ss}";
            }
            return Localization.Get(IsConnected ? "player.idle" : "player.notReady");
        }
        return $"{row.Title} · {TimeSpan.FromSeconds(playback.PositionSeconds):m\\:ss}";
    }

    public async Task LoadCurrentTrackDetailAsync(string trackId)
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("MainViewModel.Playback.LoadCurrentTrackDetailAsync");
        var activeClient = client;
        if (activeClient is null || string.IsNullOrEmpty(trackId)) return;

        if (trackDetailCache.TryGetValue(trackId, out var cached))
        {
            post(() =>
            {
                if (playback.ActiveTrackId == trackId)
                {
                    var liveFavorite = FindLoadedTrack(trackId)?.Favorite ?? cached.IsFavorite;
                    var synced = cached.IsFavorite == liveFavorite ? cached : cached with { IsFavorite = liveFavorite };
                    trackDetailCache[trackId] = synced;
                    CurrentTrackDetail = synced;
                    RaisePropertyChanged(nameof(CanFavoriteInspectorTrack));
                    RaisePropertyChanged(nameof(InspectorTrackIsFavorite));
                }
            });
            return;
        }

        try
        {
            var result = await activeClient.SendAsync(
                "desktop_catalog_get_track",
                new { trackId, includeArtwork = true },
                CancellationToken.None);

            if (result.ValueKind != JsonValueKind.Object) return;

            var detail = TrackDetail.FromJson(result);
            trackDetailCache[trackId] = detail;
            if (trackDetailCache.Count > 8)
                trackDetailCache.Remove(trackDetailCache.Keys.First());

            post(() =>
            {
                if (playback.ActiveTrackId == trackId)
                {
                    var liveFavorite = FindLoadedTrack(trackId)?.Favorite ?? detail.IsFavorite;
                    var synced = detail.IsFavorite == liveFavorite ? detail : detail with { IsFavorite = liveFavorite };
                    trackDetailCache[trackId] = synced;
                    CurrentTrackDetail = synced;
                    RaisePropertyChanged(nameof(CanFavoriteInspectorTrack));
                    RaisePropertyChanged(nameof(InspectorTrackIsFavorite));
                }
            });
        }
        catch (Exception error)
        {
            ReportCommandError(error);
        }
    }

    public async Task RefreshOutputDevicesAsync()
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("MainViewModel.Playback.RefreshOutputDevicesAsync");
        if (client is null) return;
        try
        {
            var result = await client.SendAsync("playback_list_output_devices", null, CancellationToken.None);
            var snapshot = PlaybackOutputDevicesSnapshot.FromJson(result);
            post(() =>
            {
                outputDevices = snapshot;
                RaisePropertyChanged(nameof(OutputDevices));
                RaisePropertyChanged(nameof(OutputDeviceLabel));
            });
        }
        catch (Exception error)
        {
            ReportCommandError(error);
        }
    }

    public async Task SetOutputDeviceAsync(string? deviceId)
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("MainViewModel.Playback.SetOutputDeviceAsync");
        if (client is null) return;
        try
        {
            var result = await client.SendAsync("playback_set_output_device", new { deviceId }, CancellationToken.None);
            ApplyCommandResult(result);
            await RefreshOutputDevicesAsync();
        }
        catch (Exception error)
        {
            ReportCommandError(error);
        }
    }

    public async Task RecoverOutputAsync()
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("MainViewModel.Playback.RecoverOutputAsync");
        if (client is null) return;
        try
        {
            var result = await client.SendAsync("playback_recover_output", null, CancellationToken.None);
            ApplyCommandResult(result);
            await RefreshOutputDevicesAsync();
        }
        catch (Exception error)
        {
            ReportCommandError(error);
        }
    }

    public void ApplyPreferredVolumeToEngine()
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("MainViewModel.Playback.ApplyPreferredVolumeToEngine");
        if (client is null) return;
        var targetVolume = rememberedVolume;
        if (!rememberVolume)
        {
            targetVolume = DefaultVolume;
            rememberedVolume = DefaultVolume;
            RaisePropertyChanged(nameof(PreferredVolume));
        }
        _ = RunPlaybackCommandAsync("playback_set_volume", new { volume = targetVolume });
    }

    private static string? ReadString(JsonElement element, string field) =>
        element.ValueKind == JsonValueKind.Object &&
        element.TryGetProperty(field, out var value) &&
        value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static bool ReadBool(JsonElement element, string field, bool fallback) =>
        element.ValueKind == JsonValueKind.Object &&
        element.TryGetProperty(field, out var value)
            ? value.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                _ => fallback,
            }
            : fallback;

    private static double ReadDouble(JsonElement element, string field, double fallback) =>
        element.ValueKind == JsonValueKind.Object &&
        element.TryGetProperty(field, out var value) &&
        value.ValueKind == JsonValueKind.Number
            ? value.GetDouble()
            : fallback;
}
