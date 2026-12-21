using OFPlayer.WinUI.Core.Lyrics;

namespace OFPlayer.WinUI.Core.Immersive;

public readonly record struct LyricScrollStep(bool Done, double LastFrameMs, double ScrollTop);

public static class ImmersiveLyricViewport
{
    public const int ScrollResumeDelayMs = 2000;
    public const int PlayingScrollTimeConstantMs = 92;
    public const int IdleScrollTimeConstantMs = 150;
    public const int MaxScrollFrameDeltaMs = 50;
    public const double ScrollSettleThresholdPx = 0.8;
    public const int NoActiveDistance = 99;
    public const int WheelLineDeltaPx = 40;
    public const double DefaultAlignPosition = 0.42;

    public static int FindUpcomingIndex(IReadOnlyList<LyricTimeline.DisplayLine> lines, long currentTimeMs)
    {
        if (currentTimeMs < 0)
            return -1;
        for (var i = 0; i < lines.Count; i++)
        {
            if (lines[i].StartMs > currentTimeMs)
                return i;
        }
        return -1;
    }

    public static int ResolveFocusIndex(IReadOnlyList<LyricTimeline.DisplayLine> lines, int activeIndex, long currentTimeMs)
    {
        if (activeIndex >= 0)
            return activeIndex;

        var prior = -1;
        for (var i = 0; i < lines.Count && lines[i].StartMs <= currentTimeMs; i++)
            prior = i;
        return prior >= 0 && lines[prior].IsTtml ? prior : FindUpcomingIndex(lines, currentTimeMs);
    }

    public static bool IsConcurrentLine(LyricTimeline.DisplayLine line, int index, int activeIndex, long currentTimeMs) =>
        index != activeIndex && currentTimeMs >= line.StartMs && currentTimeMs < line.EndMs;

    public static double ComputeWordProgress(LyricTimeline.Word word, long currentTimeMs)
    {
        var start = word.StartSeconds ?? 0;
        var end = word.EndSeconds ?? start;
        if (!double.IsFinite(start) || !double.IsFinite(end) || end <= start)
            return 0;

        var startMs = Math.Max(0, Math.Round(start * 1000, MidpointRounding.AwayFromZero));
        var endMs = Math.Max(startMs + 1, Math.Round(end * 1000, MidpointRounding.AwayFromZero));
        return Math.Clamp((currentTimeMs - startMs) / (endMs - startMs), 0, 1);
    }

    public static bool HasFullWordTiming(LyricTimeline.DisplayLine line) =>
        line.Words.Count > 0 && string.Concat(line.Words.Select(word => word.Text)).Trim() == line.Text.Trim();

    public static int ResolveLineDistance(int lineIndex, int focusIndex) =>
        focusIndex < 0 ? NoActiveDistance : lineIndex - focusIndex;

    public static double ResolveScrollTarget(double alignPosition, double containerHeight, double lineHeight, double lineOffsetTop)
    {
        if (!double.IsFinite(containerHeight) || !double.IsFinite(lineHeight) || !double.IsFinite(lineOffsetTop))
            return 0;

        // The shared viewport's fallback is 0.4. Immersive supplies its own 0.42 alignment.
        var alignment = double.IsFinite(alignPosition) ? Math.Clamp(alignPosition, 0, 1) : 0.4;
        return lineOffsetTop - containerHeight * alignment + lineHeight / 2;
    }

    public static double ClampScrollTarget(double clientHeight, double scrollHeight, double target) =>
        double.IsFinite(target) ? Math.Clamp(target, 0, Math.Max(0, scrollHeight - clientHeight)) : 0;

    public static double NormalizeWheelDelta(double deltaY, int deltaMode, double viewportHeight)
    {
        if (!double.IsFinite(deltaY))
            return 0;
        return deltaMode switch
        {
            1 => deltaY * WheelLineDeltaPx,
            2 => deltaY * (double.IsFinite(viewportHeight) && viewportHeight > 0 ? viewportHeight : 1),
            _ => deltaY,
        };
    }

    public static LyricScrollStep ResolveScrollStep(double currentScrollTop, double goal, double lastFrameMs, bool playing, double timestampMs)
    {
        var difference = goal - currentScrollTop;
        if (Math.Abs(difference) < ScrollSettleThresholdPx)
            return new(true, timestampMs, goal);

        var elapsed = double.IsFinite(timestampMs) && double.IsFinite(lastFrameMs) && lastFrameMs > 0
            ? Math.Clamp(timestampMs - lastFrameMs, 0, MaxScrollFrameDeltaMs)
            : 1000.0 / 60;
        var timeConstant = playing ? PlayingScrollTimeConstantMs : IdleScrollTimeConstantMs;
        var damping = 1 - Math.Exp(-elapsed / timeConstant);
        return new(false, timestampMs, currentScrollTop + difference * damping);
    }

    public static double ComputeEdgeFadeOpacity(double lineCenterY, double viewportHeight)
    {
        if (!double.IsFinite(lineCenterY) || !double.IsFinite(viewportHeight) || viewportHeight <= 0)
            return 0;

        var position = lineCenterY / viewportHeight;
        var edge = Math.Min(position, 1 - position);
        return edge switch
        {
            <= 0 => 0,
            <= 0.04 => Interpolate(0, 0.04, 0, 0.05, edge),
            <= 0.11 => Interpolate(0.04, 0.11, 0.05, 0.34, edge),
            <= 0.20 => Interpolate(0.11, 0.20, 0.34, 0.78, edge),
            < 0.30 => Interpolate(0.20, 0.30, 0.78, 1, edge),
            _ => 1,
        };
    }

    private static double Interpolate(double start, double end, double low, double high, double position) =>
        low + (high - low) * ((position - start) / (end - start));
}
