using OFPlayer_WinUI.Models;
using System.Text.Json;

namespace OFPlayer_WinUI.Services;

/// <summary>Helpers for external / network-library track presentation.</summary>
public static class RemotePlaybackPresentation
{
    // Local external tracks share the native ID "external", so ID alone cannot
    // protect a new song from a late cover belonging to its predecessor.
    public static bool AcceptArtwork(long requestedGeneration, long currentGeneration,
        string trackId, string? activeTrackId, bool canceled, bool currentPresentation = true) =>
        !canceled && currentPresentation && requestedGeneration == currentGeneration && trackId == activeTrackId;

    public static bool IsExternalTrack(string? trackId) =>
        trackId == "external" || trackId?.StartsWith("remote/", StringComparison.Ordinal) == true;

    public static bool UsesCurrentDetail(string? requestedTrackId, string? activeTrackId, bool togetherReceiver = false) =>
        IsExternalTrack(requestedTrackId);

    public static JsonElement WebDetail(TrackDetail? detail, string trackId, bool includeArtwork) =>
        detail?.Id != trackId ? JsonSerializer.SerializeToElement<object?>(null) : JsonSerializer.SerializeToElement(new {
            id = trackId, displayTitle = detail.Title, title = detail.Title,
            artist = detail.Artist, album = detail.Album,
            artwork = includeArtwork ? detail.Artwork : null,
        });
}
