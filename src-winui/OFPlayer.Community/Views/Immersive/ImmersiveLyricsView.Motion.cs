using System.Diagnostics;
using System.Numerics;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Media;
using OFPlayer.WinUI.Core.Immersive;
using Windows.Foundation;

namespace OFPlayer_WinUI.Views.Immersive;

/// <summary>
/// GPU Composition viewport scrolling, per-line edge-fade expressions, depth transitions,
/// and TTML per-word karaoke gradient sweeps for <see cref="ImmersiveLyricsView"/>.
/// </summary>
public sealed partial class ImmersiveLyricsView
{
    private void RefreshLineMetrics()
    {
        viewportProps.InsertScalar("ViewportHeight", (float)Math.Max(1.0, ViewportRoot.ActualHeight));
        var y = TopSpacer.Height;
        foreach (var entry in entries)
        {
            var h = entry.Root.ActualHeight;
            var w = entry.Root.ActualWidth;
            entry.CachedTop = y;
            entry.CachedHeight = h;
            entry.Visual.CenterPoint = new Vector3(entry.Line.IsDuet ? (float)w : 0f, (float)(h * 0.5), 0f);
            entry.Props.InsertScalar("CenterOffsetY", (float)(y + h * 0.5));
            y += h;
        }
        layoutDirty = false;
    }

    private double ResolveCurrentScrollY()
    {
        if (!scrollAnimActive || scrollAnimDurationMs <= 0)
            return viewportOffset;

        var elapsedMs = Stopwatch.GetElapsedTime(scrollAnimStartTick).TotalMilliseconds;
        var progress = Math.Clamp(elapsedMs / scrollAnimDurationMs, 0, 1);
        if (progress >= 1)
        {
            scrollAnimActive = false;
            viewportOffset = scrollAnimTo;
            return viewportOffset;
        }
        return scrollAnimFrom + (scrollAnimTo - scrollAnimFrom) * Motion.Evaluate(ScrollCurve, progress);
    }

    private void SetScrollImmediate(double targetY)
    {
        scrollAnimActive = false;
        viewportOffset = targetY;
        viewportProps.StopAnimation("ScrollY");
        viewportProps.InsertScalar("ScrollY", (float)targetY);
    }

    private void SyncFocusLine(bool force, bool immediate)
    {
        if (focusIndex < 0 || focusIndex >= entries.Count || ViewportRoot.ActualHeight <= 0) return;
        if (userScrolling && !force) return;
        if (layoutDirty) RefreshLineMetrics();

        var entry = entries[focusIndex];
        if (entry.CachedHeight <= 0) return;

        var rawTarget = ImmersiveLyricViewport.ResolveScrollTarget(alignPosition, ViewportRoot.ActualHeight, entry.CachedHeight, entry.CachedTop);
        var totalHeight = TopSpacer.Height + LinesHost.ActualHeight + BottomSpacer.Height;
        viewportGoal = ImmersiveLyricViewport.ClampScrollTarget(ViewportRoot.ActualHeight, totalHeight, rawTarget);
        hasSyncedInitial = true;

        var currentY = ResolveCurrentScrollY();
        if (immediate || !Motion.Enabled || Math.Abs(viewportGoal - currentY) < ImmersiveLyricViewport.ScrollSettleThresholdPx)
        {
            SetScrollImmediate(viewportGoal);
            return;
        }

        var durationMs = playing ? 420.0 : 620.0;
        scrollAnimFrom = currentY;
        scrollAnimTo = viewportGoal;
        scrollAnimStartTick = Stopwatch.GetTimestamp();
        scrollAnimDurationMs = durationMs;
        scrollAnimActive = true;
        viewportOffset = viewportGoal;

        var anim = compositor.CreateScalarKeyFrameAnimation();
        anim.InsertExpressionKeyFrame(0f, "this.StartingValue");
        anim.InsertKeyFrame(1f, (float)viewportGoal, scrollEase);
        anim.Duration = TimeSpan.FromMilliseconds(durationMs);
        viewportProps.StartAnimation("ScrollY", anim);
    }

    private void RefreshTextBrushes()
    {
        for (var i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            var dist = ImmersiveLyricViewport.ResolveLineDistance(i, focusIndex);
            var isActive = activeIndex >= 0 && dist == 0;
            var isPending = activeIndex < 0 && dist == 0 && currentTimeMs < entry.Line.StartMs;
            var isPast = dist < 0;

            if (entry.PlainText is not null)
                entry.PlainText.Foreground = isActive ? activeTextBrush : isPending ? pendingTextBrush : isPast ? pastTextBrush : normalTextBrush;

            var subBrush = isActive ? activeSubBrush : isPending ? pendingSubBrush : idleSubBrush;
            if (entry.TranslationBlock is not null)
            {
                entry.TranslationBlock.Foreground = subBrush;
                entry.TranslationBlock.FontWeight = isActive ? FontWeights.Medium : FontWeights.Normal;
            }
            if (entry.RomanBlock is not null) entry.RomanBlock.Foreground = subBrush;
        }
    }

    private void UpdateTimedWordSweeps()
    {
        for (var i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            if (entry.TimedWords is null) continue;
            var isLive = i == activeIndex || ImmersiveLyricViewport.IsConcurrentLine(entry.Line, i, activeIndex, currentTimeMs);
            if (!isLive)
            {
                var restingBrush = currentTimeMs >= entry.Line.EndMs ? sungBrush : unsungBrush;
                foreach (var slot in entry.TimedWords)
                    if (!ReferenceEquals(slot.Block.Foreground, restingBrush)) slot.Block.Foreground = restingBrush;
                continue;
            }

            foreach (var slot in entry.TimedWords)
            {
                var p = ImmersiveLyricViewport.ComputeWordProgress(slot.Word, currentTimeMs);
                if (p <= 0.001)
                {
                    if (!ReferenceEquals(slot.Block.Foreground, unsungBrush)) slot.Block.Foreground = unsungBrush;
                }
                else if (p >= 0.999)
                {
                    if (!ReferenceEquals(slot.Block.Foreground, sungBrush)) slot.Block.Foreground = sungBrush;
                }
                else
                {
                    if (slot.SweepBrush is null)
                    {
                        slot.StopA = new GradientStop { Color = SungColor, Offset = p };
                        slot.StopB = new GradientStop { Color = UnsungColor, Offset = p };
                        slot.SweepBrush = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(1, 0) };
                        slot.SweepBrush.GradientStops.Add(slot.StopA);
                        slot.SweepBrush.GradientStops.Add(slot.StopB);
                    }
                    else
                    {
                        slot.StopA!.Offset = p;
                        slot.StopB!.Offset = p;
                    }

                    if (!ReferenceEquals(slot.Block.Foreground, slot.SweepBrush))
                        slot.Block.Foreground = slot.SweepBrush;
                }
            }
        }
    }

    private void UpdateLineVisualTargets(bool instant)
    {
        if (entries.Count == 0) return;

        var animate = !instant && Motion.Enabled && presentationActive;
        var hasHover = hoveredIndex >= 0;
        var depthDuration = TimeSpan.FromMilliseconds(280);
        long nextConcurrent = long.MaxValue;

        for (var i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            var dist = ImmersiveLyricViewport.ResolveLineDistance(i, focusIndex);
            var isActive = activeIndex >= 0 && dist == 0;
            var isConcurrent = ImmersiveLyricViewport.IsConcurrentLine(entry.Line, i, activeIndex, currentTimeMs);
            var isPending = activeIndex < 0 && dist == 0 && currentTimeMs < entry.Line.StartMs;

            if (i != activeIndex)
            {
                if (isConcurrent && entry.Line.EndMs > currentTimeMs && entry.Line.EndMs < nextConcurrent)
                    nextConcurrent = entry.Line.EndMs;
                else if (!isConcurrent && activeIndex >= 0 && entry.Line.StartMs > currentTimeMs &&
                         entry.Line.StartMs < entries[activeIndex].Line.EndMs && entry.Line.StartMs < nextConcurrent)
                    nextConcurrent = entry.Line.StartMs;
            }

            float targetBaseOpacity;
            if (hasHover)
                targetBaseOpacity = i == hoveredIndex ? 1.0f : isActive ? 0.78f : 0.46f;
            else if (isActive)
                targetBaseOpacity = entry.Line.IsBackground ? 0.72f : 1.0f;
            else if (isConcurrent)
                targetBaseOpacity = 0.86f;
            else if (isPending)
                targetBaseOpacity = 0.78f;
            else if (Math.Abs(dist) == 1)
                targetBaseOpacity = 0.58f;
            else if (Math.Abs(dist) == 2)
                targetBaseOpacity = 0.36f;
            else if (dist < 0)
                targetBaseOpacity = 0.22f;
            else
                targetBaseOpacity = 0.14f;

            var targetScale = isActive ? 1.0f
                : isPending ? 0.996f
                : Math.Abs(dist) == 1 ? 0.988f
                : Math.Abs(dist) == 2 ? 0.978f
                : 0.968f;
            var shiftBase = isActive ? 4.5f
                : isPending ? 3.2f
                : Math.Abs(dist) == 1 ? 1.5f
                : Math.Abs(dist) == 2 ? -1.0f
                : dist < 0 ? -3.0f
                : 0f;
            var targetShiftX = entry.Line.IsDuet ? -shiftBase : shiftBase;

            var opacityChanged = float.IsNaN(entry.TargetBaseOpacity) || Math.Abs(targetBaseOpacity - entry.TargetBaseOpacity) > 0.0005f;
            var scaleChanged = float.IsNaN(entry.TargetScale) || Math.Abs(targetScale - entry.TargetScale) > 0.0005f;
            var shiftChanged = float.IsNaN(entry.TargetShiftX) || Math.Abs(targetShiftX - entry.TargetShiftX) > 0.05f;

            if (!opacityChanged && !scaleChanged && !shiftChanged)
                continue;

            entry.TargetBaseOpacity = targetBaseOpacity;
            entry.TargetScale = targetScale;
            entry.TargetShiftX = targetShiftX;

            if (!animate)
            {
                if (opacityChanged)
                {
                    entry.Props.StopAnimation("BaseOpacity");
                    entry.Props.InsertScalar("BaseOpacity", targetBaseOpacity);
                }
                if (scaleChanged)
                {
                    entry.Visual.StopAnimation("Scale");
                    entry.Visual.Scale = new Vector3(targetScale, targetScale, 1f);
                }
                if (shiftChanged)
                {
                    entry.Visual.StopAnimation("Translation");
                    entry.Visual.Properties.InsertVector3("Translation", new Vector3(targetShiftX, 0f, 0f));
                }
                continue;
            }

            if (opacityChanged)
            {
                var opAnim = compositor.CreateScalarKeyFrameAnimation();
                opAnim.InsertExpressionKeyFrame(0f, "this.StartingValue");
                opAnim.InsertKeyFrame(1f, targetBaseOpacity, depthEase);
                opAnim.Duration = depthDuration;
                entry.Props.StartAnimation("BaseOpacity", opAnim);
            }
            if (scaleChanged)
            {
                var scaleAnim = compositor.CreateVector3KeyFrameAnimation();
                scaleAnim.InsertExpressionKeyFrame(0f, "this.StartingValue");
                scaleAnim.InsertKeyFrame(1f, new Vector3(targetScale, targetScale, 1f), depthEase);
                scaleAnim.Duration = depthDuration;
                entry.Visual.StartAnimation("Scale", scaleAnim);
            }
            if (shiftChanged)
            {
                var shiftAnim = compositor.CreateVector3KeyFrameAnimation();
                shiftAnim.InsertExpressionKeyFrame(0f, "this.StartingValue");
                shiftAnim.InsertKeyFrame(1f, new Vector3(targetShiftX, 0f, 0f), depthEase);
                shiftAnim.Duration = depthDuration;
                entry.Visual.StartAnimation("Translation", shiftAnim);
            }
        }

        nextConcurrentChangeMs = nextConcurrent;
    }
}
