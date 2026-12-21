using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using OFPlayer.WinUI.Core;
using OFPlayer_WinUI.Models;
using OFPlayer_WinUI.Services;

namespace OFPlayer_WinUI.ViewModels;

public sealed partial class MainViewModel
{
    private readonly ConditionalWeakTable<TrackQueryRow, Task> albumTrackNumbers = new();
    private readonly SemaphoreSlim albumNumberRequests = new(4);

    private bool ShowsAlbumTrackNumbers => activeGroupKind == "album" && activeGroupKey is not null;

    internal void EnsureAlbumTrackNumber(TrackQueryRow row)
    {
        if (row.ShowAlbumTrackNumber && ShowsAlbumTrackNumbers && client is { } owner)
            _ = albumTrackNumbers.GetValue(row, item => ReadAlbumTrackNumberAsync(item, owner, lifetime?.Token ?? default));
    }

    private async Task ReadAlbumTrackNumberAsync(TrackQueryRow row, NativeHostClient owner, CancellationToken token)
    {
        try
        {
            await albumNumberRequests.WaitAsync(token);
            try
            {
                if (owner != client || !ShowsAlbumTrackNumbers || !Tracks.Contains(row)) return;
                var result = await owner.SendAsync("desktop_catalog_get_track",
                    new { trackId = row.Id, includeArtwork = false }, token);
                if (token.IsCancellationRequested || owner != client || result.ValueKind != JsonValueKind.Object) return;
                var tag = ReadString(result, "track");
                if (tag is null) return;
                var number = tag.AsSpan();
                var separator = number.IndexOf('/');
                if (separator >= 0) number = number[..separator];
                if (uint.TryParse(number.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) && parsed > 0)
                    row.SetAlbumTrackNumber(parsed.ToString(CultureInfo.InvariantCulture));
            }
            finally
            {
                albumNumberRequests.Release();
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) { PreviewLog.Write($"album track number lookup failed: {error.GetType().Name}"); }
    }
}
