using System.Text.Json;

namespace OFPlayer_WinUI.ViewModels;

/// <summary>
/// Community Edition host bridge helpers and minimal anonymous daily activity hook.
/// </summary>
public sealed partial class MainViewModel
{
    private OFPlayer.Community.Services.DailyActivity? activity;
    private long remotePlaybackGeneration;

    private void StartDailyActivity(string root)
    {
        activity = new(root);
        activity.Record();
    }

    internal void RecordAppActivity() => activity?.Record();

    internal Task SuspendForVideoAsync() =>
        client is null ? Task.CompletedTask : client.SendAsync("playback_suspend_output", null, CancellationToken.None);

    internal async Task<JsonElement> CommunityCallAsync(string command, object? args = null) =>
        client is null ? default : await client.SendAsync(command, args, CancellationToken.None);

    internal bool UsesCurrentPlaybackPresentation(string? trackId) => trackId == "external";

    public bool IsPlaybackBuffering => IsRemoteBusy;
}
