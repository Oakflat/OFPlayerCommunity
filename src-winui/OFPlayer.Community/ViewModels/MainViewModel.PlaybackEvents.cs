using System.Text.Json;
using OFPlayer.WinUI.Core;
using OFPlayer.WinUI.Core.Catalog;
using OFPlayer.WinUI.Core.Protocol;
using OFPlayer.WinUI.Core.Playback;
using OFPlayer_WinUI.Models;
using OFPlayer_WinUI.Services;

namespace OFPlayer_WinUI.ViewModels;

public sealed partial class MainViewModel
{
    private async Task RunEventLoopAsync(NativeHostClient activeClient, CancellationToken cancellationToken)
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("MainViewModel.RunEventLoopAsync");
        try
        {
            await foreach (var hostEvent in activeClient.ReadEventsAsync(cancellationToken))
            {
                if (closing || activeClient != client) return;
                switch (hostEvent.Name)
                {
                    case "playback.state":
                        ApplyCommandResult(hostEvent.Data);
                        break;
                    case HostEvent.PlaybackChanged:
                        var snapshot = PlaybackStateSnapshot.FromJson(hostEvent.Data);
                        post(() => { if (!closing && activeClient == client) ApplyPlaybackSnapshot(snapshot); });
                        break;
                    case HostEvent.PlaybackProgress:
                        var position = hostEvent.Data.GetProperty("positionSeconds").GetDouble();
                        var duration = hostEvent.Data.GetProperty("durationSeconds").GetDouble();
                        var progressRevision = OFPlayer.WinUI.Core.Playback.PlaybackStateOrder.ReadRevision(hostEvent.Data, "revision");
                        var progressTrack = hostEvent.Data.TryGetProperty("trackId", out var progressId) && progressId.ValueKind == JsonValueKind.String
                            ? progressId.GetString() : null;
                        post(() =>
                        {
                            if (!closing && activeClient == client && playbackStateOrder.AcceptsProgress(progressRevision, progressTrack))
                            {
                                playback = playback with { PositionSeconds = position, DurationSeconds = duration };
                                RaisePropertyChanged(nameof(Playback));
                                UpdateActiveLyricLine(position);
                                PublishWebPlayback();
                            }
                        });
                        break;
                    case HostEvent.PlaybackEnded:
                        var endedTrack = hostEvent.Data.TryGetProperty("trackId", out var endedId) && endedId.ValueKind == JsonValueKind.String
                            ? endedId.GetString() : null;
                        post(() => { if (!closing && activeClient == client) _ = HandleEndedAsync(endedTrack); });
                        break;
                    case HostEvent.SessionChanged:
                        ApplyCommandResult(hostEvent.Data);
                        break;
                    case HostEvent.PlaybackMeter:
                        PlaybackEventRelay.PublishMeter(hostEvent.Data, hostEvent.Sequence);
                        break;
                    case HostEvent.ImportProgress:
                        if (hostEvent.Data.ValueKind == JsonValueKind.Object)
                            ApplyImportProgress(hostEvent.Data);
                        break;
                    case HostEvent.StorageWatchChanged:
                        if (hostEvent.Data.ValueKind == JsonValueKind.Object)
                            HandleStorageWatchEvent(hostEvent.Data);
                        break;
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested || closing)
        {
        }
        catch (Exception error)
        {
            var failure = FailureText.Capture(error, nameof(RunEventLoopAsync), notify: false);
            post(() =>
            {
                if (closing || activeClient != client) return;
                StatusKind = StatusKind.Error;
                StatusMessage = FailureText.Summary(failure);
                StatusFailureTitle = Localization.Get("status.lost");
                StatusDetail = failure.Details;
                IsConnected = false;
                ConnectButtonText = Localization.Get("common.retry");
            });
        }
    }

    private Task HandleEndedAsync(string? endedTrack)
    {
        if (endedTrack is not null && endedTrack != playback.ActiveTrackId) return Task.CompletedTask;
        return PlaySkipAsync(1, PlaybackOrder.ReasonEnded, endedTrack ?? playback.ActiveTrackId);
    }

    private void ApplyCommandResult(JsonElement result, Action<SessionQueueInfo>? queueAccepted = null)
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("MainViewModel.ApplyCommandResult");
        var resultClient = client;
        PlaybackStateSnapshot? snapshot = null;
        SessionQueueInfo? sessionInfo = null;

        if (result.ValueKind == JsonValueKind.Object)
        {
            if (result.TryGetProperty("playback", out var playbackElement))
                snapshot = PlaybackStateSnapshot.FromJson(playbackElement);
            else if (result.TryGetProperty("status", out _) && result.TryGetProperty("volume", out _))
                snapshot = PlaybackStateSnapshot.FromJson(result);

            if (result.TryGetProperty("session", out var sessionElement) && sessionElement.ValueKind == JsonValueKind.Object)
                sessionInfo = SessionQueueInfo.FromJson(sessionElement);
            else if (result.TryGetProperty("queueTrackIds", out _))
                sessionInfo = SessionQueueInfo.FromJson(result);
        }

        post(() =>
        {
            if (closing || resultClient != client) return;
            if (sessionInfo is not null && ApplySessionQueue(sessionInfo)) queueAccepted?.Invoke(sessionInfo);
            if (snapshot is not null) ApplyPlaybackSnapshot(snapshot);
        });
    }

    private void ApplyPlaybackSnapshot(PlaybackStateSnapshot snapshot)
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("MainViewModel.ApplyPlaybackSnapshot");
        if (!playbackStateOrder.TryAcceptSnapshot(snapshot.Revision, snapshot.ActiveTrackId)) return;
        var previousTrackId = playback.ActiveTrackId;
        playback = snapshot;
        if (snapshot.ActiveTrackId != previousTrackId)
        {
            RaisePropertyChanged(nameof(CanEditLocalQueue));
            if (!IsMultiSelect && selectedTrackId is not null && PlaybackSelection.FollowsPlayback(selectedTrackId, previousTrackId, snapshot.ActiveTrackId))
                _ = SetSelectedRowAsync(null);
            RaisePropertyChanged(nameof(CurrentTrackDetail));
            RaisePropertyChanged(nameof(CanFavoriteInspectorTrack));
            RaisePropertyChanged(nameof(InspectorTrackIsFavorite));
        }
        if (IsPlaying) RecordAppActivity();
        RaisePropertyChanged(nameof(Playback));
        RaisePropertyChanged(nameof(PlaybackLabel));
        RaisePropertyChanged(nameof(IsPlaying));
        RaisePropertyChanged(nameof(CanPlay));
        RaisePropertyChanged(nameof(CanSkip));
        RaisePropertyChanged(nameof(IsPlaybackBuffering));

        var externalActive = string.Equals(snapshot.ActiveTrackId, "external", StringComparison.Ordinal);
        if (!externalActive && snapshot.ActiveTrackId is not null && snapshot.ActiveTrackId != previousTrackId)
        {
            externalPlaybackLabel = string.Empty;
            _ = LoadCurrentTrackDetailAsync(snapshot.ActiveTrackId);
            if (IsLyricsVisible)
                _ = ReloadLyricsAsync(snapshot.PositionSeconds);
        }

        UpdateActiveLyricLine(snapshot.PositionSeconds);
        UpdateActiveRow(snapshot.ActiveTrackId);
        PublishWebPlayback();
    }

    private void PublishWebPlayback()
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("MainViewModel.PublishWebPlayback");
        PlaybackEventRelay.Publish(JsonSerializer.SerializeToElement(new
        {
            status = playback.Status,
            activeTrackId = playback.ActiveTrackId,
            currentTime = Playback.PositionSeconds,
            duration = playback.DurationSeconds,
            volume = playback.Volume,
            queueVersion = playbackQueueVersion,
        }));
    }
}
