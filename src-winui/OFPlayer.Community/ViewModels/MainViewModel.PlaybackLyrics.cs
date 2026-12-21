using System.Text.Json;
using System.Text.Json.Nodes;

namespace OFPlayer_WinUI.ViewModels;

public sealed partial class MainViewModel
{
    public bool CanEditPlaybackLyrics => IsConnected && CurrentTrackDetail is not null;

    // Room catalog items carry metadata and covers, but no lyric payload. Every
    // playback surface uses this boundary so a peer ID never probes our catalog.
    public async Task<JsonElement> ResolvePlaybackLyricsAsync(string trackId, double? positionSeconds)
    {
        var result = await ResolveBasePlaybackLyricsAsync(trackId, positionSeconds);
        var offset = ResolveLyricsOffset(trackId);
        if (offset == 0 || result.ValueKind != JsonValueKind.Object) return result;
        var payload = JsonNode.Parse(result.GetRawText())!.AsObject();
        payload["playbackOffsetMs"] = offset;
        return JsonSerializer.SerializeToElement(payload);
    }

    private Task<JsonElement> ResolveBasePlaybackLyricsAsync(string trackId, double? positionSeconds)
    {
        var activeClient = client ?? throw new InvalidOperationException("Native host is disconnected.");
        return activeClient.SendAsync("lyrics_resolve_track", new { trackId, positionSeconds }, CancellationToken.None);
    }
}
