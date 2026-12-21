using System.Diagnostics;
using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using OFPlayer.WinUI.Core.Playback;
using Windows.Foundation;
using Windows.UI;

namespace OFPlayer_WinUI.Views.Capsule;

public sealed partial class CapsuleSurfaceView
{
    private static readonly Vector4 CapsuleEase = new(0.22f, 1f, 0.36f, 1f);
    private static readonly Vector4 LyricLeaveEase = new(0.4f, 0f, 1f, 1f);
    private static readonly Vector4 ColorEase = new(0.25f, 0.1f, 0.25f, 1f);
    private static readonly Vector4 WaitingSineCurve = new(0.37f, 0f, 0.63f, 1f);

    private readonly struct ColorSet
    {
        public Color Bg { get; init; }
        public Color Solid { get; init; }
        public Color Fg { get; init; }
        public Color Fg2 { get; init; }
        public Color Unsung { get; init; }
        public Color Border { get; init; }
        public Color Track { get; init; }
        public Color Hover { get; init; }
        public Color Accent { get; init; }
        public Color AccentHigh { get; init; }
        public Color AccentBright { get; init; }
        public Color OnAccent { get; init; }
    }

    private readonly SolidColorBrush shellBgBrush = new();
    private readonly SolidColorBrush shellBorderBrush = new();
    private readonly SolidColorBrush shadowPlateBrush = new();
    private readonly SolidColorBrush solidBrush = new();
    private readonly SolidColorBrush foregroundBrush = new();
    private readonly SolidColorBrush secondaryBrush = new();
    private readonly SolidColorBrush unsungBrush = new();
    private readonly SolidColorBrush trackBrush = new();
    private readonly SolidColorBrush hoverBrush = new();
    private readonly SolidColorBrush accentBrush = new();
    private readonly SolidColorBrush accentBrightBrush = new();
    private readonly SolidColorBrush onAccentBrush = new();
    private readonly SolidColorBrush transparentBrush = new(Color.FromArgb(0, 0, 0, 0));
    private readonly RadialGradientBrush recordFallbackBrush = new()
    {
        Center = new Point(0.35, 0.30),
        GradientOrigin = new Point(0.35, 0.30),
        RadiusX = 0.85,
        RadiusY = 0.85,
    };
    private readonly LinearGradientBrush spectrumGradientBrush = new()
    {
        StartPoint = new Point(0, 0),
        EndPoint = new Point(0, 1),
    };
    private readonly GradientStop recordStopHigh = new() { Offset = 0 };
    private readonly GradientStop recordStopBase = new() { Offset = 1 };
    private readonly GradientStop spectrumStopHigh = new() { Offset = 0 };
    private readonly GradientStop spectrumStopBase = new() { Offset = 1 };

    private readonly Border[] echoBars = new Border[CapsuleLayoutMetrics.EchoBars];
    private readonly Visual[] echoBarVisuals = new Visual[CapsuleLayoutMetrics.EchoBars];
    private readonly double[] echoHistory = new double[CapsuleLayoutMetrics.EchoBars];
    private readonly Border[] spectrumBars = new Border[9];
    private readonly Visual[] spectrumVisuals = new Visual[9];

    private readonly List<(TextBlock Block, CapsuleTimedWord Word, LinearGradientBrush? SweepBrush, GradientStop? StopA, GradientStop? StopB)> activeTimedWords = new();
    private readonly Ellipse[] waitingDots = new Ellipse[3];
    private readonly Visual?[] waitingDotVisuals = new Visual?[3];
    private StackPanel? activeWaitingHost;
    private Visual? waitingHostVisual;
    private TextBlock? activeSecondText;
    private Visual? activeSecondVisual;

    private Compositor compositor = null!;
    private LinearEasingFunction linearEase = null!;
    private CubicBezierEasingFunction capsuleEasing = null!;
    private CubicBezierEasingFunction colorEasing = null!;
    private CubicBezierEasingFunction waitingSineEase = null!;

    private CompositionEllipseGeometry? progressRingGeometry;
    private CompositionColorBrush? ringTrackCompBrush;
    private CompositionColorBrush? ringAccentCompBrush;
    private Visual recordVisual = null!;
    private Visual toolbarVisual = null!;
    private Visual copyHostVisual = null!;
    private Visual waveHostVisual = null!;
    private Visual seekFillVisual = null!;
    private Visual seekThumbVisual = null!;
    private Visual echoTrackVisual = null!;

    private FrameTimeline? widthTimeline;
    private FrameTimeline? heightTimeline;
    private FrameTimeline? radiusTimeline;
    private FrameTimeline? colorTimeline;

    private ColorSet colorFrom;
    private ColorSet colorCurrent;
    private ColorSet colorTarget;
    private bool colorsInitialized;

    private bool wordSweepLoopSubscribed;
    private bool discSpinRunning;
    private double discAngleDegrees;
    private double discSpinStartAngle;
    private long discSpinStartTick;
    private bool waitingDotsRunning;
    private bool marqueeRunning;
    private double marqueeOverflowPx;
    private bool echoAllIdle = true;
    private bool progressSweepRunning;
    private double lastProgressSeekWidth = -1;
    private bool toolbarShown;
    private bool miniContentHidden;
    private bool seekThumbShown;
    private bool primaryOnA = true;
    private bool secondOnA = true;
    private int primaryLayerRev;
    private int secondLayerRev;

    private void InitializeVisualResources()
    {
        recordFallbackBrush.GradientStops.Add(recordStopHigh);
        recordFallbackBrush.GradientStops.Add(recordStopBase);
        spectrumGradientBrush.GradientStops.Add(spectrumStopHigh);
        spectrumGradientBrush.GradientStops.Add(spectrumStopBase);

        CapsuleShell.Background = shellBgBrush;
        CapsuleShell.BorderBrush = shellBorderBrush;
        CapsuleShadowPlate.Background = shadowPlateBrush;
        RecordFallbackBg.Background = recordFallbackBrush;
        CoverPlaceholderIcon.Foreground = onAccentBrush;
        DiscSpindle.Fill = solidBrush;

        PreviousIcon.Foreground = foregroundBrush;
        NextIcon.Foreground = foregroundBrush;
        CloseIcon.Foreground = foregroundBrush;
        PlayPauseIcon.Foreground = onAccentBrush;
        PositionText.Foreground = secondaryBrush;
        DurationText.Foreground = secondaryBrush;
        SeekTrackBg.Background = trackBrush;
        SeekTrackFill.Background = accentBrush;
        SeekThumb.Background = accentBrush;
        SeekThumb.BorderBrush = solidBrush;

        recordVisual = ElementCompositionPreview.GetElementVisual(RecordDisc);
        recordVisual.CenterPoint = new Vector3(15f, 15f, 0f);
        compositor = recordVisual.Compositor;
        linearEase = compositor.CreateLinearEasingFunction();
        capsuleEasing = Motion.Ease(compositor, CapsuleEase);
        colorEasing = Motion.Ease(compositor, ColorEase);
        waitingSineEase = Motion.Ease(compositor, WaitingSineCurve);

        toolbarVisual = ElementCompositionPreview.GetElementVisual(ToolbarRow);
        ElementCompositionPreview.SetIsTranslationEnabled(ToolbarRow, true);
        toolbarVisual.Opacity = 0f;
        toolbarVisual.Properties.InsertVector3("Translation", new Vector3(0f, -6f, 0f));

        copyHostVisual = ElementCompositionPreview.GetElementVisual(CopyHost);
        waveHostVisual = ElementCompositionPreview.GetElementVisual(WaveHost);

        seekFillVisual = ElementCompositionPreview.GetElementVisual(SeekTrackFill);
        seekFillVisual.CenterPoint = new Vector3(0f, 2f, 0f);
        seekFillVisual.Scale = new Vector3(0f, 1f, 1f);

        seekThumbVisual = ElementCompositionPreview.GetElementVisual(SeekThumb);
        ElementCompositionPreview.SetIsTranslationEnabled(SeekThumb, true);
        seekThumbVisual.CenterPoint = new Vector3(5f, 5f, 0f);
        seekThumbVisual.Opacity = 0f;
        seekThumbVisual.Scale = new Vector3(0.7f, 0.7f, 1f);
        seekThumbVisual.Properties.InsertVector3("Translation", Vector3.Zero);

        echoTrackVisual = ElementCompositionPreview.GetElementVisual(EchoTrack);
        ElementCompositionPreview.SetIsTranslationEnabled(EchoTrack, true);
        echoTrackVisual.Properties.InsertVector3("Translation", Vector3.Zero);

        ElementCompositionPreview.SetIsTranslationEnabled(PrimaryLayerA, true);
        ElementCompositionPreview.SetIsTranslationEnabled(PrimaryLayerB, true);
        ElementCompositionPreview.SetIsTranslationEnabled(SecondLayerA, true);
        ElementCompositionPreview.SetIsTranslationEnabled(SecondLayerB, true);

        for (var i = 0; i < echoBars.Length; i++)
        {
            echoHistory[i] = CapsuleLayoutMetrics.EchoIdleLevel;
            var bar = new Border
            {
                Width = 3,
                Height = 24,
                CornerRadius = new CornerRadius(1.5),
                VerticalAlignment = VerticalAlignment.Center,
                Background = accentBrush,
            };
            var visual = ElementCompositionPreview.GetElementVisual(bar);
            visual.CenterPoint = new Vector3(1.5f, 12f, 0f);
            echoBars[i] = bar;
            echoBarVisuals[i] = visual;
            EchoTrack.Children.Add(bar);
        }
        ApplyStaticEchoVisuals();

        var idleSpectrumScale = (float)CapsuleLayoutMetrics.ComputeSpectrumScaleY(0);
        for (var i = 0; i < spectrumBars.Length; i++)
        {
            var bar = new Border
            {
                Width = 3,
                Height = 24,
                CornerRadius = new CornerRadius(1.5),
                VerticalAlignment = VerticalAlignment.Center,
                Background = spectrumGradientBrush,
            };
            var visual = ElementCompositionPreview.GetElementVisual(bar);
            visual.CenterPoint = new Vector3(1.5f, 12f, 0f);
            visual.Scale = new Vector3(1f, idleSpectrumScale, 1f);
            spectrumBars[i] = bar;
            spectrumVisuals[i] = visual;
            SpectrumWaveHost.Children.Add(bar);
        }

        InitProgressRing();

        widthTimeline = new FrameTimeline(CapsuleLayoutMetrics.FixedWidth, ApplyAnimatedWidth);
        heightTimeline = new FrameTimeline(48, ApplyAnimatedHeight);
        radiusTimeline = new FrameTimeline(24, ApplyAnimatedRadius);
        colorTimeline = new FrameTimeline(1, ApplyAnimatedColors);
    }

    private void InitProgressRing()
    {
        ringTrackCompBrush = compositor.CreateColorBrush(Color.FromArgb(40, 255, 255, 255));
        ringAccentCompBrush = compositor.CreateColorBrush(Color.FromArgb(255, 0x2A, 0x8B, 0xFD));

        var trackGeometry = compositor.CreateEllipseGeometry();
        trackGeometry.Radius = new Vector2(17f, 17f);
        var trackShape = compositor.CreateSpriteShape(trackGeometry);
        trackShape.Offset = new Vector2(18f, 18f);
        trackShape.StrokeThickness = 2f;
        trackShape.StrokeBrush = ringTrackCompBrush;

        progressRingGeometry = compositor.CreateEllipseGeometry();
        progressRingGeometry.Radius = new Vector2(17f, 17f);
        progressRingGeometry.TrimStart = 0f;
        progressRingGeometry.TrimEnd = 0f;
        var arcShape = compositor.CreateSpriteShape(progressRingGeometry);
        arcShape.Offset = new Vector2(18f, 18f);
        arcShape.StrokeThickness = 2f;
        arcShape.StrokeBrush = ringAccentCompBrush;

        var shapeVisual = compositor.CreateShapeVisual();
        shapeVisual.Size = new Vector2(36f, 36f);
        shapeVisual.Shapes.Add(trackShape);
        shapeVisual.Shapes.Add(arcShape);
        ElementCompositionPreview.SetElementChildVisual(RingCanvas, shapeVisual);
    }

    private void StopAllTimelines()
    {
        widthTimeline?.Stop();
        heightTimeline?.Stop();
        radiusTimeline?.Stop();
        colorTimeline?.Stop();
    }

    private void StopAllGpuMotion()
    {
        SetWordSweepLoopActive(false);
        playbackTickTimer.Stop();
        echoTimer.Stop();

        if (discSpinRunning)
        {
            discAngleDegrees = (discSpinStartAngle + Stopwatch.GetElapsedTime(discSpinStartTick).TotalSeconds * 20.0) % 360.0;
            discSpinRunning = false;
        }
        recordVisual.StopAnimation("RotationAngleInDegrees");
        recordVisual.RotationAngleInDegrees = (float)discAngleDegrees;

        StopWaitingDotsGpu();
        StopSecondMarqueeGpu();
        StopProgressGpuSweep(displayProgressRatio);

        echoTrackVisual.StopAnimation("Translation");
        echoTrackVisual.Properties.InsertVector3("Translation", Vector3.Zero);
        for (var i = 0; i < echoBarVisuals.Length; i++)
            echoBarVisuals[i].StopAnimation("Opacity");
        for (var i = 0; i < spectrumVisuals.Length; i++)
            spectrumVisuals[i].StopAnimation("Scale");
    }

    private void SyncAllRuntimeMotion()
    {
        if (disposed) return;
        SyncDiscSpinGpu();
        SyncWaitingDotsGpu();
        SyncSecondMarqueeGpu();
        SyncEchoWaveformLoop();
        SyncPlaybackClockAndSweeps();
    }

    private void SyncPlaybackClockAndSweeps()
    {
        if (disposed || !presentationActive || !anchor.IsPlaying || seekScrubbing)
        {
            playbackTickTimer.Stop();
            SetWordSweepLoopActive(false);
            return;
        }

        SetWordSweepLoopActive(activeTimedWords.Count > 0);
        ScheduleNextPlaybackTick(livePositionMs);
    }

    private void SetWordSweepLoopActive(bool active)
    {
        if (wordSweepLoopSubscribed == active) return;
        wordSweepLoopSubscribed = active;
        if (active)
            CompositionTarget.Rendering += OnWordSweepRendering;
        else
            CompositionTarget.Rendering -= OnWordSweepRendering;
    }

    private void OnWordSweepRendering(object? sender, object args)
    {
        if (disposed || !presentationActive || !anchor.IsPlaying || seekScrubbing || activeTimedWords.Count == 0)
        {
            SetWordSweepLoopActive(false);
            return;
        }

        livePositionMs = CapsulePlaybackLogic.InterpolatePositionMs(anchor, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        UpdateWordSweeps();
    }

    private void OnPlaybackTick()
    {
        if (disposed || !presentationActive || !anchor.IsPlaying || seekScrubbing)
            return;

        UpdateLivePlayback(forceCopyUpdate: false, forceProgressResync: false);
        SyncPlaybackClockAndSweeps();
    }

    private void ScheduleNextPlaybackTick(double shownMs)
    {
        playbackTickTimer.Stop();
        if (disposed || !presentationActive || !anchor.IsPlaying || seekScrubbing)
            return;

        // Next formatted-second flip for PositionText (FormatTime rounds at .5s boundaries).
        var currentSec = Math.Floor(Math.Max(0, shownMs) / 1000.0 + 0.5);
        var earliestTargetMs = (currentSec + 0.5) * 1000.0 + 8.0;

        if (anchor.DurationMs > 0 && shownMs < anchor.DurationMs)
            earliestTargetMs = Math.Min(earliestTargetMs, anchor.DurationMs + 10.0);

        var timeline = snapshot.Timeline;
        if (timeline.Count > 0)
        {
            var lead = CapsulePlaybackLogic.RenderLeadMs(snapshot.LyricSource);
            var at = shownMs + lead;
            long maxEnd = 0;

            for (var i = 0; i < timeline.Count; i++)
            {
                var line = timeline[i];
                if (line.StartMs > at)
                {
                    if (currentCopy.WaitingForLyrics && line.StartMs - 250 > at)
                        earliestTargetMs = Math.Min(earliestTargetMs, line.StartMs - 250 - lead + 4.0);
                    earliestTargetMs = Math.Min(earliestTargetMs, line.StartMs - lead + 4.0);
                    break;
                }

                if (line.EndMs is { } end)
                {
                    if (end > maxEnd) maxEnd = end;
                    if (end > at)
                        earliestTargetMs = Math.Min(earliestTargetMs, end - lead + 4.0);
                }
            }

            var outroAt = maxEnd + 3000;
            if (maxEnd > 0 && outroAt > at)
                earliestTargetMs = Math.Min(earliestTargetMs, outroAt - lead + 4.0);
        }

        var delayMs = Math.Clamp(earliestTargetMs - shownMs, 16.0, 1000.0);
        playbackTickTimer.Interval = TimeSpan.FromMilliseconds(delayMs);
        playbackTickTimer.Start();
    }

    private void UpdateLivePlayback(bool forceCopyUpdate, bool forceProgressResync)
    {
        var nowUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        livePositionMs = CapsulePlaybackLogic.InterpolatePositionMs(anchor, nowUnixMs);
        var shownMs = seekScrubbing ? seekScrubMs : livePositionMs;
        UpdateDisplayedProgressAndCopy(shownMs, forceCopyUpdate, forceProgressResync);
    }

    private void UpdateDisplayedProgressAndCopy(double shownPositionMs, bool forceCopyUpdate, bool forceProgressResync = false)
    {
        var duration = (double)anchor.DurationMs;
        displayProgressRatio = duration > 0 ? Math.Clamp(shownPositionMs / duration, 0, 1) : 0;

        PositionText.Text = CapsulePlaybackLogic.FormatTime(shownPositionMs);
        SyncProgressGpuSweep(shownPositionMs, forceProgressResync || seekScrubbing);

        var copy = CapsulePlaybackLogic.ResolveDisplayCopy(snapshot, appearance, shownPositionMs, musicReadyText);
        var primaryKey = $"{snapshot.TrackId ?? "_"}:{snapshot.LyricVersion}:{copy.DisplayedLineIndex?.ToString() ?? "_"}:{(copy.WaitingForLyrics ? "WAIT" : copy.PrimaryText)}:{(copy.TimedLine is not null ? "T" : "P")}:{copy.IsBackgroundLine}:{appearance.Align}:{appearance.FontSize}";
        var secondText = appearance.SecondLine == "none" ? string.Empty : copy.SecondLineText;
        var secondKey = $"{appearance.SecondLine}:{appearance.Align}:{appearance.FontSize}:{secondText}";

        currentCopy = copy;

        var primaryChanged = forceCopyUpdate || !string.Equals(primaryKey, currentPrimaryKey, StringComparison.Ordinal);
        var secondChanged = forceCopyUpdate || !string.Equals(secondKey, currentSecondKey, StringComparison.Ordinal);

        if (primaryChanged || secondChanged)
        {
            var animateSwap = presentationActive && !forceCopyUpdate && currentPrimaryKey.Length > 0;
            if (primaryChanged)
            {
                currentPrimaryKey = primaryKey;
                RenderPrimaryLine(copy, animateSwap);
                SyncWaitingDotsGpu();
            }

            if (secondChanged)
            {
                currentSecondKey = secondKey;
                RenderSecondLine(secondText, animateSwap);
            }

            MeasureCopyTexts(copy.PrimaryText, secondText);
            ApplySecondLineOverflowMode();
            RecomputeShapeAndAnimate(animate: presentationActive);
        }

        SyncWaitingHostOpacity(copy, shownPositionMs);
        if (seekScrubbing || forceCopyUpdate)
            UpdateWordSweeps();
        SyncPlaybackClockAndSweeps();
    }

    private void SyncProgressGpuSweep(double shownPositionMs, bool forceResync)
    {
        var duration = (double)anchor.DurationMs;
        var ratio = duration > 0 ? Math.Clamp(shownPositionMs / duration, 0, 1) : 0;
        var seekWidth = SeekHost.ActualWidth;
        var canAnimate = presentationActive && anchor.IsPlaying && !seekScrubbing && duration > 0 && Motion.Enabled && shownPositionMs < duration - 16.0;

        if (!canAnimate)
        {
            StopProgressGpuSweep(ratio);
            return;
        }

        if (!forceResync && progressSweepRunning && Math.Abs(lastProgressSeekWidth - seekWidth) < 0.5)
            return;

        var remaining = TimeSpan.FromMilliseconds(Math.Max(16.0, duration - shownPositionMs));
        progressSweepRunning = true;
        lastProgressSeekWidth = seekWidth;

        if (progressRingGeometry is not null)
        {
            var ringAnim = compositor.CreateScalarKeyFrameAnimation();
            ringAnim.InsertKeyFrame(0f, (float)ratio);
            ringAnim.InsertKeyFrame(1f, 1f, linearEase);
            ringAnim.Duration = remaining;
            progressRingGeometry.StartAnimation("TrimEnd", ringAnim);
        }

        var fillAnim = compositor.CreateVector3KeyFrameAnimation();
        fillAnim.InsertKeyFrame(0f, new Vector3((float)ratio, 1f, 1f));
        fillAnim.InsertKeyFrame(1f, new Vector3(1f, 1f, 1f), linearEase);
        fillAnim.Duration = remaining;
        seekFillVisual.StartAnimation("Scale", fillAnim);

        if (seekWidth > 0)
        {
            var thumbAnim = compositor.CreateVector3KeyFrameAnimation();
            thumbAnim.InsertKeyFrame(0f, new Vector3((float)(ratio * seekWidth - 5.0), 0f, 0f));
            thumbAnim.InsertKeyFrame(1f, new Vector3((float)(seekWidth - 5.0), 0f, 0f), linearEase);
            thumbAnim.Duration = remaining;
            seekThumbVisual.StartAnimation("Translation", thumbAnim);
        }
        else
        {
            seekThumbVisual.StopAnimation("Translation");
            seekThumbVisual.Properties.InsertVector3("Translation", Vector3.Zero);
        }
    }

    private void StopProgressGpuSweep(double ratio)
    {
        var clamped = (float)Math.Clamp(ratio, 0, 1);
        progressSweepRunning = false;
        lastProgressSeekWidth = SeekHost.ActualWidth;

        if (progressRingGeometry is not null)
        {
            progressRingGeometry.StopAnimation("TrimEnd");
            progressRingGeometry.TrimEnd = clamped;
        }

        seekFillVisual.StopAnimation("Scale");
        seekFillVisual.Scale = new Vector3(clamped, 1f, 1f);

        seekThumbVisual.StopAnimation("Translation");
        var width = SeekHost.ActualWidth;
        var thumbX = width > 0 ? (float)(clamped * width - 5.0) : 0f;
        seekThumbVisual.Properties.InsertVector3("Translation", new Vector3(thumbX, 0f, 0f));
    }

    private void UpdateSeekThumbVisibility()
    {
        if (disposed) return;
        var show = SeekEnabled && (seekHovered || seekFocused || seekScrubbing);
        if (show == seekThumbShown) return;
        seekThumbShown = show;

        var targetOpacity = show ? 1f : 0f;
        var targetScale = show ? Vector3.One : new Vector3(0.7f, 0.7f, 1f);
        if (!presentationActive || !Motion.Enabled)
        {
            seekThumbVisual.StopAnimation("Opacity");
            seekThumbVisual.StopAnimation("Scale");
            seekThumbVisual.Opacity = targetOpacity;
            seekThumbVisual.Scale = targetScale;
            return;
        }

        var dur = TimeSpan.FromMilliseconds(160);
        var opAnim = compositor.CreateScalarKeyFrameAnimation();
        opAnim.InsertExpressionKeyFrame(0f, "this.StartingValue");
        opAnim.InsertKeyFrame(1f, targetOpacity, capsuleEasing);
        opAnim.Duration = dur;

        var scaleAnim = compositor.CreateVector3KeyFrameAnimation();
        scaleAnim.InsertExpressionKeyFrame(0f, "this.StartingValue");
        scaleAnim.InsertKeyFrame(1f, targetScale, capsuleEasing);
        scaleAnim.Duration = dur;

        seekThumbVisual.StartAnimation("Opacity", opAnim);
        seekThumbVisual.StartAnimation("Scale", scaleAnim);
    }

    // ---- Shell Shape & Color Transitions ----

    private void ApplyShape(CapsuleShape shape, bool animate)
    {
        PrimaryRowDef.Height = new GridLength(shape.IsMini ? 46 : shape.Metrics.RowHeight - 2);
        var showToolbar = shape.ControlsVisible && !shape.IsMini;
        ToolbarRow.IsHitTestVisible = showToolbar;

        if (!animate || !Motion.Enabled)
        {
            widthTimeline?.Jump(shape.Width);
            heightTimeline?.Jump(shape.Height);
            radiusTimeline?.Jump(shape.CornerRadius);
            ApplyToolbarState(showToolbar, animate: false);
            ApplyMiniContentState(shape.IsMini, animate: false);
            return;
        }

        widthTimeline?.AnimateTo(shape.Width, 320, CapsuleEase);
        heightTimeline?.AnimateTo(shape.Height, 280, CapsuleEase);
        radiusTimeline?.AnimateTo(shape.CornerRadius, 280, CapsuleEase);
        ApplyToolbarState(showToolbar, animate: true);
        ApplyMiniContentState(shape.IsMini, animate: true);
    }

    private void ApplyAnimatedWidth(double width)
    {
        CapsuleShell.Width = width;
        CapsuleShadowPlate.Width = width;
    }

    private void ApplyAnimatedHeight(double height)
    {
        CapsuleShell.Height = height;
        CapsuleShadowPlate.Height = height;
    }

    private void ApplyAnimatedRadius(double radius)
    {
        var cr = new CornerRadius(radius);
        CapsuleShell.CornerRadius = cr;
        CapsuleShadowPlate.CornerRadius = cr;
    }

    private void ApplyToolbarState(bool show, bool animate)
    {
        if (animate && show == toolbarShown) return;
        toolbarShown = show;
        var targetOpacity = show ? 1f : 0f;
        var targetTrans = show ? Vector3.Zero : new Vector3(0f, -6f, 0f);

        if (!animate || !Motion.Enabled)
        {
            toolbarVisual.StopAnimation("Opacity");
            toolbarVisual.StopAnimation("Translation");
            toolbarVisual.Opacity = targetOpacity;
            toolbarVisual.Properties.InsertVector3("Translation", targetTrans);
            return;
        }

        var dur = TimeSpan.FromMilliseconds(260);
        var opAnim = compositor.CreateScalarKeyFrameAnimation();
        opAnim.InsertExpressionKeyFrame(0f, "this.StartingValue");
        opAnim.InsertKeyFrame(1f, targetOpacity, capsuleEasing);
        opAnim.Duration = dur;

        var trAnim = compositor.CreateVector3KeyFrameAnimation();
        trAnim.InsertExpressionKeyFrame(0f, "this.StartingValue");
        trAnim.InsertKeyFrame(1f, targetTrans, capsuleEasing);
        trAnim.Duration = dur;

        toolbarVisual.StartAnimation("Opacity", opAnim);
        toolbarVisual.StartAnimation("Translation", trAnim);
    }

    private void ApplyMiniContentState(bool isMini, bool animate)
    {
        if (animate && isMini == miniContentHidden) return;
        miniContentHidden = isMini;
        var targetOpacity = isMini ? 0f : 1f;

        if (!animate || !Motion.Enabled)
        {
            copyHostVisual.StopAnimation("Opacity");
            waveHostVisual.StopAnimation("Opacity");
            copyHostVisual.Opacity = targetOpacity;
            waveHostVisual.Opacity = targetOpacity;
            return;
        }

        var dur = TimeSpan.FromMilliseconds(200);
        var copyAnim = compositor.CreateScalarKeyFrameAnimation();
        copyAnim.InsertExpressionKeyFrame(0f, "this.StartingValue");
        copyAnim.InsertKeyFrame(1f, targetOpacity, colorEasing);
        copyAnim.Duration = dur;

        var waveAnim = compositor.CreateScalarKeyFrameAnimation();
        waveAnim.InsertExpressionKeyFrame(0f, "this.StartingValue");
        waveAnim.InsertKeyFrame(1f, targetOpacity, colorEasing);
        waveAnim.Duration = dur;

        copyHostVisual.StartAnimation("Opacity", copyAnim);
        waveHostVisual.StartAnimation("Opacity", waveAnim);
    }

    private void UpdateThemeColors(bool animate)
    {
        var accent = CapsuleTheme.ResolveAccent(appearance, artworkAccent);
        var palette = CapsuleTheme.ResolvePalette(appearance.Theme, appearance.Opacity, artworkAccent);
        var accentHigh = CapsuleTheme.Lighten(accent, 0.35);
        var accentBright = CapsuleTheme.Lighten(accent, 0.14);
        var onAccent = CapsuleTheme.OnAccent(accent);

        colorTarget = new ColorSet
        {
            Bg = ToColor(palette.Background),
            Solid = ToColor(palette.Solid),
            Fg = ToColor(palette.Foreground),
            Fg2 = ToColor(palette.Secondary),
            Unsung = ToColor(palette.Unsung),
            Border = ToColor(palette.Border),
            Track = ToColor(palette.Track),
            Hover = ToColor(palette.Hover),
            Accent = ToColor(accent),
            AccentHigh = ToColor(accentHigh),
            AccentBright = ToColor(accentBright),
            OnAccent = ToColor(onAccent),
        };

        if (!colorsInitialized || !animate || !Motion.Enabled)
        {
            colorsInitialized = true;
            colorFrom = colorCurrent = colorTarget;
            colorTimeline?.Jump(1);
            return;
        }

        colorFrom = colorCurrent;
        colorTimeline?.SetValue(0);
        colorTimeline?.AnimateTo(1, 350, ColorEase);
    }

    private void ApplyAnimatedColors(double t)
    {
        colorCurrent = new ColorSet
        {
            Bg = Lerp(colorFrom.Bg, colorTarget.Bg, t),
            Solid = Lerp(colorFrom.Solid, colorTarget.Solid, t),
            Fg = Lerp(colorFrom.Fg, colorTarget.Fg, t),
            Fg2 = Lerp(colorFrom.Fg2, colorTarget.Fg2, t),
            Unsung = Lerp(colorFrom.Unsung, colorTarget.Unsung, t),
            Border = Lerp(colorFrom.Border, colorTarget.Border, t),
            Track = Lerp(colorFrom.Track, colorTarget.Track, t),
            Hover = Lerp(colorFrom.Hover, colorTarget.Hover, t),
            Accent = Lerp(colorFrom.Accent, colorTarget.Accent, t),
            AccentHigh = Lerp(colorFrom.AccentHigh, colorTarget.AccentHigh, t),
            AccentBright = Lerp(colorFrom.AccentBright, colorTarget.AccentBright, t),
            OnAccent = Lerp(colorFrom.OnAccent, colorTarget.OnAccent, t),
        };

        shellBgBrush.Color = colorCurrent.Bg;
        shellBorderBrush.Color = colorCurrent.Border;
        shadowPlateBrush.Color = Color.FromArgb((byte)Math.Round(colorCurrent.Bg.A * 0.14), 0, 0, 0);
        solidBrush.Color = colorCurrent.Solid;
        foregroundBrush.Color = colorCurrent.Fg;
        secondaryBrush.Color = colorCurrent.Fg2;
        unsungBrush.Color = colorCurrent.Unsung;
        trackBrush.Color = colorCurrent.Track;
        hoverBrush.Color = colorCurrent.Hover;
        accentBrush.Color = colorCurrent.Accent;
        accentBrightBrush.Color = colorCurrent.AccentBright;
        onAccentBrush.Color = colorCurrent.OnAccent;

        recordStopHigh.Color = colorCurrent.AccentHigh;
        recordStopBase.Color = colorCurrent.Accent;
        spectrumStopHigh.Color = colorCurrent.AccentHigh;
        spectrumStopBase.Color = colorCurrent.Accent;

        if (ringTrackCompBrush is not null) ringTrackCompBrush.Color = colorCurrent.Track;
        if (ringAccentCompBrush is not null) ringAccentCompBrush.Color = colorCurrent.Accent;
        RefreshButtonBrushes();
    }

    private void RefreshButtonBrushes()
    {
        foreach (var button in new[] { PreviousButton, NextButton, CloseButton })
        {
            var hovered = iconButtonHovered.TryGetValue(button, out var isHovered) && isHovered && button.IsEnabled;
            button.Background = hovered ? hoverBrush : transparentBrush;
        }

        PlayPauseButton.Background = playButtonHovered && PlayPauseButton.IsEnabled ? accentBrightBrush : accentBrush;
    }

    // ---- GPU Disc Spin & Waveforms ----

    private void SyncDiscSpinGpu()
    {
        if (!appearance.Spin || !Motion.Enabled)
        {
            discSpinRunning = false;
            discAngleDegrees = 0;
            recordVisual.StopAnimation("RotationAngleInDegrees");
            recordVisual.RotationAngleInDegrees = 0f;
            return;
        }

        if (presentationActive && anchor.IsPlaying)
        {
            if (discSpinRunning) return;
            discSpinRunning = true;
            discSpinStartTick = Stopwatch.GetTimestamp();
            discSpinStartAngle = discAngleDegrees;

            var spin = compositor.CreateScalarKeyFrameAnimation();
            spin.InsertKeyFrame(0f, (float)discAngleDegrees);
            spin.InsertKeyFrame(1f, (float)(discAngleDegrees + 360.0), linearEase);
            spin.Duration = TimeSpan.FromSeconds(18.0);
            spin.IterationBehavior = AnimationIterationBehavior.Forever;
            recordVisual.StartAnimation("RotationAngleInDegrees", spin);
            return;
        }

        if (discSpinRunning)
        {
            discAngleDegrees = (discSpinStartAngle + Stopwatch.GetElapsedTime(discSpinStartTick).TotalSeconds * 20.0) % 360.0;
            discSpinRunning = false;
            recordVisual.StopAnimation("RotationAngleInDegrees");
            recordVisual.RotationAngleInDegrees = (float)discAngleDegrees;
        }
    }

    private void UpdateSpectrumBars(bool animate)
    {
        var order = CapsuleLayoutMetrics.SpectrumOrder;
        var smooth = animate && Motion.Enabled && presentationActive;
        var dur = TimeSpan.FromMilliseconds(75);
        for (var i = 0; i < spectrumVisuals.Length; i++)
        {
            var target = (float)CapsuleLayoutMetrics.ComputeSpectrumScaleY(meterLevels[order[i]]);
            var visual = spectrumVisuals[i];
            if (!smooth)
            {
                visual.StopAnimation("Scale");
                visual.Scale = new Vector3(1f, target, 1f);
                continue;
            }

            var scaleAnim = compositor.CreateVector3KeyFrameAnimation();
            scaleAnim.InsertExpressionKeyFrame(0f, "this.StartingValue");
            scaleAnim.InsertKeyFrame(1f, new Vector3(1f, target, 1f), capsuleEasing);
            scaleAnim.Duration = dur;
            visual.StartAnimation("Scale", scaleAnim);
        }
    }

    private void SyncEchoWaveformLoop()
    {
        var shouldRun = presentationActive && appearance.Wave == "echo" && (anchor.IsPlaying || !echoAllIdle);
        if (!shouldRun)
        {
            echoTimer.Stop();
            echoTrackVisual.StopAnimation("Translation");
            echoTrackVisual.Properties.InsertVector3("Translation", Vector3.Zero);
            ApplyStaticEchoVisuals();
            return;
        }

        echoAllIdle = false;
        if (!echoTimer.IsRunning)
        {
            OnEchoTimerTick();
            if (!echoAllIdle)
                echoTimer.Start();
        }
    }

    private void OnEchoTimerTick()
    {
        if (disposed || !presentationActive || appearance.Wave != "echo")
        {
            echoTimer.Stop();
            return;
        }

        var playing = anchor.IsPlaying;
        Array.Copy(echoHistory, 1, echoHistory, 0, echoHistory.Length - 1);
        echoHistory[^1] = CapsuleLayoutMetrics.ComputeEchoSample(meterLevels, playing);
        echoAllIdle = !playing && echoHistory.All(level => level <= CapsuleLayoutMetrics.EchoIdleLevel);

        if (echoAllIdle)
        {
            echoTimer.Stop();
            echoTrackVisual.StopAnimation("Translation");
            echoTrackVisual.Properties.InsertVector3("Translation", Vector3.Zero);
            ApplyStaticEchoVisuals();
            return;
        }

        var stepDur = TimeSpan.FromMilliseconds(CapsuleLayoutMetrics.EchoStepMs);
        if (Motion.Enabled)
        {
            var slide = compositor.CreateVector3KeyFrameAnimation();
            slide.InsertKeyFrame(0f, new Vector3(5f, 0f, 0f));
            slide.InsertKeyFrame(1f, Vector3.Zero, linearEase);
            slide.Duration = stepDur;
            echoTrackVisual.StartAnimation("Translation", slide);
        }
        else
        {
            echoTrackVisual.StopAnimation("Translation");
            echoTrackVisual.Properties.InsertVector3("Translation", Vector3.Zero);
        }

        const double fadeEdge = 66.0 * 0.45;
        for (var i = 0; i < echoBarVisuals.Length; i++)
        {
            var scaleY = (float)(CapsuleLayoutMetrics.ComputeEchoBarHeight(echoHistory[i]) / 24.0);
            echoBarVisuals[i].Scale = new Vector3(1f, scaleY, 1f);

            var baseOp = CapsuleLayoutMetrics.ComputeEchoBarOpacity(i);
            var startMask = Math.Clamp((-2.0 + 5.0 + i * 5.0 + 1.5) / fadeEdge, 0, 1);
            var endMask = Math.Clamp((-2.0 + i * 5.0 + 1.5) / fadeEdge, 0, 1);
            var startOp = (float)(baseOp * startMask);
            var endOp = (float)(baseOp * endMask);

            if (!Motion.Enabled || Math.Abs(startOp - endOp) < 0.002f)
            {
                echoBarVisuals[i].StopAnimation("Opacity");
                echoBarVisuals[i].Opacity = endOp;
            }
            else
            {
                var opAnim = compositor.CreateScalarKeyFrameAnimation();
                opAnim.InsertKeyFrame(0f, startOp);
                opAnim.InsertKeyFrame(1f, endOp, linearEase);
                opAnim.Duration = stepDur;
                echoBarVisuals[i].StartAnimation("Opacity", opAnim);
            }
        }
    }

    private void ApplyStaticEchoVisuals()
    {
        const double fadeEdge = 66.0 * 0.45;
        for (var i = 0; i < echoBarVisuals.Length; i++)
        {
            var scaleY = (float)(CapsuleLayoutMetrics.ComputeEchoBarHeight(echoHistory[i]) / 24.0);
            echoBarVisuals[i].Scale = new Vector3(1f, scaleY, 1f);
            var maskAlpha = Math.Clamp((-2.0 + i * 5.0 + 1.5) / fadeEdge, 0, 1);
            echoBarVisuals[i].StopAnimation("Opacity");
            echoBarVisuals[i].Opacity = (float)(CapsuleLayoutMetrics.ComputeEchoBarOpacity(i) * maskAlpha);
        }
    }

    private static Color ToColor(CapsuleRgb c) => Color.FromArgb(255, c.R, c.G, c.B);
    private static Color ToColor(CapsuleRgba c) => Color.FromArgb(c.A, c.R, c.G, c.B);

    private static Color Lerp(Color a, Color b, double t) => Color.FromArgb(
        (byte)Math.Round(a.A + (b.A - a.A) * t),
        (byte)Math.Round(a.R + (b.R - a.R) * t),
        (byte)Math.Round(a.G + (b.G - a.G) * t),
        (byte)Math.Round(a.B + (b.B - a.B) * t));
}
