using System.Diagnostics;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using OFPlayer.WinUI.Core.Playback;
using OFPlayer_WinUI.Services;
using Windows.Foundation;

namespace OFPlayer_WinUI.Views.Capsule;

/// <summary>
/// Pure WinUI 3 Lyric Capsule view: handles live playback snapshots, appearance
/// changes, mouse/keyboard/wheel interactions, artwork loading, and hit-region sizing.
/// Rendering & animations live in <c>CapsuleSurfaceView.Motion.cs</c>.
/// </summary>
public sealed partial class CapsuleSurfaceView : UserControl
{
    private const string GlyphPlay = "\uE768";
    private const string GlyphPause = "\uE769";

    private readonly CapsuleArtworkHelper artworkHelper = new();
    private readonly DispatcherQueueTimer hitRegionTimer;
    private readonly DispatcherQueueTimer controlUnlockTimer;
    private readonly DispatcherQueueTimer playbackTickTimer;
    private readonly DispatcherQueueTimer echoTimer;
    private readonly double[] meterLevels = new double[8];

    private CapsuleAppearance appearance = CapsuleAppearance.Default;
    private CapsuleSnapshot snapshot = CapsuleSnapshot.Empty;
    private CapsuleProgressAnchor anchor = new(0, null, false, 0, 0, 0);
    private CapsuleRgb? artworkAccent;
    private CapsuleShape currentShape;
    private CapsuleDisplayCopy currentCopy;
    private string currentPrimaryKey = string.Empty;
    private string currentSecondKey = string.Empty;
    private string musicReadyText = string.Empty;

    private bool presentationActive;
    private bool pointerOverShell;
    private bool expanded;
    private bool dragging;
    private bool seekHovered;
    private bool seekFocused;
    private bool seekScrubbing;
    private double seekScrubMs;
    private double livePositionMs;
    private double displayProgressRatio;
    private bool controlLocked;
    private bool disposed;

    private double measuredPrimaryWidth;
    private double measuredSecondWidth;
    private double secondOverflowPx;
    private double wheelAccum;
    private long wheelLastInputMs;
    private long wheelLastStepMs;

    private readonly Dictionary<Button, bool> iconButtonHovered = new();
    private bool playButtonHovered;
    private Button? pointerPressedButton;
    private Button? lastInvokedButton;
    private long lastButtonInvokeMs;

    public event Action? PreviousRequested;
    public event Action? TogglePlaybackRequested;
    public event Action? NextRequested;
    public event Action<double>? SeekRequested;
    public event Action? CloseRequested;
    public event Action<double, double>? DragRequested;
    public event Action<double, bool, double, double>? HitRegionChanged;

    public CapsuleSurfaceView()
    {
        InitializeComponent();
        InitializeVisualResources();

        hitRegionTimer = DispatcherQueue.CreateTimer();
        hitRegionTimer.IsRepeating = false;
        hitRegionTimer.Tick += (_, _) => PublishHitRegion();

        controlUnlockTimer = DispatcherQueue.CreateTimer();
        controlUnlockTimer.IsRepeating = false;
        controlUnlockTimer.Interval = TimeSpan.FromMilliseconds(220);
        controlUnlockTimer.Tick += (_, _) => controlLocked = false;

        playbackTickTimer = DispatcherQueue.CreateTimer();
        playbackTickTimer.IsRepeating = false;
        playbackTickTimer.Tick += (_, _) => OnPlaybackTick();

        echoTimer = DispatcherQueue.CreateTimer();
        echoTimer.IsRepeating = true;
        echoTimer.Interval = TimeSpan.FromMilliseconds(CapsuleLayoutMetrics.EchoStepMs);
        echoTimer.Tick += (_, _) => OnEchoTimerTick();

        BindCapsuleButton(PreviousButton, () => TriggerControl(PreviousRequested));
        BindCapsuleButton(PlayPauseButton, () => TriggerControl(TogglePlaybackRequested));
        BindCapsuleButton(NextButton, () => TriggerControl(NextRequested));
        BindCapsuleButton(CloseButton, () => CloseRequested?.Invoke());

        artworkHelper.BitmapChanged += OnArtworkBitmapChanged;
        artworkHelper.AccentChanged += OnArtworkAccentChanged;

        ApplyLocalization();
        ApplyAppearance(CapsuleAppearance.Default, animate: false);
        ApplySnapshot(CapsuleSnapshot.Empty);
    }

    public bool IsDragging => dragging;

    public void ApplyTextScale(double scale) => InvalidateMeasure();

    public void SetPresentationActive(bool active)
    {
        if (disposed || presentationActive == active) return;
        presentationActive = active;
        if (active)
        {
            UpdateLivePlayback(forceCopyUpdate: true, forceProgressResync: true);
            SyncAllRuntimeMotion();
            PublishHitRegion();
        }
        else
        {
            SyncAllRuntimeMotion();
            hitRegionTimer.Stop();
            CancelSeekScrub();
            if (pointerOverShell || expanded)
            {
                pointerOverShell = false;
                SetExpanded(false, delayHitRegion: false);
            }
        }
    }

    public void NotifyDragEnded()
    {
        dragging = false;
        if (!pointerOverShell && !seekScrubbing)
            SetExpanded(false, delayHitRegion: true);
    }

    public void SetPointerInside(bool inside, bool leftButtonDown)
    {
        if (disposed || !presentationActive) return;
        if (inside)
        {
            if (pointerOverShell) return;
            pointerOverShell = true;
            SetExpanded(true, delayHitRegion: false);
            return;
        }

        if (!leftButtonDown && seekScrubbing) CancelSeekScrub();
        var needsClear = pointerOverShell || seekFocused || seekHovered || playButtonHovered ||
            pointerPressedButton is not null || expanded || iconButtonHovered.Values.Any(static v => v);
        if (!needsClear) return;

        // Win32 cursor has physically left the pill: clear stale hover/focus states and collapse even if XAML missed PointerExited.
        pointerOverShell = false;
        seekFocused = false;
        seekHovered = false;
        playButtonHovered = false;
        pointerPressedButton = null;
        PlayButtonScale.ScaleX = PlayButtonScale.ScaleY = 1.0;
        foreach (var key in iconButtonHovered.Keys.ToArray()) iconButtonHovered[key] = false;
        RefreshButtonBrushes();
        UpdateSeekThumbVisibility();
        if (!dragging && !seekScrubbing) SetExpanded(false, delayHitRegion: true);
    }

    public void CollapseForPositionReset()
    {
        pointerOverShell = false;
        CancelSeekScrub();
        SetExpanded(false, delayHitRegion: false);
    }

    public void ApplyLocalization()
    {
        musicReadyText = Localization.Get("capsule.musicReady");
        SetButtonLabels(PreviousButton, Localization.Get("player.previous"));
        SetButtonLabels(NextButton, Localization.Get("player.next"));
        SetButtonLabels(CloseButton, Localization.Get("capsule.close"));
        UpdatePlayPauseLabels();
        AutomationProperties.SetName(SeekHost, Localization.Get("capsule.progress"));
        if (snapshot.Timeline.Count == 0 && !snapshot.HasTrack)
            UpdateLivePlayback(forceCopyUpdate: true, forceProgressResync: false);
    }

    public void ApplyAppearance(CapsuleAppearance next, bool animate = true)
    {
        appearance = next.Normalize();
        var needsAccent = appearance.Accent == "cover" || appearance.Theme == "cover";
        artworkHelper.UpdateAccentNeed(needsAccent);

        UpdateTypographyAndWaveVisibility();
        if (appearance.Wave == "spectrum")
            UpdateSpectrumBars(animate: false);
        UpdateDiscVisuals();
        UpdateThemeColors(animate);
        UpdateLivePlayback(forceCopyUpdate: true, forceProgressResync: true);
        RecomputeShapeAndAnimate(animate);
        SyncAllRuntimeMotion();
    }

    public void ApplySnapshot(CapsuleSnapshot next)
    {
        var trackChanged = !string.Equals(snapshot.TrackId, next.TrackId, StringComparison.Ordinal) ||
            snapshot.LyricVersion != next.LyricVersion;
        snapshot = next;
        anchor = new(next.Seq, next.TrackId, next.IsPlaying, next.DurationMs, next.PositionMs, next.SentAtMs);
        if (!next.IsPlaying)
        {
            Array.Clear(meterLevels);
            UpdateSpectrumBars(animate: presentationActive);
        }

        var needsAccent = appearance.Accent == "cover" || appearance.Theme == "cover";
        artworkHelper.UpdateArtwork(next.ArtworkSource, needsAccent);

        UpdateControlsEnabledAndGlyphs();
        UpdateDiscVisuals();
        UpdateLivePlayback(forceCopyUpdate: true, forceProgressResync: true);
        if (trackChanged) ResetSecondMarquee();
        RecomputeShapeAndAnimate(animate: presentationActive);
        SyncAllRuntimeMotion();
    }

    public void ApplyProgressAnchor(CapsuleProgressAnchor next)
    {
        anchor = next;
        snapshot = snapshot with
        {
            Seq = next.Seq,
            IsPlaying = next.IsPlaying,
            DurationMs = next.DurationMs,
            PositionMs = next.PositionMs,
            SentAtMs = next.SentAtMs,
        };
        if (!next.IsPlaying)
        {
            Array.Clear(meterLevels);
            UpdateSpectrumBars(animate: presentationActive);
        }

        UpdateControlsEnabledAndGlyphs();
        UpdateLivePlayback(forceCopyUpdate: false, forceProgressResync: true);
        RecomputeShapeAndAnimate(animate: presentationActive);
        SyncAllRuntimeMotion();
    }

    public void ApplyMeterFrame(CapsuleMeterFrame frame)
    {
        if (frame.TrackId is not null && snapshot.TrackId is not null &&
            !string.Equals(frame.TrackId, snapshot.TrackId, StringComparison.Ordinal))
            return;

        if (frame.IsPlaying && anchor.IsPlaying)
            Array.Copy(frame.Levels, meterLevels, Math.Min(frame.Levels.Length, meterLevels.Length));
        else
            Array.Clear(meterLevels);

        if (appearance.Wave == "spectrum")
            UpdateSpectrumBars(animate: presentationActive);
        else if (appearance.Wave == "echo" && presentationActive && anchor.IsPlaying && !echoTimer.IsRunning)
            SyncEchoWaveformLoop();
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        presentationActive = false;
        StopAllGpuMotion();
        StopAllTimelines();
        playbackTickTimer.Stop();
        echoTimer.Stop();
        hitRegionTimer.Stop();
        controlUnlockTimer.Stop();
        artworkHelper.BitmapChanged -= OnArtworkBitmapChanged;
        artworkHelper.AccentChanged -= OnArtworkAccentChanged;
        artworkHelper.Dispose();
    }

    private void OnArtworkBitmapChanged(BitmapImage? bitmap)
    {
        if (disposed) return;
        CoverImage.Source = bitmap;
        CoverImage.Visibility = bitmap is not null ? Visibility.Visible : Visibility.Collapsed;
        CoverPlaceholderIcon.Visibility = bitmap is not null ? Visibility.Collapsed : Visibility.Visible;
        UpdateDiscVisuals();
    }

    private void OnArtworkAccentChanged(CapsuleRgb? accent)
    {
        if (disposed) return;
        artworkAccent = accent;
        UpdateThemeColors(animate: presentationActive);
    }

    private void UpdateDiscVisuals()
    {
        var hasCover = CoverImage.Source is not null;
        DiscSpindle.Visibility = hasCover && appearance.Spin ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateControlsEnabledAndGlyphs()
    {
        var hasTrack = snapshot.HasTrack;
        PreviousButton.IsEnabled = hasTrack;
        PlayPauseButton.IsEnabled = hasTrack;
        NextButton.IsEnabled = hasTrack;
        PreviousButton.Opacity = hasTrack ? 1.0 : 0.4;
        PlayPauseButton.Opacity = hasTrack ? 1.0 : 0.4;
        NextButton.Opacity = hasTrack ? 1.0 : 0.4;

        var seekEnabled = hasTrack && anchor.DurationMs > 0;
        SeekHost.Opacity = seekEnabled ? 1.0 : 0.44;
        if (!seekEnabled && seekScrubbing) CancelSeekScrub();

        PlayPauseIcon.Glyph = anchor.IsPlaying ? GlyphPause : GlyphPlay;
        UpdatePlayPauseLabels();
        DurationText.Text = CapsulePlaybackLogic.FormatTime(anchor.DurationMs);
    }

    private void UpdatePlayPauseLabels() =>
        SetButtonLabels(PlayPauseButton, Localization.Get(anchor.IsPlaying ? "player.pause" : "player.play"));

    private static void SetButtonLabels(Button button, string text)
    {
        AutomationProperties.SetName(button, text);
        ToolTipService.SetToolTip(button, text);
    }

    private void UpdateTypographyAndWaveVisibility()
    {
        var metrics = CapsuleLayoutMetrics.ResolveMetrics(appearance);
        PrimaryMeasureText.FontSize = metrics.FontSize;
        SecondMeasureText.FontSize = metrics.SecondFontSize;
        PrimarySlot.MinHeight = Math.Ceiling(metrics.FontSize * 1.3);

        EchoWaveViewport.Visibility = appearance.Wave == "echo" ? Visibility.Visible : Visibility.Collapsed;
        SpectrumWaveHost.Visibility = appearance.Wave == "spectrum" ? Visibility.Visible : Visibility.Collapsed;
        WaveHost.Visibility = appearance.Wave == "off" ? Visibility.Collapsed : Visibility.Visible;
    }

    private void MeasureCopyTexts(string primaryText, string secondText)
    {
        PrimaryMeasureText.Text = primaryText;
        PrimaryMeasureText.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        measuredPrimaryWidth = PrimaryMeasureText.DesiredSize.Width;

        SecondMeasureText.Text = secondText;
        SecondMeasureText.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        measuredSecondWidth = SecondMeasureText.DesiredSize.Width;
        SecondSlot.Height = SecondMeasureText.DesiredSize.Height;

        UpdateSecondLineOverflow();
    }

    private void UpdateSecondLineOverflow()
    {
        var slotWidth = SecondSlot.ActualWidth;
        SecondSlotClip.Rect = new Rect(0, 0, slotWidth, Math.Max(SecondSlot.ActualHeight, 48));
        if (slotWidth <= 0 || measuredSecondWidth <= 0)
        {
            secondOverflowPx = 0;
            return;
        }

        secondOverflowPx = measuredSecondWidth > slotWidth ? Math.Ceiling(measuredSecondWidth) + 4 - slotWidth : 0;
    }

    private void RecomputeShapeAndAnimate(bool animate)
    {
        var measureWidth = Math.Max(measuredPrimaryWidth, appearance.SecondLine == "none" ? 0 : measuredSecondWidth);
        var nextShape = CapsuleLayoutMetrics.ComputeShape(
            appearance, snapshot.HasTrack, anchor.IsPlaying, expanded, seekScrubbing,
            currentCopy.PrimaryText, measureWidth);

        var changed = nextShape != currentShape;
        currentShape = nextShape;
        ApplyShape(nextShape, animate);
        if (changed) ScheduleHitRegion(delayMs: 0);
    }

    private void SetExpanded(bool value, bool delayHitRegion)
    {
        if (!value && seekScrubbing) return;
        if (expanded != value)
        {
            expanded = value;
            RecomputeShapeAndAnimate(animate: presentationActive);
        }

        ScheduleHitRegion(delayHitRegion ? CapsuleLayoutMetrics.HitRegionCollapseDelayMs : 0);
    }

    private void ScheduleHitRegion(int delayMs)
    {
        hitRegionTimer.Stop();
        if (delayMs <= 0)
        {
            PublishHitRegion();
            return;
        }

        hitRegionTimer.Interval = TimeSpan.FromMilliseconds(delayMs);
        hitRegionTimer.Start();
    }

    private void PublishHitRegion()
    {
        if (disposed) return;
        HitRegionChanged?.Invoke(
            currentShape.Width,
            currentShape.HasExpandedHitRegion,
            currentShape.CollapsedHitHeight,
            currentShape.ExpandedHitHeight);
    }
}
