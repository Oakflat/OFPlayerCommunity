using System.Diagnostics;
using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using OFPlayer.WinUI.Core.Lyrics;
using OFPlayer_WinUI.Services;
using Windows.System;
using Windows.UI.Core;

namespace OFPlayer_WinUI.Views;

/// <summary>
/// Playback clock interpolation, seek scrubbing, footer auto-hide, responsive stage
/// layout, staged enter/leave motion, and keyboard/pointer shortcuts for <see cref="ImmersiveOverlayView"/>.
/// </summary>
public sealed partial class ImmersiveOverlayView
{
    private double CurrentPlaybackSeconds()
    {
        if (!playing) return anchorPositionSeconds;
        var elapsed = Stopwatch.GetElapsedTime(anchorTick, Stopwatch.GetTimestamp()).TotalSeconds;
        var next = anchorPositionSeconds + Math.Max(0, elapsed);
        return durationSeconds > 0 ? Math.Min(durationSeconds, next) : next;
    }

    private void SetPlaybackClockLoop(bool active)
    {
        if (!active)
        {
            if (playbackLoopAttached)
            {
                playbackLoopAttached = false;
                CompositionTarget.Rendering -= OnPlaybackClockRendering;
            }
            playbackClockTimer.Stop();
            return;
        }
        SyncPlaybackClockMode();
    }

    private void SyncPlaybackClockMode()
    {
        if (closed || !presentationActive || !playing)
        {
            if (playbackLoopAttached)
            {
                playbackLoopAttached = false;
                CompositionTarget.Rendering -= OnPlaybackClockRendering;
            }
            playbackClockTimer.Stop();
            return;
        }

        // Only attach display-rate CompositionTarget.Rendering for TTML per-word karaoke sweeps.
        // Ordinary LRC lines and the progress bar tick cleanly at 5Hz (and 0Hz when footer is hidden & no lyrics).
        var needsHighRate = hasLyrics && LyricsView.HasTimedWords;
        var needsLowRate = !needsHighRate && (hasLyrics || !footerCollapsed);

        if (needsHighRate)
        {
            playbackClockTimer.Stop();
            if (!playbackLoopAttached)
            {
                playbackLoopAttached = true;
                CompositionTarget.Rendering += OnPlaybackClockRendering;
            }
        }
        else
        {
            if (playbackLoopAttached)
            {
                playbackLoopAttached = false;
                CompositionTarget.Rendering -= OnPlaybackClockRendering;
            }
            if (needsLowRate) { if (!playbackClockTimer.IsRunning) playbackClockTimer.Start(); }
            else playbackClockTimer.Stop();
        }
    }

    private void OnPlaybackClockRendering(object? sender, object args) => OnPlaybackClockTick();

    private void OnPlaybackClockTick()
    {
        if (closed || !presentationActive || !playing) { SetPlaybackClockLoop(false); return; }
        var pos = CurrentPlaybackSeconds();
        if (!seekScrubbing)
        {
            displayPositionSeconds = pos;
            if (!footerCollapsed) UpdateTimeAndSeekUi(pos);
        }
        if (hasLyrics) LyricsView.UpdateTime(LyricTimeline.ToMs(pos));
    }

    private void UpdateTimeAndSeekUi(double seconds)
    {
        var shown = Math.Max(0, seconds);
        var shownSec = double.IsFinite(shown) ? (int)Math.Floor(shown) : 0;
        var durSec = double.IsFinite(durationSeconds) && durationSeconds > 0 ? (int)Math.Floor(durationSeconds) : 0;
        if (shownSec != lastDisplayedSec || durSec != lastDisplayedDurSec)
        {
            lastDisplayedSec = shownSec;
            lastDisplayedDurSec = durSec;
            TimeReadoutText.Text = $"{FormatClock(shownSec)} / {FormatClock(durSec)}";
        }
        var ratio = durationSeconds > 0 ? Math.Clamp(shown / durationSeconds, 0, 1) : 0;
        seekFillVisual.Scale = new Vector3((float)ratio, 1f, 1f);
        var w = SeekHost.ActualWidth;
        if (w > 0)
        {
            var tx = (float)Math.Clamp(ratio * w - 6, 0, Math.Max(0, w - 12));
            seekThumbVisual.Properties.InsertVector3("Translation", new Vector3(tx, 0f, 0f));
        }
    }

    private static string FormatClock(int safeSeconds)
    {
        var safe = Math.Max(0, safeSeconds);
        return $"{safe / 60}:{safe % 60:00}";
    }

    private void ScheduleFooterAutoHide()
    {
        footerHideTimer.Stop();
        if (!presentationActive || footerPinned || footerHovering || seekScrubbing) return;
        footerHideTimer.Start();
    }

    private void SetFooterCollapsed(bool collapsed, bool immediate = false)
    {
        if (footerCollapsed == collapsed && !immediate) return;
        footerCollapsed = collapsed;
        if (!collapsed && !seekScrubbing) UpdateTimeAndSeekUi(CurrentPlaybackSeconds());
        SyncPlaybackClockMode();
        var v = ElementCompositionPreview.GetElementVisual(FooterBar);
        var targetY = collapsed ? 112f : 0f;
        var targetOp = collapsed ? 0f : 1f;

        if (immediate || !Motion.Enabled)
        {
            v.StopAnimation("Opacity");
            v.StopAnimation("Translation");
            v.Opacity = targetOp;
            v.Properties.InsertVector3("Translation", new Vector3(0f, targetY, 0f));
            return;
        }

        var c = v.Compositor;
        var ease = Motion.Ease(c, collapsed ? ExitEase : EnterEase);
        var dur = TimeSpan.FromMilliseconds(380);
        var op = c.CreateScalarKeyFrameAnimation();
        op.InsertKeyFrame(1f, targetOp, ease);
        op.Duration = dur;
        var tr = c.CreateVector3KeyFrameAnimation();
        tr.InsertKeyFrame(1f, new Vector3(0f, targetY, 0f), ease);
        tr.Duration = dur;
        v.StartAnimation("Opacity", op);
        v.StartAnimation("Translation", tr);
    }

    private void RecordActivity()
    {
        if (!presentationActive || footerPinned) return;
        var now = Environment.TickCount64;
        if (!footerCollapsed && now - lastFooterActivityMs < FooterActivityThrottleMs) return;
        lastFooterActivityMs = now;
        SetFooterCollapsed(false);
        ScheduleFooterAutoHide();
    }

    private void OnRootSizeChanged(object sender, SizeChangedEventArgs e) => UpdateResponsiveStageLayout(animateShift: false);

    private void OnUpNextReserveChanged(double pixels)
    {
        upNextReservePx = pixels;
        UpdateResponsiveStageLayout(animateShift: presentationActive);
    }

    private void UpdateResponsiveStageLayout(bool animateShift)
    {
        var w = ActualWidth > 0 ? ActualWidth : 1280;
        var h = ActualHeight > 0 ? ActualHeight : 800;
        var sideMargin = w * 0.08;
        var stagePadX = w * 0.06;
        var rightPad = hasLyrics && upNextReservePx > 0 ? Math.Max(stagePadX, upNextReservePx) : stagePadX;
        MainStage.Padding = new Thickness(stagePadX, 70, rightPad, 115);
        MainStage.ColumnSpacing = hasLyrics ? Math.Clamp(w * 0.04, 24, 64) : 0;

        var artSize = Math.Min(Math.Clamp(w * 0.30, 220, 440), h * 0.46);
        ArtworkCard.Width = ArtworkCard.Height = artSize;
        UpdateArtworkShadowSize(artSize);

        var hideCover = hasLyrics && (w <= 640 || (upNextReservePx > 0 && w <= 1240));
        ArtworkHost.Visibility = hideCover ? Visibility.Collapsed : Visibility.Visible;
        ArtworkColumn.Width = hasLyrics
            ? (hideCover ? new GridLength(0) : GridLength.Auto)
            : new GridLength(1, GridUnitType.Star);
        LyricsColumn.Width = hasLyrics ? new GridLength(1, GridUnitType.Star) : new GridLength(0);

        var shiftX = 0.0;
        if (!hasLyrics && upNextReservePx > 0)
        {
            var minX = 24 + artSize / 2 - w / 2;
            var desiredX = w / 2 - upNextReservePx - artSize / 2 - 24;
            shiftX = Math.Clamp(desiredX, Math.Min(minX, 0), 0);
        }
        if (double.IsNaN(lastArtworkShiftX) || Math.Abs(shiftX - lastArtworkShiftX) >= 0.5)
        {
            lastArtworkShiftX = shiftX;
            if (animateShift && Motion.Enabled)
            {
                var c = artworkHostVisual.Compositor;
                var anim = c.CreateVector3KeyFrameAnimation();
                anim.InsertKeyFrame(1f, new Vector3((float)shiftX, 0f, 0f), Motion.Ease(c, EnterEase));
                anim.Duration = TimeSpan.FromMilliseconds(420);
                artworkHostVisual.StartAnimation("Translation", anim);
            }
            else
            {
                artworkHostVisual.StopAnimation("Translation");
                artworkHostVisual.Properties.InsertVector3("Translation", new Vector3((float)shiftX, 0f, 0f));
            }
        }

        TrackTitleText.FontSize = Math.Clamp(w * 0.022, 20, 30);
        MetaBlock.Margin = new Thickness(sideMargin, 0, 0, 132);
        var maxMetaWidth = upNextReservePx > 0 ? Math.Min(w * 0.6, Math.Max(180, w * 0.92 - upNextReservePx)) : (w <= 640 ? w * 0.85 : w * 0.6);
        MetaBlock.MaxWidth = Math.Max(160, maxMetaWidth);
        FooterBar.Padding = new Thickness(sideMargin, 12, sideMargin, 24);
    }

    private void PlayEnterAnimation()
    {
        if (!Motion.Enabled) return;
        ElementCompositionPreview.GetElementVisual(MainStage).Opacity = 1f;
        AnimateSlideFadeIn(ArtworkCard, 16f, 460, 40);
        AnimateSlideFadeIn(MetaBlock, 8f, 320, 60);
        AnimateSlideFadeIn(ActionsBar, 8f, 320, 60);
        if (hasLyrics) AnimateSlideFadeIn(LyricsStageHost, 8f, 320, 80);
        AnimateSlideFadeIn(FooterBar, 26f, 380, 80);
    }

    private void PlayLeaveAnimation()
    {
        if (!Motion.Enabled) return;
        var v = ElementCompositionPreview.GetElementVisual(MainStage);
        var c = v.Compositor;
        var op = c.CreateScalarKeyFrameAnimation();
        op.InsertKeyFrame(1f, 0.85f, Motion.Ease(c, ExitEase));
        op.Duration = TimeSpan.FromMilliseconds(220);
        v.StartAnimation("Opacity", op);
    }

    private static void AnimateSlideFadeIn(UIElement element, float fromY, int durationMs, int delayMs)
    {
        var v = ElementCompositionPreview.GetElementVisual(element);
        var c = v.Compositor;
        var ease = Motion.Ease(c, EnterEase);
        var delay = TimeSpan.FromMilliseconds(delayMs);
        var dur = TimeSpan.FromMilliseconds(durationMs);

        var op = c.CreateScalarKeyFrameAnimation();
        op.InsertKeyFrame(0f, 0f);
        op.InsertKeyFrame(1f, 1f, ease);
        op.DelayTime = delay;
        op.DelayBehavior = AnimationDelayBehavior.SetInitialValueBeforeDelay;
        op.Duration = dur;

        var tr = c.CreateVector3KeyFrameAnimation();
        tr.InsertKeyFrame(0f, new Vector3(0f, fromY, 0f));
        tr.InsertKeyFrame(1f, Vector3.Zero, ease);
        tr.DelayTime = delay;
        tr.DelayBehavior = AnimationDelayBehavior.SetInitialValueBeforeDelay;
        tr.Duration = dur;

        v.StartAnimation("Opacity", op);
        v.StartAnimation("Translation", tr);
    }

    private void OnRootPointerActivity(object sender, PointerRoutedEventArgs e) => RecordActivity();

    private void OnRootPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        RecordActivity();
        if (e.GetCurrentPoint(this).Properties.PointerUpdateKind == PointerUpdateKind.XButton1Pressed)
        {
            e.Handled = true;
            CloseRequested?.Invoke(this, EventArgs.Empty);
        }
    }

    private void OnRootKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (!presentationActive) return;
        RecordActivity();

        var ctrl = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(CoreVirtualKeyStates.Down);
        var alt = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Menu).HasFlag(CoreVirtualKeyStates.Down);
        var shift = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift).HasFlag(CoreVirtualKeyStates.Down);

        if (UpNextLayer.TryHandleShortcut(e.Key, ctrl, alt, shift))
        {
            e.Handled = true;
            return;
        }
        if (UpNextLayer.PanelHasFocus) return;

        if (e.Key == VirtualKey.Escape)
        {
            e.Handled = true;
            CloseRequested?.Invoke(this, EventArgs.Empty);
        }
        else if (e.Key == VirtualKey.Space)
        {
            e.Handled = true;
            _ = TogglePlayAsync();
        }
        else if (e.Key == VirtualKey.Right)
        {
            e.Handled = true;
            _ = SeekToSecondsAsync(Math.Min(durationSeconds > 0 ? durationSeconds : double.PositiveInfinity, CurrentPlaybackSeconds() + 5));
        }
        else if (e.Key == VirtualKey.Left)
        {
            e.Handled = true;
            _ = SeekToSecondsAsync(Math.Max(0, CurrentPlaybackSeconds() - 5));
        }
    }

    private void OnPinFooterClicked(object sender, RoutedEventArgs e)
    {
        footerPinned = !footerPinned;
        PinFooterIcon.Glyph = footerPinned ? "\uE718" : "\uE77A";
        PinFooterButton.Background = footerPinned ? glassActiveBg : glassNormalBg;
        UpdateActionLabels();
        SetFooterCollapsed(false);
        if (footerPinned) footerHideTimer.Stop();
        else ScheduleFooterAutoHide();
    }

    private void OnToggleTaskbarClicked(object sender, RoutedEventArgs e) => ToggleTaskbarRequested?.Invoke(this, EventArgs.Empty);
    private void OnCloseClicked(object sender, RoutedEventArgs e) => CloseRequested?.Invoke(this, EventArgs.Empty);
    private void OnPreviousClicked(object sender, RoutedEventArgs e) { if (viewModel is { } vm) _ = vm.PlayPreviousAsync(); }
    private void OnPlayPauseClicked(object sender, RoutedEventArgs e) => _ = TogglePlayAsync();
    private void OnNextClicked(object sender, RoutedEventArgs e) { if (viewModel is { } vm) _ = vm.PlayNextAsync(); }

    private async Task TogglePlayAsync()
    {
        if (viewModel is { } vm) await vm.TogglePlaybackAsync();
    }

    private async Task SeekToSecondsAsync(double seconds)
    {
        var clamped = Math.Clamp(seconds, 0, durationSeconds > 0 ? durationSeconds : Math.Max(0, seconds));
        anchorPositionSeconds = clamped;
        anchorTick = Stopwatch.GetTimestamp();
        displayPositionSeconds = clamped;
        UpdateTimeAndSeekUi(clamped);
        LyricsView.UpdateTime(LyricTimeline.ToMs(clamped), forceImmediateScroll: true);
        if (viewModel is { } vm) await vm.SeekAsync(clamped);
    }

    private void OnVolumeValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        var pct = Math.Clamp(e.NewValue, 0, 100);
        if (pct > 0.5) lastAudibleVolumePct = pct;
        UpdateVolumeIcon(pct);
        if (suppressVolumeEvent || !presentationActive || viewModel is null) return;
        _ = viewModel.SetVolumePersistedAsync(pct / 100.0);
    }

    private void OnVolumeMuteClicked(object sender, RoutedEventArgs e)
    {
        if (!presentationActive || viewModel is null) return;
        var current = VolumeSlider.Value;
        var target = current > 0.5 ? 0 : Math.Clamp(lastAudibleVolumePct, 5, 100);
        if (current > 0.5) lastAudibleVolumePct = current;
        VolumeSlider.Value = target;
    }

    private void OnVolumePointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        if (!presentationActive || viewModel is null) return;
        var delta = e.GetCurrentPoint(this).Properties.MouseWheelDelta;
        if (delta == 0) return;
        var step = delta > 0 ? 5.0 : -5.0;
        VolumeSlider.Value = Math.Clamp(Math.Round(VolumeSlider.Value + step), 0, 100);
        e.Handled = true;
    }

    private void OnQuietButtonEntered(object sender, PointerRoutedEventArgs e)
    {
        if (sender is Button b) b.Background = quietHoverBg;
    }

    private void OnQuietButtonExited(object sender, PointerRoutedEventArgs e)
    {
        if (sender is Button b) b.Background = quietTransparentBg;
    }

    private void UpdateVolumeIcon(double pct)
    {
        VolumeIcon.Glyph = pct switch
        {
            <= 0.5 => "\uE74F",
            <= 33 => "\uE993",
            <= 66 => "\uE994",
            _ => "\uE995",
        };
    }

    private void OnFooterPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        footerHovering = true;
        footerHideTimer.Stop();
        SetFooterCollapsed(false);
    }

    private void OnFooterPointerExited(object sender, PointerRoutedEventArgs e)
    {
        footerHovering = false;
        ScheduleFooterAutoHide();
    }

    private void OnGlassButtonEntered(object sender, PointerRoutedEventArgs e)
    {
        if (sender is Button b) b.Background = ReferenceEquals(b, PinFooterButton) && footerPinned ? glassActiveBg : glassHoverBg;
    }

    private void OnGlassButtonExited(object sender, PointerRoutedEventArgs e)
    {
        if (sender is Button b) b.Background = ReferenceEquals(b, PinFooterButton) && footerPinned ? glassActiveBg : glassNormalBg;
    }

    private void OnTransportButtonEntered(object sender, PointerRoutedEventArgs e)
    {
        if (sender is Button b) b.Background = ReferenceEquals(b, PlayPauseButton) ? primaryHoverBg : glassHoverBg;
    }

    private void OnTransportButtonExited(object sender, PointerRoutedEventArgs e)
    {
        if (sender is Button b) b.Background = ReferenceEquals(b, PlayPauseButton) ? primaryNormalBg : glassNormalBg;
    }

    private double SeekSecondsFromPointer(PointerRoutedEventArgs e)
    {
        var w = SeekHost.ActualWidth;
        if (w <= 0 || durationSeconds <= 0) return seekScrubSeconds;
        var ratio = Math.Clamp(e.GetCurrentPoint(SeekHost).Position.X / w, 0, 1);
        return ratio * durationSeconds;
    }

    private void OnSeekHostSizeChanged(object sender, SizeChangedEventArgs e) => UpdateTimeAndSeekUi(seekScrubbing ? seekScrubSeconds : displayPositionSeconds);
    private void OnSeekPointerEntered(object sender, PointerRoutedEventArgs e) => SeekThumb.Opacity = durationSeconds > 0 ? 1 : 0;
    private void OnSeekPointerExited(object sender, PointerRoutedEventArgs e) { if (!seekScrubbing) SeekThumb.Opacity = 0; }

    private void OnSeekPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (durationSeconds <= 0 || !e.GetCurrentPoint(SeekHost).Properties.IsLeftButtonPressed) return;
        seekScrubSeconds = SeekSecondsFromPointer(e);
        if (!SeekHost.CapturePointer(e.Pointer))
        {
            _ = SeekToSecondsAsync(seekScrubSeconds);
            e.Handled = true;
            return;
        }
        seekScrubbing = true;
        SeekThumb.Opacity = 1;
        UpdateTimeAndSeekUi(seekScrubSeconds);
        e.Handled = true;
    }

    private void OnSeekPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!seekScrubbing) return;
        seekScrubSeconds = SeekSecondsFromPointer(e);
        UpdateTimeAndSeekUi(seekScrubSeconds);
        e.Handled = true;
    }

    private void OnSeekPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!seekScrubbing) return;
        var target = SeekSecondsFromPointer(e);
        seekScrubbing = false;
        SeekHost.ReleasePointerCapture(e.Pointer);
        SeekThumb.Opacity = 0;
        _ = SeekToSecondsAsync(target);
        ScheduleFooterAutoHide();
        e.Handled = true;
    }

    private void OnSeekPointerCanceled(object sender, PointerRoutedEventArgs e) { seekScrubbing = false; SeekThumb.Opacity = 0; }
    private void OnSeekPointerCaptureLost(object sender, PointerRoutedEventArgs e) { seekScrubbing = false; SeekThumb.Opacity = 0; }

    private void ApplyLocalization()
    {
        UpdateActionLabels();
        SetButtonLabel(PreviousButton, Localization.Get("player.previous"));
        SetButtonLabel(NextButton, Localization.Get("player.next"));
        UpdatePlayPauseLabels();
        AutomationProperties.SetName(SeekHost, Localization.Get("player.position"));
        SetButtonLabel(VolumeMuteButton, Localization.Get("player.volume"));
        AutomationProperties.SetName(VolumeSlider, Localization.Get("player.volume"));
        UpdateMetadataHeading();
    }

    private void UpdateActionLabels()
    {
        SetButtonLabel(PinFooterButton, Localization.Get(footerPinned ? "immersive.unpinControls" : "immersive.pinControls"));
        SetButtonLabel(TaskbarButton, Localization.Get(taskbarHidden ? "settings.appearance.taskbar.show" : "settings.appearance.taskbar.hide"));
        AutomationProperties.SetName(CloseButton, Localization.Get("immersive.exit"));
        ToolTipService.SetToolTip(CloseButton, Localization.Get("immersive.exitTip"));
    }

    private void UpdatePlayPauseLabels() =>
        SetButtonLabel(PlayPauseButton, Localization.Get(playing ? "player.pause" : "player.play"));

    private static void SetButtonLabel(FrameworkElement button, string label)
    {
        AutomationProperties.SetName(button, label);
        ToolTipService.SetToolTip(button, label);
    }
}
