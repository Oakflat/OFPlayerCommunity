using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace OFPlayer.WinUI.Core.Lyrics;

public static partial class LrcOffsetWriter
{
    [GeneratedRegex(@"(?:\A|\r\n|\r|\n)[^\S\r\n]*(?:\[[^\]\[\r\n]*\][^\S\r\n]*)+", RegexOptions.CultureInvariant)]
    private static partial Regex LineTags();

    [GeneratedRegex(@"\[(?<minutes>[0-9]{1,12}):(?<seconds>[0-5]?[0-9])(?:[.:,](?<fraction>[0-9]{1,3}))?\]",
        RegexOptions.CultureInvariant)]
    private static partial Regex Timestamp();

    /// <summary>Positive offsets delay the lyrics. Only leading timestamp tags are changed.</summary>
    public static string Shift(string lrc, int offsetMs) =>
        offsetMs == 0 ? lrc : Shift(lrc, offsetMs, out _);

    private static string Shift(string lrc, int offsetMs, out bool hasTimestamps)
    {
        var found = false;
        var shifted = LineTags().Replace(lrc, prefix => Timestamp().Replace(prefix.Value, tag =>
        {
            found = true;
            return ShiftTag(tag, offsetMs);
        }));
        hasTimestamps = found;
        return shifted;
    }

    private static string ShiftTag(Match tag, int offsetMs)
    {
        var culture = CultureInfo.InvariantCulture;
        var minutes = long.Parse(tag.Groups["minutes"].ValueSpan, culture);
        var seconds = int.Parse(tag.Groups["seconds"].ValueSpan, culture);
        var fraction = tag.Groups["fraction"].ValueSpan;
        var fractionalMs = fraction.Length == 0 ? 0 :
            int.Parse(fraction, culture) * (fraction.Length switch { 1 => 100, 2 => 10, _ => 1 });
        var time = Math.Max(0, (minutes * 60 + seconds) * 1000 + fractionalMs + offsetMs);
        var ms = time % 1000;
        var digits = fraction.Length < 3 && ms % 10 == 0
            ? (ms / 10).ToString("D2", culture) : ms.ToString("D3", culture);
        // Decimal syntax is unambiguous to the native LRC resolver.
        return string.Create(culture, $"[{time / 60_000:D2}:{time / 1000 % 60:D2}.{digits}]");
    }

    /// <summary>Replaces an existing LRC in place and retains its Unicode encoding and BOM.</summary>
    public static async Task WriteAsync(string path, int offsetMs)
    {
        if (offsetMs == 0) return;
        path = Path.GetFullPath(path);
        var bytes = await File.ReadAllBytesAsync(path).ConfigureAwait(false);
        var encoding = ReadEncoding(bytes);
        var preamble = encoding.GetPreamble();
        var original = encoding.GetString(bytes, preamble.Length, bytes.Length - preamble.Length);
        var shifted = Shift(original, offsetMs, out var hasTimestamps);
        if (!hasTimestamps) throw new InvalidDataException("The LRC file has no supported timestamp tags.");
        if (shifted == original) return;

        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                await output.WriteAsync(preamble).ConfigureAwait(false);
                await output.WriteAsync(encoding.GetBytes(shifted)).ConfigureAwait(false);
                output.Flush(flushToDisk: true);
            }
            var current = await File.ReadAllBytesAsync(path).ConfigureAwait(false);
            if (!bytes.AsSpan().SequenceEqual(current)) throw new IOException("The LRC file changed while writing.");
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    private static Encoding ReadEncoding(ReadOnlySpan<byte> bytes)
    {
        if (bytes.StartsWith(new byte[] { 0xEF, 0xBB, 0xBF })) return new UTF8Encoding(true, true);
        if (bytes.StartsWith(new byte[] { 0xFF, 0xFE, 0, 0 })) return new UTF32Encoding(false, true, true);
        if (bytes.StartsWith(new byte[] { 0, 0, 0xFE, 0xFF })) return new UTF32Encoding(true, true, true);
        if (bytes.StartsWith(new byte[] { 0xFF, 0xFE })) return new UnicodeEncoding(false, true, true);
        if (bytes.StartsWith(new byte[] { 0xFE, 0xFF })) return new UnicodeEncoding(true, true, true);

        // Match the resolver's BOM-less UTF-16 heuristic for sidecar text.
        var pairs = Math.Min(bytes.Length / 2, 2048);
        var evenZeros = 0;
        var oddZeros = 0;
        for (var i = 0; i < pairs; i++)
        {
            if (bytes[i * 2] == 0) evenZeros++;
            if (bytes[i * 2 + 1] == 0) oddZeros++;
        }
        if (pairs >= 4 && Math.Max(evenZeros, oddZeros) * 3 >= pairs &&
            Math.Min(evenZeros, oddZeros) * 4 < Math.Max(evenZeros, oddZeros))
            return new UnicodeEncoding(evenZeros > oddZeros, false, true);
        return new UTF8Encoding(false, true);
    }
}
