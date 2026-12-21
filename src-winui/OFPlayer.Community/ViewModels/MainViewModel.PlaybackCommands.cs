using OFPlayer.WinUI.Core.Playback;

namespace OFPlayer_WinUI.ViewModels;

public sealed partial class MainViewModel
{
    public bool IsPlaying => playback.Playing;

    public bool CanPlay => IsConnected && playback.ActiveTrackId is not null;

    public bool CanSkip => CanPlay;

    public Task SeekAsync(double seconds) => RunPlaybackCommandAsync("playback_seek", new { seconds });

    public Task SetVolumeAsync(double volume) => SetVolumePersistedAsync(volume);

    private async Task RunPlaybackCommandAsync(string command, object args)
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("MainViewModel.RunPlaybackCommandAsync");
        if (client is null || !IsConnected) return;
        try
        {
            if (playback.ActiveTrackId == "external") command = command switch
            {
                "playback_session_play_current" => "playback_play_loaded",
                "playback_session_pause" => "playback_pause_loaded",
                "playback_seek" => "playback_seek_loaded",
                _ => command,
            };
            var result = await client.SendAsync(command, args, CancellationToken.None);
            ApplyCommandResult(result);
        }
        catch (Exception error) { ReportCommandError(error); }
    }

    public async Task TogglePlaybackAsync()
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("MainViewModel.TogglePlaybackAsync");
        if (client is null) return;
        try
        {
            var command = playback.ActiveTrackId == "external"
                ? playback.Playing ? "playback_pause_loaded" : "playback_play_loaded"
                : playback.Playing ? "playback_session_pause" : "playback_session_play_current";
            var result = await client.SendAsync(command, null, CancellationToken.None);
            ApplyCommandResult(result);
        }
        catch (Exception error)
        {
            ReportCommandError(error);
        }
    }

    public Task SetPlaybackPlayingAsync(bool playing) => RunPlaybackCommandAsync(
        playing ? "playback_session_play_current" : "playback_session_pause", new { });

    public Task PlayNextAsync() => PlaySkipAsync(1, PlaybackOrder.ReasonUser);

    public Task PlayPreviousAsync() => PlayPreviousInternalAsync();
}
