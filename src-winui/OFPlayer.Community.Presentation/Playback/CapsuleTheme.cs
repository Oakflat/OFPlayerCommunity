namespace OFPlayer.WinUI.Core.Playback;

public readonly record struct CapsuleRgb(byte R, byte G, byte B)
{
    public CapsuleRgba WithAlpha(double alpha) => CapsuleTheme.WithAlpha(this, alpha);

    public string ToHex() => $"#{R:X2}{G:X2}{B:X2}";
}

public readonly record struct CapsuleRgba(byte R, byte G, byte B, byte A)
{
    /// <summary>Native XAML color notation, #AARRGGBB.</summary>
    public string ToHex() => $"#{A:X2}{R:X2}{G:X2}{B:X2}";
}

public sealed record CapsulePalette(
    bool IsLight,
    CapsuleRgba Background,
    CapsuleRgb Solid,
    CapsuleRgb Foreground,
    CapsuleRgba Secondary,
    CapsuleRgba Unsung,
    CapsuleRgba Border,
    CapsuleRgba Track,
    CapsuleRgba Hover);

public static class CapsuleTheme
{
    public static CapsuleRgb BrandAccent { get; } = new(0x2A, 0x8B, 0xFD);

    private static readonly CapsuleRgb Black = new(0, 0, 0);
    private static readonly CapsuleRgb White = new(255, 255, 255);

    public static CapsuleRgb? PickArtworkAccent(ReadOnlySpan<byte> rgbaPixels) =>
        PickArtworkAccent(rgbaPixels, redIndex: 0, blueIndex: 2);

    public static CapsuleRgb? PickArtworkAccentBgra(ReadOnlySpan<byte> bgraPixels) =>
        PickArtworkAccent(bgraPixels, redIndex: 2, blueIndex: 0);

    private static CapsuleRgb? PickArtworkAccent(ReadOnlySpan<byte> pixels, int redIndex, int blueIndex)
    {
        const int bucketCount = 12;
        Span<AccentBucket> buckets = stackalloc AccentBucket[bucketCount];
        buckets.Clear();
        for (var offset = 0; offset + 3 < pixels.Length; offset += 4)
        {
            if (pixels[offset + 3] < 128) continue;

            var r = pixels[offset + redIndex];
            var g = pixels[offset + 1];
            var b = pixels[offset + blueIndex];
            var (hue, saturation, lightness) = ToHsl(r, g, b);
            if (saturation < 0.22 || lightness < 0.12 || lightness > 0.92) continue;

            var weight = saturation * (1 - Math.Abs(lightness - 0.55) * 1.4);
            if (weight <= 0) continue;

            ref var bucket = ref buckets[(int)(hue / 30) % bucketCount];
            bucket.Weight += weight;
            bucket.Red += r * weight;
            bucket.Green += g * weight;
            bucket.Blue += b * weight;
        }

        var best = buckets[0];
        foreach (var bucket in buckets[1..])
        {
            if (bucket.Weight > best.Weight) best = bucket;
        }

        if (best.Weight < Math.Max(1, pixels.Length / 4) * 0.02) return null;

        var (h, s, l) = ToHsl(best.Red / best.Weight, best.Green / best.Weight, best.Blue / best.Weight);
        return FromHsl(h, Math.Clamp(s, 0.55, 0.90), Math.Clamp(l, 0.60, 0.70));
    }

    public static CapsuleRgb ResolveAccent(CapsuleAppearance appearance, CapsuleRgb? artworkAccent) =>
        appearance.Accent switch
        {
            "cover" => artworkAccent ?? BrandAccent,
            "coral" => new(0xFF, 0x6F, 0x61),
            "teal" => new(0x2E, 0xC4, 0xA6),
            "amber" => new(0xF2, 0xB0, 0x3D),
            "lavender" => new(0x9A, 0x86, 0xFF),
            _ => BrandAccent,
        };

    public static CapsulePalette ResolvePalette(string theme, int opacity, CapsuleRgb? artworkAccent)
    {
        var alpha = CapsuleAppearance.ClampOpacity(opacity) / 100.0;
        if (theme == "light")
        {
            CapsuleRgb solid = new(250, 250, 252);
            CapsuleRgb foreground = new(22, 22, 26);
            return new(true, solid.WithAlpha(alpha), solid, foreground,
                foreground.WithAlpha(0.58), foreground.WithAlpha(0.32),
                Black.WithAlpha(0.08), Black.WithAlpha(0.12), Black.WithAlpha(0.06));
        }

        if (theme == "cover" && artworkAccent is { } accent)
        {
            var (hue, saturation, _) = ToHsl(accent.R, accent.G, accent.B);
            var solid = FromHsl(hue, Math.Min(0.36, saturation), 0.13);
            CapsuleRgb foreground = new(251, 247, 245);
            return new(false, solid.WithAlpha(alpha), solid, foreground,
                foreground.WithAlpha(0.62), foreground.WithAlpha(0.38),
                White.WithAlpha(0.10), White.WithAlpha(0.18), White.WithAlpha(0.10));
        }

        CapsuleRgb darkForeground = new(245, 245, 247);
        return new(false, Black.WithAlpha(alpha), Black, darkForeground,
            darkForeground.WithAlpha(0.60), darkForeground.WithAlpha(0.36),
            White.WithAlpha(0.09), White.WithAlpha(0.16), White.WithAlpha(0.10));
    }

    public static CapsuleRgb OnAccent(CapsuleRgb accent)
    {
        static double Linear(byte channel)
        {
            var value = channel / 255.0;
            return value <= 0.03928 ? value / 12.92 : Math.Pow((value + 0.055) / 1.055, 2.4);
        }

        var luminance = 0.2126 * Linear(accent.R) + 0.7152 * Linear(accent.G) + 0.0722 * Linear(accent.B);
        return luminance > 0.4 ? new(20, 20, 20) : White;
    }

    public static CapsuleRgb Lighten(CapsuleRgb accent, double amount) =>
        new(RoundByte(accent.R + (255 - accent.R) * amount),
            RoundByte(accent.G + (255 - accent.G) * amount),
            RoundByte(accent.B + (255 - accent.B) * amount));

    public static CapsuleRgba WithAlpha(CapsuleRgb accent, double alpha) =>
        new(accent.R, accent.G, accent.B, RoundByte(alpha * 255));

    private static (double Hue, double Saturation, double Lightness) ToHsl(double r, double g, double b)
    {
        var red = r / 255;
        var green = g / 255;
        var blue = b / 255;
        var max = Math.Max(red, Math.Max(green, blue));
        var min = Math.Min(red, Math.Min(green, blue));
        var lightness = (max + min) / 2;
        if (max == min) return (0, 0, lightness);

        var delta = max - min;
        var saturation = delta / (1 - Math.Abs(2 * lightness - 1));
        var hue = max == red ? ((green - blue) / delta) % 6
            : max == green ? (blue - red) / delta + 2
            : (red - green) / delta + 4;
        return ((hue * 60 + 360) % 360, saturation, lightness);
    }

    private static CapsuleRgb FromHsl(double hue, double saturation, double lightness)
    {
        var chroma = (1 - Math.Abs(2 * lightness - 1)) * saturation;
        var x = chroma * (1 - Math.Abs(hue / 60 % 2 - 1));
        var m = lightness - chroma / 2;
        var (r, g, b) = hue switch
        {
            < 60 => (chroma, x, 0.0),
            < 120 => (x, chroma, 0.0),
            < 180 => (0.0, chroma, x),
            < 240 => (0.0, x, chroma),
            < 300 => (x, 0.0, chroma),
            _ => (chroma, 0.0, x),
        };
        return new(RoundByte((r + m) * 255), RoundByte((g + m) * 255), RoundByte((b + m) * 255));
    }

    private static byte RoundByte(double value) => byte.CreateSaturating(Math.Floor(value + 0.5));

    private struct AccentBucket
    {
        public double Weight;
        public double Red;
        public double Green;
        public double Blue;
    }
}
