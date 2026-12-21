using System.Buffers;
using System.Globalization;
using System.Text;

namespace OFPlayer.WindowsMedia;

public static class SubtitleTextEncoding
{
    public const int MaximumBytes = 32 * 1024 * 1024;

    public static IReadOnlyList<string> SupportedEncodings { get; } =
        Array.AsReadOnly(new[] { "auto", "utf-8", "gb18030", "big5", "shift_jis", "windows-1252" });

    private static ReadOnlySpan<byte> Utf8Bom => "\uFEFF"u8;
    private static readonly Encoding StrictUtf8 = new UTF8Encoding(false, true);
    private static readonly Encoding StrictUtf16Le = new UnicodeEncoding(false, false, true);
    private static readonly Encoding StrictUtf16Be = new UnicodeEncoding(true, false, true);
    private static readonly Encoding Gb18030 = LegacyEncoding("gb18030");
    private static readonly Encoding Big5 = LegacyEncoding("big5");
    private static readonly Encoding ShiftJis = LegacyEncoding("shift_jis");
    private static readonly Encoding Windows1252 = LegacyEncoding("windows-1252");

    public static string Decode(ReadOnlySpan<byte> bytes, string encoding = "auto")
    {
        var name = (encoding ?? "").Trim().ToLowerInvariant();
        if (!SupportedEncodings.Contains(name))
            throw new InvalidDataException($"不支持此字幕字符编码（{encoding}）。");
        if (bytes.IsEmpty || bytes.Length > MaximumBytes)
            throw new InvalidDataException("字幕文件为空或超过 32 MB 大小限制。");

        var text = name switch {
            "auto" => DecodeAuto(bytes),
            "utf-8" => DecodeStrict(StrictUtf8, bytes, name),
            "gb18030" => DecodeStrict(Gb18030, bytes, name),
            "big5" => DecodeStrict(Big5, bytes, name),
            "shift_jis" => DecodeStrict(ShiftJis, bytes, name),
            _ => DecodeStrict(Windows1252, bytes, name)
        };
        text = text.TrimStart('\uFEFF');
        ValidateText(text);
        return text;
    }

    public static byte[] EncodeUtf8WithBom(string text)
    {
        var content = text.AsSpan().TrimStart('\uFEFF');
        ValidateText(content);
        var size = StrictUtf8.GetByteCount(content) + Utf8Bom.Length;
        if (size > MaximumBytes)
            throw new InvalidDataException("转换后的字幕超过 32 MB 大小限制。");

        var encoded = new byte[size];
        Utf8Bom.CopyTo(encoded);
        StrictUtf8.GetBytes(content, encoded.AsSpan(Utf8Bom.Length));
        return encoded;
    }

    public static byte[] NormalizeToUtf8WithBom(byte[] bytes, string encoding = "auto")
    {
        if (encoding == "auto" && bytes.Length <= MaximumBytes && bytes.AsSpan().StartsWith(Utf8Bom)
            && TryDecode(StrictUtf8, bytes.AsSpan(Utf8Bom.Length)) is { } text && !text.StartsWith('\uFEFF')) {
            ValidateText(text);
            return bytes;
        }

        return EncodeUtf8WithBom(Decode(bytes, encoding));
    }

    private static string DecodeAuto(ReadOnlySpan<byte> bytes)
    {
        if (bytes.StartsWith(Utf8Bom)) {
            var content = bytes[Utf8Bom.Length..];
            return TryDecode(StrictUtf8, content) ?? RepairUtf8(content);
        }
        if (bytes is [0xFF, 0xFE, 0, 0, ..] or [0, 0, 0xFE, 0xFF, ..])
            throw new InvalidDataException("字幕不支持 UTF-32 编码，请另存为 UTF-8。");
        if (bytes is [0xFF, 0xFE, ..]) return DecodeStrict(StrictUtf16Le, bytes[2..], "UTF-16 LE");
        if (bytes is [0xFE, 0xFF, ..]) return DecodeStrict(StrictUtf16Be, bytes[2..], "UTF-16 BE");

        var utf8 = TryDecode(StrictUtf8, bytes);
        if (utf8 is not null) return utf8;
        if (MostlyUtf8(bytes)) return RepairUtf8(bytes);
        return DecodeLegacy(bytes);
    }

    private static string DecodeLegacy(ReadOnlySpan<byte> bytes)
    {
        if (!LooksWestern(bytes)) {
            var culture = CultureInfo.CurrentUICulture.Name;
            Encoding[] candidates = culture switch {
                "zh-TW" or "zh-HK" or "zh-MO" or "zh-Hant" => [Big5, Gb18030, ShiftJis],
                _ when culture.StartsWith("zh-", StringComparison.Ordinal) || culture == "zh" => [Gb18030, Big5, ShiftJis],
                _ when culture.StartsWith("ja-", StringComparison.Ordinal) || culture == "ja" => [ShiftJis, Gb18030, Big5],
                _ => [Gb18030, ShiftJis, Big5]
            };
            foreach (var candidate in candidates) {
                var text = TryDecode(candidate, bytes);
                if (text is not null && IsClean(text) && HasCjk(text)) return text;
            }
        }
        return DecodeStrict(Windows1252, bytes, "windows-1252");
    }

    private static bool LooksWestern(ReadOnlySpan<byte> bytes)
    {
        // A legacy CJK decoder can consume an accented letter or CP1252 smart quote and the next ASCII letter as one character.
        var hasWesternCue = false;
        for (var i = 0; i < bytes.Length; i++) {
            var b = bytes[i];
            if (b < 0x80) continue;
            if (i + 1 < bytes.Length && bytes[i + 1] >= 0x80) return false;
            if (b is 0x85 or (>= 0x91 and <= 0x94) or 0x96 or 0x97) {
                hasWesternCue = true;
                continue;
            }
            if (b is < 0xC0 and not (0x8A or 0x8C or 0x8E or 0x9A or 0x9C or 0x9E or 0x9F)) continue;
            if ((i > 0 && char.IsAsciiLetter((char)bytes[i - 1]))
                || (i + 1 < bytes.Length && char.IsAsciiLetter((char)bytes[i + 1])))
                hasWesternCue = true;
        }
        return hasWesternCue;
    }

    private static bool HasCjk(string text)
    {
        foreach (var rune in text.EnumerateRunes()) {
            if (rune.Value is (>= 0x3041 and <= 0x30FF) or (>= 0x3400 and <= 0x4DBF)
                or (>= 0x4E00 and <= 0x9FFF) or (>= 0xF900 and <= 0xFAFF)
                or (>= 0x20000 and <= 0x323AF))
                return true;
        }
        return false;
    }

    private static bool MostlyUtf8(ReadOnlySpan<byte> bytes)
    {
        var multibyte = 0;
        var invalid = 0;
        while (!bytes.IsEmpty) {
            if (Rune.DecodeFromUtf8(bytes, out _, out var consumed) == OperationStatus.Done) {
                if (consumed > 1) multibyte += consumed;
                bytes = bytes[consumed..];
            }
            else {
                invalid++;
                bytes = bytes[1..];
            }
        }
        return multibyte > 0 && multibyte >= 10 * invalid;
    }

    private static string RepairUtf8(ReadOnlySpan<byte> bytes)
    {
        const string cp1252Controls = "€\uFFFD‚ƒ„…†‡ˆ‰Š‹Œ\uFFFDŽ\uFFFD\uFFFD‘’“”•–—˜™š›œ\uFFFDžŸ";
        var builder = new StringBuilder();
        Span<char> chars = stackalloc char[2];
        while (!bytes.IsEmpty) {
            if (Rune.DecodeFromUtf8(bytes, out var rune, out var consumed) == OperationStatus.Done) {
                builder.Append(chars[..rune.EncodeToUtf16(chars)]);
                bytes = bytes[consumed..];
            }
            else {
                var value = bytes[0];
                builder.Append(value is >= 0x80 and <= 0x9F ? cp1252Controls[value - 0x80] : '\uFFFD');
                bytes = bytes[1..];
            }
        }
        return builder.ToString();
    }

    private static Encoding LegacyEncoding(string name) =>
        CodePagesEncodingProvider.Instance.GetEncoding(name, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback)
        ?? throw new InvalidOperationException($"系统缺少字幕字符编码（{name}）。");

    private static string DecodeStrict(Encoding encoding, ReadOnlySpan<byte> bytes, string name)
    {
        try { return encoding.GetString(bytes); }
        catch (DecoderFallbackException error) {
            throw new InvalidDataException($"字幕不是有效的 {name} 文本，请重新选择字符编码。", error);
        }
    }

    private static string? TryDecode(Encoding encoding, ReadOnlySpan<byte> bytes)
    {
        try { return encoding.GetString(bytes); }
        catch (DecoderFallbackException) { return null; }
    }

    private static bool IsClean(ReadOnlySpan<char> text)
    {
        foreach (var character in text) {
            if (char.IsControl(character) && character is not ('\t' or '\r' or '\n' or '\f' or '\v')) return false;
        }
        return true;
    }

    private static void ValidateText(ReadOnlySpan<char> text)
    {
        if (text.IsEmpty || !IsClean(text))
            throw new InvalidDataException("字幕文字为空或包含二进制控制字符。");
    }
}
