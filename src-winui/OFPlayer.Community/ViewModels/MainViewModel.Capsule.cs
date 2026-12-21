using System.Text.Json;
using OFPlayer.WinUI.Core.Lyrics;
using OFPlayer.WinUI.Core.Playback;
using OFPlayer_WinUI.Services;

namespace OFPlayer_WinUI.ViewModels;

/// <summary>
/// Builds lyric capsule snapshots and progress anchors from live playback.
/// </summary>
public sealed partial class MainViewModel
{
    private long capsuleSeq;
    private long capsuleLyricVersion;

    /// <summary>
    /// Token for the in-flight capsule build. Comparing the *track id* alone is not
    /// enough to discard a stale build: with A → B → A the slow first A lookup still
    /// matches the current track, yet it reflects a position/edit the user has since
    /// left. A monotonic token orders the builds instead.
    /// </summary>
    private long capsuleBuildGeneration;

    /// <summary>Full capsule state, or null if the host disconnected or the build was superseded.</summary>
    public async Task<CapsuleSnapshot?> BuildCapsuleSnapshotAsync()
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("MainViewModel.Capsule.BuildCapsuleSnapshotAsync");
        var activeClient = client;

        if (activeClient is null)
        {
            return null;
        }

        var generation = ++capsuleBuildGeneration;
        var snapshot = playback;
        var trackId = snapshot.ActiveTrackId;
        var external = UsesCurrentPlaybackPresentation(trackId);
        var sourceGeneration = remotePlaybackGeneration;
        var detail = CurrentTrackDetail;
        var title = string.Empty;
        var artist = string.Empty;
        var artwork = string.Empty;

        if (trackId is not null)
        {
            try
            {
                // Remote/Together playback need not exist in the local catalog.
                // Use the same metadata as the playback bar, including late covers.
                var track = external
                    ? RemotePlaybackPresentation.WebDetail(detail, trackId, true)
                    : await activeClient.SendAsync(
                        "desktop_catalog_get_track",
                        new { trackId, includeArtwork = true },
                        CancellationToken.None);

                if (track.ValueKind == JsonValueKind.Object)
                {
                    title = ReadCapsuleString(track, "displayTitle")
                        ?? ReadCapsuleString(track, "title")
                        ?? string.Empty;
                    artist = ReadCapsuleString(track, "artist") ?? string.Empty;
                    artwork = ReadCapsuleString(track, "artwork") ?? string.Empty;
                }
                else if (external)
                {
                    title = PlaybackTitle;
                    artist = PlaybackArtist;
                    artwork = PlaybackArtwork ?? string.Empty;
                }
            }
            catch (Exception error)
            {
                OFPlayer_WinUI.Services.PreviewLog.Write(
                    $"capsule track failed: {error.GetType().Name}: {error.Message}");
            }
        }

        var lyricLine = string.Empty;
        int? lyricIndex = null;
        var lyricSource = string.Empty;
        IReadOnlyList<LyricTimeline.DisplayLine> displayLines = [];

        if (trackId is not null)
        {
            try
            {
                var lyrics = await ResolveBasePlaybackLyricsAsync(trackId, snapshot.PositionSeconds);

                if (lyrics.ValueKind == JsonValueKind.Object &&
                    lyrics.TryGetProperty("lines", out var lines) &&
                    lines.ValueKind == JsonValueKind.Array)
                {
                    lyricSource = ReadCapsuleString(lyrics, "source") ?? string.Empty;
                    displayLines = BuildCapsuleDisplayLines(lines, lyricSource == "sidecar-ttml", ResolveLyricsOffset(trackId));
                    var active = LyricTimeline.FindActiveIndex(displayLines, snapshot.PositionSeconds);
                    if (active >= 0)
                    {
                        lyricLine = displayLines[active].Text;
                        var index = displayLines[active].Index;
                        lyricIndex = index >= 0 ? index : null;
                    }
                }
            }
            catch (Exception error)
            {
                OFPlayer_WinUI.Services.PreviewLog.Write(
                    $"capsule lyrics failed: {error.GetType().Name}: {error.Message}");
            }
        }

        // A slow track/lyrics lookup must not overwrite a newer build — including the
        // A → B → A case, where the track id matches again but the payload is stale.
        // Anchor the returned timeline to current playback rather than the pre-I/O position.
        if (generation != capsuleBuildGeneration || playback.ActiveTrackId != trackId || client != activeClient) return null;
        // Every local original has native ID "external". Fence A -> B -> A and
        // same-ID metadata/cover changes even before the next capsule build starts.
        if (external && (sourceGeneration != remotePlaybackGeneration || !ReferenceEquals(detail, CurrentTrackDetail))) return null;
        var metaText = string.IsNullOrEmpty(artist)
            ? title
            : (string.IsNullOrEmpty(title) ? artist : $"{artist} / {title}");
        var timeline = CapsulePlaybackLogic.FromDisplayLines(displayLines);
        var anchor = BuildCapsuleProgressAnchorSnapshot();
        return new CapsuleSnapshot(anchor.Seq, trackId is not null, trackId, title, artist, metaText,
            lyricLine, ++capsuleLyricVersion, lyricIndex, lyricSource, timeline, anchor.IsPlaying,
            anchor.DurationMs, anchor.PositionMs, anchor.SentAtMs, artwork);
    }

    public CapsuleProgressAnchor BuildCapsuleProgressAnchorSnapshot()
    {
        var snapshot = playback;
        return new(++capsuleSeq, snapshot.ActiveTrackId, snapshot.Playing,
            (long)(snapshot.DurationSeconds * 1000), (long)(snapshot.PositionSeconds * 1000),
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    }

    private static IReadOnlyList<LyricTimeline.DisplayLine> BuildCapsuleDisplayLines(JsonElement lines, bool isTtml, int offsetMs)
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("MainViewModel.Capsule.BuildCapsuleTimeline");
        var display = LyricTimeline.CreateDisplayLines(LyricHostPayload.ParseLines(lines),
            disableBilingualGrouping: isTtml);
        return offsetMs == 0 ? display : display.Select(line => ShiftLyricLine(line, offsetMs)).ToArray();
    }

    private static string? ReadCapsuleString(JsonElement element, string field) =>
        element.ValueKind == JsonValueKind.Object &&
        element.TryGetProperty(field, out var value) &&
        value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}
