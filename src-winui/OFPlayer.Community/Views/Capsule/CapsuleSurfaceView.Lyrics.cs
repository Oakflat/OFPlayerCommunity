using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using OFPlayer.WinUI.Core.Playback;
using Windows.Foundation;

namespace OFPlayer_WinUI.Views.Capsule;

/// <summary>
/// Primary and secondary lyric rendering, GPU Composition waiting 3-dot pulse,
/// TTML word-by-word karaoke sweep, dual-layer crossfade, and GPU overflow marquee
/// for <see cref="CapsuleSurfaceView"/>.
/// </summary>
public sealed partial class CapsuleSurfaceView
{
    private void RenderPrimaryLine(CapsuleDisplayCopy copy, bool animateSwap)
    {
        var metrics = CapsuleLayoutMetrics.ResolveMetrics(appearance);
        var align = appearance.Align == "center" ? HorizontalAlignment.Center : HorizontalAlignment.Left;
        var textAlign = appearance.Align == "center" ? TextAlignment.Center : TextAlignment.Left;

        var incoming = primaryOnA ? PrimaryLayerB : PrimaryLayerA;
        var outgoing = primaryOnA ? PrimaryLayerA : PrimaryLayerB;
        primaryOnA = !primaryOnA;

        StopWaitingDotsGpu();
        incoming.Children.Clear();
        activeTimedWords.Clear();
        activeWaitingHost = null;
        waitingHostVisual = null;
        Array.Clear(waitingDotVisuals);

        if (copy.WaitingForLyrics)
        {
            var host = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 7,
                HorizontalAlignment = align,
                VerticalAlignment = VerticalAlignment.Center,
                Height = Math.Ceiling(metrics.FontSize * 1.3),
            };
            waitingHostVisual = ElementCompositionPreview.GetElementVisual(host);
            waitingHostVisual.Opacity = (float)copy.WaitingOpacity;

            for (var i = 0; i < 3; i++)
            {
                var dot = new Ellipse
                {
                    Width = 4,
                    Height = 4,
                    Fill = foregroundBrush,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                var dotVisual = ElementCompositionPreview.GetElementVisual(dot);
                ElementCompositionPreview.SetIsTranslationEnabled(dot, true);
                dotVisual.Opacity = 0.35f;
                dotVisual.Properties.InsertVector3("Translation", Vector3.Zero);
                waitingDots[i] = dot;
                waitingDotVisuals[i] = dotVisual;
                host.Children.Add(dot);
            }
            activeWaitingHost = host;
            incoming.Children.Add(host);
        }
        else if (copy.TimedLine is { } timed)
        {
            var row = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = align,
                VerticalAlignment = VerticalAlignment.Center,
                Opacity = copy.IsBackgroundLine ? 0.8 : 1.0,
            };
            var font = (FontFamily)Resources["CapsuleTextFont"];
            foreach (var word in timed.Words)
            {
                var block = new TextBlock
                {
                    Text = word.Text,
                    FontFamily = font,
                    FontSize = metrics.FontSize,
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                    IsTextScaleFactorEnabled = false,
                    TextWrapping = TextWrapping.NoWrap,
                    Foreground = unsungBrush,
                };
                activeTimedWords.Add((block, word, null, null, null));
                row.Children.Add(block);
            }
            incoming.Children.Add(row);
            UpdateWordSweeps();
        }
        else
        {
            var block = new TextBlock
            {
                Text = copy.PrimaryText,
                FontFamily = (FontFamily)Resources["CapsuleTextFont"],
                FontSize = metrics.FontSize,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                IsTextScaleFactorEnabled = false,
                TextWrapping = TextWrapping.NoWrap,
                TextTrimming = TextTrimming.CharacterEllipsis,
                TextAlignment = textAlign,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Foreground = foregroundBrush,
                Opacity = copy.IsBackgroundLine ? 0.8 : 1.0,
            };
            incoming.Children.Add(block);
        }

        AnimateLayerCrossfade(incoming, outgoing, (float)metrics.FontSize, animateSwap, ++primaryLayerRev, () => primaryLayerRev);
    }

    private void RenderSecondLine(string text, bool animateSwap)
    {
        var visible = appearance.SecondLine != "none" && text.Length > 0;
        SecondSlot.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        if (!visible)
        {
            StopSecondMarqueeGpu();
            activeSecondText = null;
            activeSecondVisual = null;
            return;
        }

        var metrics = CapsuleLayoutMetrics.ResolveMetrics(appearance);
        var incoming = secondOnA ? SecondLayerB : SecondLayerA;
        var outgoing = secondOnA ? SecondLayerA : SecondLayerB;
        secondOnA = !secondOnA;

        StopSecondMarqueeGpu();
        incoming.Children.Clear();
        var block = new TextBlock
        {
            Text = text,
            FontFamily = (FontFamily)Resources["CapsuleTextFont"],
            FontSize = metrics.SecondFontSize,
            IsTextScaleFactorEnabled = false,
            TextWrapping = TextWrapping.NoWrap,
            Foreground = secondaryBrush,
        };
        var visual = ElementCompositionPreview.GetElementVisual(block);
        ElementCompositionPreview.SetIsTranslationEnabled(block, true);
        visual.Properties.InsertVector3("Translation", Vector3.Zero);
        activeSecondText = block;
        activeSecondVisual = visual;
        incoming.Children.Add(block);

        AnimateLayerCrossfade(incoming, outgoing, (float)metrics.SecondFontSize, animateSwap, ++secondLayerRev, () => secondLayerRev);
    }

    private void ApplySecondLineOverflowMode() => SyncSecondMarqueeGpu();

    private void LayoutSecondLine(bool marquee)
    {
        if (activeSecondText is null) return;
        var textAlign = appearance.Align == "center" ? TextAlignment.Center : TextAlignment.Left;
        activeSecondText.Width = SecondSlot.ActualWidth + (marquee ? secondOverflowPx : 0);
        activeSecondText.TextTrimming = marquee ? TextTrimming.None : TextTrimming.CharacterEllipsis;
        activeSecondText.TextAlignment = marquee ? TextAlignment.Left : textAlign;
    }

    private void ResetSecondMarquee() => SyncSecondMarqueeGpu(forceRestart: true);

    private void StopSecondMarqueeGpu()
    {
        marqueeRunning = false;
        marqueeOverflowPx = 0;
        if (activeSecondVisual is not null)
        {
            activeSecondVisual.StopAnimation("Translation");
            activeSecondVisual.Properties.InsertVector3("Translation", Vector3.Zero);
        }
    }

    private void SyncSecondMarqueeGpu(bool forceRestart = false)
    {
        var marquee = presentationActive && secondOverflowPx > 0 && Motion.Enabled;
        LayoutSecondLine(marquee);
        if (activeSecondVisual is null || !marquee)
        {
            StopSecondMarqueeGpu();
            return;
        }

        if (!forceRestart && marqueeRunning && Math.Abs(marqueeOverflowPx - secondOverflowPx) < 0.5)
            return;

        marqueeRunning = true;
        marqueeOverflowPx = secondOverflowPx;

        var legSec = Math.Max(5.0, secondOverflowPx / 44.0 + 2.0);
        var totalSec = legSec * 2.0;
        var target = new Vector3((float)-secondOverflowPx, 0f, 0f);

        var anim = compositor.CreateVector3KeyFrameAnimation();
        anim.InsertKeyFrame(0.00f, Vector3.Zero);
        anim.InsertKeyFrame(0.06f, Vector3.Zero, linearEase);
        anim.InsertKeyFrame(0.44f, target, linearEase);
        anim.InsertKeyFrame(0.56f, target, linearEase);
        anim.InsertKeyFrame(0.94f, Vector3.Zero, linearEase);
        anim.InsertKeyFrame(1.00f, Vector3.Zero, linearEase);
        anim.Duration = TimeSpan.FromSeconds(totalSec);
        anim.IterationBehavior = AnimationIterationBehavior.Forever;
        activeSecondVisual.StartAnimation("Translation", anim);
    }

    private static void AnimateLayerCrossfade(Panel incoming, Panel outgoing, float fontSize, bool animate, int rev, Func<int> currentRev)
    {
        var inVisual = ElementCompositionPreview.GetElementVisual(incoming);
        var outVisual = ElementCompositionPreview.GetElementVisual(outgoing);
        incoming.Opacity = 1.0;
        incoming.Visibility = Visibility.Visible;
        inVisual.StopAnimation("Opacity");
        inVisual.StopAnimation("Translation");
        inVisual.Opacity = 1f;
        inVisual.Properties.InsertVector3("Translation", Vector3.Zero);

        if (!animate || !Motion.Enabled)
        {
            outVisual.StopAnimation("Opacity");
            outVisual.StopAnimation("Translation");
            inVisual.Opacity = 1f;
            inVisual.Properties.InsertVector3("Translation", Vector3.Zero);
            outVisual.Opacity = 0f;
            outgoing.Visibility = Visibility.Collapsed;
            outgoing.Children.Clear();
            return;
        }

        var compositor = inVisual.Compositor;
        var enterEase = Motion.Ease(compositor, CapsuleEase);
        var leaveEase = Motion.Ease(compositor, LyricLeaveEase);

        var inOpacity = compositor.CreateScalarKeyFrameAnimation();
        inOpacity.InsertKeyFrame(0f, 0f);
        inOpacity.InsertKeyFrame(1f, 1f, enterEase);
        inOpacity.Duration = TimeSpan.FromMilliseconds(155);

        var inMove = compositor.CreateVector3KeyFrameAnimation();
        inMove.InsertKeyFrame(0f, new Vector3(0f, fontSize * 0.36f, 0f));
        inMove.InsertKeyFrame(1f, Vector3.Zero, enterEase);
        inMove.Duration = TimeSpan.FromMilliseconds(175);

        inVisual.StartAnimation("Opacity", inOpacity);
        inVisual.StartAnimation("Translation", inMove);

        if (outgoing.Visibility == Visibility.Visible && outgoing.Children.Count > 0)
        {
            var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
            var outOpacity = compositor.CreateScalarKeyFrameAnimation();
            outOpacity.InsertExpressionKeyFrame(0f, "this.StartingValue");
            outOpacity.InsertKeyFrame(1f, 0f, leaveEase);
            outOpacity.Duration = TimeSpan.FromMilliseconds(100);

            var outMove = compositor.CreateVector3KeyFrameAnimation();
            outMove.InsertExpressionKeyFrame(0f, "this.StartingValue");
            outMove.InsertKeyFrame(1f, new Vector3(0f, -fontSize * 0.28f, 0f), leaveEase);
            outMove.Duration = TimeSpan.FromMilliseconds(115);

            outVisual.StartAnimation("Opacity", outOpacity);
            outVisual.StartAnimation("Translation", outMove);
            batch.End();
            batch.Completed += (_, _) =>
            {
                batch.Dispose();
                if (currentRev() == rev)
                {
                    outgoing.Visibility = Visibility.Collapsed;
                    outgoing.Children.Clear();
                }
            };
        }
        else
        {
            outgoing.Visibility = Visibility.Collapsed;
        }
    }

    private void StopWaitingDotsGpu()
    {
        waitingDotsRunning = false;
        for (var i = 0; i < waitingDotVisuals.Length; i++)
        {
            if (waitingDotVisuals[i] is not { } v) continue;
            v.StopAnimation("Opacity");
            v.StopAnimation("Translation");
            v.Opacity = 0.35f;
            v.Properties.InsertVector3("Translation", Vector3.Zero);
        }
    }

    private void SyncWaitingDotsGpu()
    {
        if (activeWaitingHost is null || !presentationActive || !anchor.IsPlaying || !Motion.Enabled)
        {
            StopWaitingDotsGpu();
            return;
        }

        if (waitingDotsRunning) return;
        waitingDotsRunning = true;

        var period = TimeSpan.FromMilliseconds(1100);
        for (var i = 0; i < waitingDotVisuals.Length; i++)
        {
            if (waitingDotVisuals[i] is not { } v) continue;
            var delay = TimeSpan.FromMilliseconds(i * 160);

            var opAnim = compositor.CreateScalarKeyFrameAnimation();
            opAnim.InsertKeyFrame(0.0f, 0.4f);
            opAnim.InsertKeyFrame(0.5f, 0.9f, waitingSineEase);
            opAnim.InsertKeyFrame(1.0f, 0.4f, waitingSineEase);
            opAnim.Duration = period;
            opAnim.DelayTime = delay;
            opAnim.DelayBehavior = AnimationDelayBehavior.SetInitialValueBeforeDelay;
            opAnim.IterationBehavior = AnimationIterationBehavior.Forever;

            var trAnim = compositor.CreateVector3KeyFrameAnimation();
            trAnim.InsertKeyFrame(0.0f, Vector3.Zero);
            trAnim.InsertKeyFrame(0.5f, new Vector3(0f, -3f, 0f), waitingSineEase);
            trAnim.InsertKeyFrame(1.0f, Vector3.Zero, waitingSineEase);
            trAnim.Duration = period;
            trAnim.DelayTime = delay;
            trAnim.DelayBehavior = AnimationDelayBehavior.SetInitialValueBeforeDelay;
            trAnim.IterationBehavior = AnimationIterationBehavior.Forever;

            v.StartAnimation("Opacity", opAnim);
            v.StartAnimation("Translation", trAnim);
        }
    }

    private void SyncWaitingHostOpacity(CapsuleDisplayCopy copy, double shownPositionMs)
    {
        if (waitingHostVisual is null) return;
        if (copy.WaitingForLyrics && presentationActive && anchor.IsPlaying && !seekScrubbing && Motion.Enabled)
        {
            var lead = CapsulePlaybackLogic.RenderLeadMs(snapshot.LyricSource);
            var state = CapsulePlaybackLogic.ResolveTimelineState(snapshot.Timeline, shownPositionMs, snapshot.LyricSource, lead);
            if (state.NextStartMs is { } nextStart)
            {
                var remainingMs = nextStart - shownPositionMs - lead;
                if (remainingMs > 16.0 && remainingMs <= 255.0)
                {
                    var fade = compositor.CreateScalarKeyFrameAnimation();
                    fade.InsertKeyFrame(0f, (float)copy.WaitingOpacity);
                    fade.InsertKeyFrame(1f, 0f, linearEase);
                    fade.Duration = TimeSpan.FromMilliseconds(remainingMs);
                    waitingHostVisual.StartAnimation("Opacity", fade);
                    return;
                }
            }
        }

        waitingHostVisual.StopAnimation("Opacity");
        waitingHostVisual.Opacity = (float)copy.WaitingOpacity;
    }

    private void UpdateWordSweeps()
    {
        if (activeTimedWords.Count == 0) return;
        var pos = seekScrubbing ? seekScrubMs : livePositionMs;
        for (var i = 0; i < activeTimedWords.Count; i++)
        {
            var entry = activeTimedWords[i];
            var progress = CapsulePlaybackLogic.ComputeWordProgress(entry.Word, pos);
            if (progress <= 0.001)
            {
                if (!ReferenceEquals(entry.Block.Foreground, unsungBrush)) entry.Block.Foreground = unsungBrush;
            }
            else if (progress >= 0.999)
            {
                if (!ReferenceEquals(entry.Block.Foreground, foregroundBrush)) entry.Block.Foreground = foregroundBrush;
            }
            else
            {
                if (entry.SweepBrush is null)
                {
                    var stopA = new GradientStop { Color = colorCurrent.Fg, Offset = progress };
                    var stopB = new GradientStop { Color = colorCurrent.Unsung, Offset = progress };
                    var brush = new LinearGradientBrush
                    {
                        StartPoint = new Point(0, 0),
                        EndPoint = new Point(1, 0),
                    };
                    brush.GradientStops.Add(stopA);
                    brush.GradientStops.Add(stopB);
                    entry = (entry.Block, entry.Word, brush, stopA, stopB);
                    activeTimedWords[i] = entry;
                }
                else
                {
                    entry.StopA!.Color = colorCurrent.Fg;
                    entry.StopB!.Color = colorCurrent.Unsung;
                    entry.StopA.Offset = progress;
                    entry.StopB.Offset = progress;
                }

                if (!ReferenceEquals(entry.Block.Foreground, entry.SweepBrush))
                    entry.Block.Foreground = entry.SweepBrush;
            }
        }
    }
}
