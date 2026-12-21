namespace OFPlayer.WinUI.Core.Playback;

public readonly record struct CapsuleMetrics(double FontSize, double SecondFontSize, double RowHeight, double WaveWidth);

public readonly record struct CapsuleShape(
    bool IsMini,
    bool ControlsVisible,
    double Width,
    double Height,
    double CornerRadius,
    double CollapsedHitHeight,
    double ExpandedHitHeight,
    CapsuleMetrics Metrics)
{
    public bool HasExpandedHitRegion => ControlsVisible && !IsMini;
}

public static class CapsuleLayoutMetrics
{
    public const int WindowWidthDip = 560;
    public const int WindowHeightDip = 112;
    public const int TopMarginDip = 12;
    public const int ControlRowHeight = 40;
    public const int MiniSize = 48;
    public const int ExpandedMinWidth = 328;
    public const int FixedWidth = 440;
    public const int LineMinWidth = 224;
    public const int LineMaxWidth = 540;
    public const int ExpandedRadius = 24;
    public const int HitRegionCollapseDelayMs = 120;
    public const int DefaultSnapThresholdPx = 28;
    public const int EchoBars = 14;
    public const int EchoStepMs = 110;
    public const double EchoIdleLevel = 0.04;

    public static ReadOnlySpan<int> SpectrumOrder => [6, 4, 2, 1, 0, 1, 3, 5, 7];

    public static CapsuleMetrics ResolveMetrics(CapsuleAppearance appearance)
    {
        var large = appearance.FontSize == "large";
        var fontSize = appearance.FontSize switch { "small" => 13, "large" => 17, _ => 15 };
        var rowHeight = appearance.SecondLine == "none" ? 44 : large ? 54 : 48;
        var waveWidth = appearance.Wave switch { "echo" => 66, "spectrum" => 51, _ => 0 };
        return new(fontSize, large ? 12 : 11, rowHeight, waveWidth);
    }

    public static double EstimateTextUnits(string? text)
    {
        if (string.IsNullOrEmpty(text)) return 0;

        var units = 0.0;
        foreach (var rune in text.EnumerateRunes())
        {
            units += rune.Value switch
            {
                // Match ECMAScript whitespace, including the BOM and excluding U+0085.
                >= 0x09 and <= 0x0D or 0x20 or 0xA0 or 0x1680 or >= 0x2000 and <= 0x200A
                    or 0x2028 or 0x2029 or 0x202F or 0x205F or 0x3000 or 0xFEFF => 0.34,
                >= 0x3000 and <= 0x9FFF or >= 0xAC00 and <= 0xD7AF or >= 0xFF00 and <= 0xFFEF => 1.04,
                >= 'A' and <= 'Z' or >= '0' and <= '9' => 0.68,
                'i' or 'l' or '.' or ',' or ':' or ';' or '\'' or '|' or '!' => 0.36,
                _ => 0.58,
            };
        }
        return units;
    }

    public static double ComputeLineWidth(CapsuleAppearance appearance, string? line, double? measuredTextWidth = null) =>
        ComputeLineWidth(appearance, ResolveMetrics(appearance), line, measuredTextWidth);

    private static double ComputeLineWidth(
        CapsuleAppearance appearance, CapsuleMetrics metrics, string? line, double? measuredTextWidth)
    {
        if (appearance.Width == "fixed") return FixedWidth;

        var textWidth = measuredTextWidth is { } width && double.IsFinite(width) && width >= 0
            ? width : EstimateTextUnits(line) * metrics.FontSize;
        // Border, disc, insets and gaps around text and waveform.
        var total = 2 + 5 + 36 + 10 + textWidth + (metrics.WaveWidth > 0 ? 10 + metrics.WaveWidth : 0) + 14;
        return Math.Clamp(Math.Ceiling(total / 8) * 8, LineMinWidth, LineMaxWidth);
    }

    public static CapsuleShape ComputeShape(CapsuleAppearance appearance, bool hasTrack, bool isPlaying,
        bool expanded, bool scrubbing, string? primaryText, double? measuredTextWidth = null)
    {
        var metrics = ResolveMetrics(appearance);
        var controlsAlways = appearance.Controls == "always";
        var controlsVisible = controlsAlways || expanded;
        var mini = hasTrack && !expanded && !scrubbing &&
            (appearance.WhenPaused == "always" || (appearance.WhenPaused == "mini" && !isPlaying));
        var expandedHeight = metrics.RowHeight + ControlRowHeight;
        if (mini)
            return new(true, controlsVisible, MiniSize, MiniSize, MiniSize / 2.0, MiniSize, expandedHeight, metrics);

        var lineWidth = ComputeLineWidth(appearance, metrics, primaryText, measuredTextWidth);
        return new(false, controlsVisible,
            controlsVisible ? Math.Max(lineWidth, ExpandedMinWidth) : lineWidth,
            controlsVisible ? expandedHeight : metrics.RowHeight,
            controlsVisible ? ExpandedRadius : metrics.RowHeight / 2,
            controlsAlways ? expandedHeight : metrics.RowHeight,
            expandedHeight,
            metrics);
    }

    public static double ComputeEchoSample(ReadOnlySpan<double> levels, bool playing)
    {
        if (!playing || levels.IsEmpty) return EchoIdleLevel;

        var sum = 0.0;
        foreach (var level in levels)
            sum += double.IsFinite(level) ? Math.Clamp(level, 0, 1) : 0;

        return Math.Clamp(Math.Pow(sum / levels.Length, 0.58) * 1.1, EchoIdleLevel, 1);
    }

    public static double ComputeSpectrumScaleY(double level) => (3 + Math.Pow(Math.Clamp(level, 0, 1), 0.58) * 21) / 24;

    public static double ComputeEchoBarHeight(double level) => 3 + Math.Clamp(level, 0, 1) * 19;

    public static double ComputeEchoBarOpacity(int index) => 0.3 + 0.7 * (index / (EchoBars - 1.0));

    public static (bool Snapped, int X, int Y) SnapPositionToDefault(
        int x, int y, int defaultX, int defaultY, int thresholdPx = DefaultSnapThresholdPx) =>
        double.Hypot((double)x - defaultX, (double)y - defaultY) <= thresholdPx
            ? (true, defaultX, defaultY) : (false, x, y);

    public static (int X, int Y) ClampPositionToBounds(int x, int y, int windowWidth, int windowHeight,
        int areaX, int areaY, int areaWidth, int areaHeight)
    {
        var maxX = areaX + Math.Max(0L, (long)areaWidth - windowWidth);
        var maxY = areaY + Math.Max(0L, (long)areaHeight - windowHeight);
        return ((int)Math.Clamp((long)x, areaX, maxX), (int)Math.Clamp((long)y, areaY, maxY));
    }

    public static (int X, int Y) ResolveDefaultPosition(int areaX, int areaY, int areaWidth, int windowWidth, double rasterScale) =>
        ((int)Math.Floor(areaX + Math.Max(0, ((double)areaWidth - windowWidth) / 2) + 0.5),
            (int)Math.Floor(areaY + TopMarginDip * rasterScale + 0.5));
}
