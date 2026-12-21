using System.Text.Json;

namespace OFPlayer.WinUI.Core.Immersive;

public sealed record UpNextTrack(string Id, string Title, string Artist, string Album, double DurationSeconds);
public readonly record struct TextPart(string Text, bool Hit);

public static class ImmersiveUpNextSearch
{
    private const string QueryWhitespace = "\u0009\u000a\u000b\u000c\u000d\u0020\u00a0\u1680" +
        "\u2000\u2001\u2002\u2003\u2004\u2005\u2006\u2007\u2008\u2009\u200a\u2028\u2029\u202f\u205f\u3000\ufeff";

    public static string NormalizeQuery(string value) => Lowercase(value.AsSpan().Trim(QueryWhitespace).ToString());

    /// <summary>Ranks a title prefix, title substring, artist, album, or another host match in that order.</summary>
    public static int MatchTier(UpNextTrack track, string normalizedQuery)
    {
        if (normalizedQuery.Length == 0)
            return 0;
        var at = Lowercase(track.Title).IndexOf(normalizedQuery, StringComparison.Ordinal);
        if (at >= 0)
            return at == 0 ? 0 : 1;
        if (Lowercase(track.Artist).Contains(normalizedQuery, StringComparison.Ordinal))
            return 2;
        return Lowercase(track.Album).Contains(normalizedQuery, StringComparison.Ordinal) ? 3 : 4;
    }

    public static UpNextTrack[] RankTracks(IReadOnlyList<UpNextTrack> tracks, string query)
    {
        var normalized = NormalizeQuery(query);
        return normalized.Length == 0 ? tracks.ToArray() : tracks.OrderBy(track => MatchTier(track, normalized)).ToArray();
    }

    public static TextPart[] HighlightParts(string text, string query)
    {
        if (text.Length == 0)
            return [];
        var normalized = NormalizeQuery(query);
        var folded = Lowercase(text);
        if (normalized.Length == 0 || folded.Length != text.Length)
            return [new(text, false)];

        var at = folded.IndexOf(normalized, StringComparison.Ordinal);
        if (at < 0)
            return [new(text, false)];
        var end = at + normalized.Length;
        var parts = new List<TextPart>(3);
        if (at > 0)
            parts.Add(new(text[..at], false));
        parts.Add(new(text[at..end], true));
        if (end < text.Length)
            parts.Add(new(text[end..], false));
        return parts.ToArray();
    }

    public static int? StepSelection(int? current, int count, int delta)
    {
        if (count <= 0)
            return null;
        if (current is not { } index || index < 0 || index >= count)
            return delta > 0 ? 0 : count - 1;
        return (int)(((long)index + delta + count) % count);
    }

    public static int? ClampSelection(int? current, int count)
    {
        if (current is not { } index || count <= 0)
            return null;
        return index < count ? index : 0;
    }

    public static int? SettleSelection(int? current, int count, bool hasQuery) =>
        ClampSelection(hasQuery ? current ?? 0 : current, count);

    public static string FormatDuration(double seconds)
    {
        if (!double.IsFinite(seconds) || seconds <= 0)
            return string.Empty;
        var total = Math.Round(seconds, MidpointRounding.AwayFromZero);
        var hours = Math.Floor(total / 3600);
        var minutes = (int)(total % 3600 / 60);
        var rest = (int)(total % 60);
        return hours > 0
            ? FormattableString.Invariant($"{hours:0}:{minutes:00}:{rest:00}")
            : FormattableString.Invariant($"{minutes}:{rest:00}");
    }

    public static UpNextTrack[] ParseTracks(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Array)
            return [];
        var tracks = new List<UpNextTrack>();
        foreach (var row in value.EnumerateArray())
        {
            if (row.ValueKind != JsonValueKind.Object)
                continue;
            var id = ReadText(row, "id");
            if (id.Length == 0)
                continue;
            var title = ReadText(row, "title");
            var duration = ReadDuration(row, "duration") ?? ReadDuration(row, "durationMs") / 1000 ?? 0;
            tracks.Add(new(id, title.Length > 0 ? title : id, ReadText(row, "artist"), ReadText(row, "album"), duration));
        }
        return tracks.ToArray();
    }

    public static int PlaceholderHue(string trackId)
    {
        var hash = 0;
        foreach (var codeUnit in trackId)
            hash = unchecked(hash * 31 + codeUnit);
        return (int)(Math.Abs((long)hash) % 360);
    }

    private static string ReadText(JsonElement row, string name) =>
        row.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()! : string.Empty;

    private static double? ReadDuration(JsonElement row, string name) =>
        row.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number &&
        value.TryGetDouble(out var duration) && double.IsFinite(duration) && duration >= 0 ? duration : null;

    // JavaScript lowercases U+0130 to two code units. Invariant casing leaves it as one.
    private static string Lowercase(string value) =>
        value.Replace("\u0130", "i\u0307", StringComparison.Ordinal).ToLowerInvariant();
}
