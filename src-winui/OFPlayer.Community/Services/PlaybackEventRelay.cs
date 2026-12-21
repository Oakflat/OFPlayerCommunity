using System.Text.Json;

namespace OFPlayer_WinUI.Services;

/// <summary>
/// Rebroadcasts playback snapshots from the host event loop to native WinUI surfaces.
/// The main view model owns queue and clock semantics.
/// </summary>
internal static class PlaybackEventRelay
{
    public static event Action<JsonElement>? PlaybackChanged;
    public static event Action<JsonElement, long>? MeterChanged;

    public static void PublishMeter(JsonElement frame, long sequence) => MeterChanged?.Invoke(frame, sequence);

    public static void Publish(JsonElement snapshot)
    {
        PlaybackChanged?.Invoke(snapshot);
    }
}
