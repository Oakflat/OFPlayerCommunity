using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using OFPlayer.WinUI.Core.Lyrics;

namespace OFPlayer.WinUI.Core.Playback;

public readonly record struct CapsuleTimedWord(string Text, long StartMs, long EndMs);

public sealed record CapsuleTimelineLine(
    int Index,
    string Text,
    string Translation,
    long StartMs,
    long? EndMs,
    IReadOnlyList<CapsuleTimedWord> Words,
    bool IsBackground,
    bool IsDuet,
    string Agent);

public sealed record CapsuleSnapshot(
    long Seq,
    bool HasTrack,
    string? TrackId,
    string Title,
    string Artist,
    string MetaText,
    string LyricLine,
    long LyricVersion,
    int? LyricIndex,
    string LyricSource,
    IReadOnlyList<CapsuleTimelineLine> Timeline,
    bool IsPlaying,
    long DurationMs,
    long PositionMs,
    long SentAtMs,
    string ArtworkSource)
{
    public static CapsuleSnapshot Empty { get; } =
        new(0, false, null, "", "", "", "", 0, null, "", [], false, 0, 0, 0, "");
}

public sealed record CapsuleProgressAnchor(long Seq, string? TrackId, bool IsPlaying, long DurationMs, long PositionMs, long SentAtMs);

public sealed record CapsuleMeterFrame(long Seq, string? TrackId, bool IsPlaying, double[] Levels);

public enum CapsuleTimelineKind { None, Intro, Line, Interlude, Outro }

public readonly record struct CapsuleTimelineResolution(
    CapsuleTimelineKind Kind, CapsuleTimelineLine? Line, double GapProgress, long? NextStartMs);

public readonly record struct CapsuleDisplayCopy(
    bool WaitingForLyrics,
    double WaitingOpacity,
    string PrimaryText,
    CapsuleTimelineLine? TimedLine,
    bool IsBackgroundLine,
    string SecondLineText,
    int? DisplayedLineIndex);

public static partial class CapsulePlaybackLogic
{
    public const int DefaultRenderLeadMs = 90;
    private const string DisplayWhitespace = @"[\u0009-\u000D\u0020\u00A0\u1680\u2000-\u200A\u2028\u2029\u202F\u205F\u3000\uFEFF]";

    [GeneratedRegex(DisplayWhitespace + "+")]
    private static partial Regex WhitespaceRun();

    [GeneratedRegex(@" *(?:/|、|,|，|;|；| +& +| +and +) *", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ArtistSeparator();

    public static int RenderLeadMs(string? lyricSource) => lyricSource == "sidecar-ttml" ? 0 : DefaultRenderLeadMs;

    /// <summary>Resolves a timeline ordered by start time and then line index.</summary>
    public static CapsuleTimelineResolution ResolveTimelineState(IReadOnlyList<CapsuleTimelineLine> lines,
        double positionMs, string? lyricSource, double? renderLeadMsOverride = null)
    {
        if (lines.Count == 0 || !double.IsFinite(positionMs)) return new(CapsuleTimelineKind.None, null, 0, null);

        var at = Math.Max(0, positionMs + (renderLeadMsOverride ?? RenderLeadMs(lyricSource)));
        var first = lines[0];
        if (at < first.StartMs)
            return new(CapsuleTimelineKind.Intro, null, at / first.StartMs, first.StartMs);

        CapsuleTimelineLine? active = null;
        CapsuleTimelineLine? fallback = null;
        CapsuleTimelineLine? next = null;
        foreach (var line in lines)
        {
            if (at < line.StartMs)
            {
                next = line;
                break;
            }

            // A backing voice that ended earlier must not shorten the lead vocal's gap.
            if (fallback is null || (line.EndMs ?? at) >= (fallback.EndMs ?? at)) fallback = line;
            if (line.EndMs is { } lineEnd && at >= lineEnd) continue;

            var backing = line.IsBackground || line.IsDuet;
            var activeBacking = active is not null && (active.IsBackground || active.IsDuet);
            if (active is null || (!backing && activeBacking) ||
                (backing == activeBacking && line.StartMs > active.StartMs))
                active = line;
        }

        if (active is not null) return new(CapsuleTimelineKind.Line, active, 0, null);

        var end = (double)(fallback?.EndMs ?? 0);
        if (next is not null)
        {
            var gap = next.StartMs - end;
            if (gap >= 1500)
                return new(CapsuleTimelineKind.Interlude, null, Math.Clamp((at - end) / gap, 0, 1), next.StartMs);
        }
        else if (at - end >= 3000)
        {
            return new(CapsuleTimelineKind.Outro, null, 1, null);
        }

        return new(CapsuleTimelineKind.Line, fallback, 0, null);
    }

    public static double ComputeWaitingOpacity(CapsuleTimelineResolution state, double positionMs, double leadMs) =>
        state.NextStartMs is { } nextStart ? Math.Clamp((nextStart - positionMs - leadMs) / 250, 0, 1) : 1;

    public static double ComputeWordProgress(CapsuleTimedWord word, double positionMs) =>
        !double.IsFinite(positionMs) || word.EndMs <= word.StartMs
            ? 0 : Math.Clamp((positionMs - word.StartMs) / ((double)word.EndMs - word.StartMs), 0, 1);

    public static bool HasCompleteTimedWords(CapsuleTimelineLine? line) =>
        line is { Words.Count: > 0 } &&
        NormalizeWhitespace(string.Concat(line.Words.Select(word => word.Text))) == NormalizeWhitespace(line.Text);

    public static string CompactArtistList(string? artistText, int maxVisible = 2)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxVisible);
        var normalized = NormalizeWhitespace(artistText ?? "");
        var artists = ArtistSeparator().Split(normalized).Where(artist => artist.Length > 0).ToArray();
        return artists.Length <= maxVisible
            ? normalized : $"{string.Join("/", artists.Take(maxVisible))} +{artists.Length - maxVisible}";
    }

    public static string FormatTime(double positionMs)
    {
        var totalSeconds = double.IsFinite(positionMs) ? Math.Floor(Math.Max(0, positionMs) / 1000 + 0.5) : 0;
        var minutes = Math.Floor(totalSeconds / 60);
        return FormattableString.Invariant($"{minutes:0}:{totalSeconds % 60:00}");
    }

    public static double InterpolatePositionMs(CapsuleProgressAnchor anchor, long nowMs)
    {
        if (anchor.DurationMs <= 0) return 0;

        var elapsed = anchor.IsPlaying ? Math.Max(0, (double)nowMs - anchor.SentAtMs) : 0;
        return Math.Clamp(anchor.PositionMs + elapsed, 0, anchor.DurationMs);
    }

    public static CapsuleDisplayCopy ResolveDisplayCopy(
        CapsuleSnapshot snapshot, CapsuleAppearance appearance, double positionMs, string musicReadyText)
    {
        var lead = RenderLeadMs(snapshot.LyricSource);
        var state = ResolveTimelineState(snapshot.Timeline, positionMs, snapshot.LyricSource, lead);
        var waiting = state.Kind is CapsuleTimelineKind.Intro or CapsuleTimelineKind.Interlude or CapsuleTimelineKind.Outro;
        var displayedIndex = state.Kind == CapsuleTimelineKind.None ? snapshot.LyricIndex : state.Line?.Index;
        var primaryText = waiting ? "" : FirstNonEmpty(state.Line?.Text, snapshot.LyricLine, snapshot.Title, musicReadyText);
        var timedLine = HasCompleteTimedWords(state.Line) ? state.Line : null;
        var secondLine = ResolveSecondLine(snapshot, appearance.SecondLine, waiting, primaryText, displayedIndex);

        return new(waiting, ComputeWaitingOpacity(state, positionMs, lead), primaryText, timedLine,
            timedLine?.IsBackground == true, secondLine, displayedIndex);
    }

    private static string ResolveSecondLine(CapsuleSnapshot snapshot, string mode, bool waiting, string primaryText, int? index)
    {
        if (!waiting && mode == "none") return "";

        var artist = CompactArtistList(snapshot.Artist);
        var title = snapshot.Title;
        if (!waiting && snapshot.Timeline.Count == 0 && primaryText == title)
            return artist == primaryText ? "" : artist;

        var songInfo = artist.Length > 0 && title.Length > 0
            ? $"{artist} · {title}" : FirstNonEmpty(snapshot.MetaText, artist, title, "OFPlayer");
        if (waiting || mode == "meta" || snapshot.Timeline.Count == 0) return songInfo;

        var current = -1;
        for (var i = 0; i < snapshot.Timeline.Count; i++)
        {
            if (snapshot.Timeline[i].Index != index) continue;
            current = i;
            break;
        }

        var line = current >= 0 ? snapshot.Timeline[current] : null;
        if (mode == "translation")
            return snapshot.Timeline.Any(entry => entry.Translation.Length > 0) ? line?.Translation ?? "" : songInfo;

        var currentText = line?.Text ?? "";
        for (var i = current + 1; i < snapshot.Timeline.Count; i++)
        {
            var next = snapshot.Timeline[i];
            if (!next.IsBackground && next.Text != currentText) return FirstNonEmpty(next.Text, songInfo);
        }
        return songInfo;
    }

    public static CapsuleTimelineLine? FindAdjacentLyric(IReadOnlyList<CapsuleTimelineLine> lines,
        double positionMs, int? displayedIndex, int direction, double leadMs = DefaultRenderLeadMs)
    {
        if (direction is not (-1 or 1)) throw new ArgumentOutOfRangeException(nameof(direction));
        var navigable = lines.Where(line => !line.IsBackground && NormalizeWhitespace(line.Text).Length > 0).ToList();
        if (navigable.Count == 0) return null;

        var active = displayedIndex is { } index ? navigable.FindIndex(line => line.Index == index) : -1;
        if (active < 0) active = navigable.FindLastIndex(line => line.StartMs <= positionMs + leadMs);
        if (active < 0) return direction > 0 ? navigable[0] : null;

        var target = active + direction;
        if (target < 0) return positionMs - navigable[0].StartMs > 1200 ? navigable[0] : null;
        return target < navigable.Count ? navigable[target] : null;
    }

    public static CapsuleMeterFrame ParseMeterFrame(JsonElement data, long sequence)
    {
        var levels = new double[8];
        if (data.ValueKind != JsonValueKind.Object) return new(sequence, null, false, levels);

        var id = data.TryGetProperty("trackId", out var track) && track.ValueKind == JsonValueKind.String
            ? track.GetString() : null;
        var isPlaying = data.TryGetProperty("isPlaying", out var playing) && playing.ValueKind == JsonValueKind.True;
        if (data.TryGetProperty("levels", out var raw) && raw.ValueKind == JsonValueKind.Array)
        {
            var count = Math.Min(levels.Length, raw.GetArrayLength());
            for (var index = 0; index < count; index++)
            {
                var item = raw[index];
                if (item.ValueKind == JsonValueKind.Number && item.TryGetDouble(out var level) && double.IsFinite(level))
                    levels[index] = Math.Clamp(level / 255, 0, 1);
            }
        }
        return new(sequence, string.IsNullOrEmpty(id) ? null : id, isPlaying, levels);
    }

    public static IReadOnlyList<CapsuleTimelineLine> FromDisplayLines(IReadOnlyList<LyricTimeline.DisplayLine> displayLines)
    {
        var timeline = new List<CapsuleTimelineLine>(displayLines.Count);
        foreach (var line in displayLines)
        {
            var text = NormalizeLyricDisplayText(line.Text);
            if (text.Length == 0) continue;

            var words = new List<CapsuleTimedWord>(line.Words.Count);
            foreach (var word in line.Words)
            {
                if (word.Text.Length == 0 || word.StartSeconds is not { } start || word.EndSeconds is not { } end ||
                    !double.IsFinite(start) || !double.IsFinite(end) || start < 0 || end <= start ||
                    end * 1000 >= long.MaxValue)
                    continue;

                var startMs = (long)Math.Floor(start * 1000 + 0.5);
                var endMs = (long)Math.Floor(end * 1000 + 0.5);
                words.Add(new(word.Text, startMs, Math.Max(startMs + 1, endMs)));
            }

            timeline.Add(new(line.Index, text, NormalizeLyricDisplayText(line.Translation).Replace('\n', ' '),
                line.StartMs, line.EndMs, words.AsReadOnly(), line.IsBackground, line.IsDuet, line.Agent ?? ""));
        }

        // Grouping usually yields chronological rows. An offset can collapse several starts to zero.
        return Array.AsReadOnly(timeline.OrderBy(line => line.StartMs).ThenBy(line => line.Index).ToArray());
    }

    private static string FirstNonEmpty(string? first, string last) => string.IsNullOrEmpty(first) ? last : first;

    private static string FirstNonEmpty(string? first, string second, string third, string last) =>
        FirstNonEmpty(first, FirstNonEmpty(second, FirstNonEmpty(third, last)));

    private static string NormalizeWhitespace(string value) => WhitespaceRun().Replace(value, " ").Trim(' ');

    private static string NormalizeLyricDisplayText(string text) =>
        string.Join('\n', text.Split('\n').Select(NormalizeLyricRow).Where(row => row.Length > 0));

    private static string NormalizeLyricRow(string value)
    {
        var trimmed = value.AsSpan().Trim();
        if (!trimmed.IsEmpty && trimmed[0] is '[' or '{')
        {
            try
            {
                using var document = JsonDocument.Parse(trimmed.ToString());
                var parts = new StringBuilder();
                CollectStructuredText(document.RootElement, parts);
                var text = NormalizeWhitespace(parts.ToString());
                if (text.Length > 0) return text;
            }
            catch (JsonException) { }
        }
        return NormalizeWhitespace(value);
    }

    private static void CollectStructuredText(JsonElement node, StringBuilder text)
    {
        if (node.ValueKind == JsonValueKind.Array)
        {
            foreach (var child in node.EnumerateArray()) CollectStructuredText(child, text);
        }
        else if (node.ValueKind == JsonValueKind.Object)
        {
            foreach (var key in new[] { "tx", "text", "lyric" })
                if (node.TryGetProperty(key, out var part) && part.ValueKind == JsonValueKind.String)
                    text.Append(part.GetString());
            foreach (var key in new[] { "c", "children", "segments" })
                if (node.TryGetProperty(key, out var children) && children.ValueKind == JsonValueKind.Array)
                    CollectStructuredText(children, text);
        }
    }
}
