using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using OFPlayer.WinUI.Core.Playback;
using Windows.Foundation;
using Windows.System;

namespace OFPlayer_WinUI.Views.Capsule;

/// <summary>
/// Pointer, wheel, toolbar button, and seek slider interactions for <see cref="CapsuleSurfaceView"/>.
/// </summary>
public sealed partial class CapsuleSurfaceView
{
    private void BindCapsuleButton(Button button, Action onInvoke)
    {
        button.AddHandler(PointerPressedEvent, new PointerEventHandler((_, e) =>
        {
            if (!button.IsEnabled) return;
            if (!e.GetCurrentPoint(button).Properties.IsLeftButtonPressed) return;
            pointerPressedButton = button;
            if (ReferenceEquals(button, PlayPauseButton))
                PlayButtonScale.ScaleX = PlayButtonScale.ScaleY = 0.94;
        }), true);

        button.AddHandler(PointerReleasedEvent, new PointerEventHandler((_, e) =>
        {
            if (ReferenceEquals(button, PlayPauseButton))
                PlayButtonScale.ScaleX = PlayButtonScale.ScaleY = 1.0;
            if (!ReferenceEquals(pointerPressedButton, button)) return;
            pointerPressedButton = null;
            if (!button.IsEnabled) return;
            var pos = e.GetCurrentPoint(button).Position;
            if (pos.X < -4 || pos.Y < -4 || pos.X > button.ActualWidth + 4 || pos.Y > button.ActualHeight + 4) return;
            e.Handled = true;
            InvokeCapsuleButton(button, onInvoke);
        }), true);

        button.AddHandler(PointerCanceledEvent, new PointerEventHandler((_, _) =>
        {
            if (ReferenceEquals(pointerPressedButton, button)) pointerPressedButton = null;
            if (ReferenceEquals(button, PlayPauseButton))
                PlayButtonScale.ScaleX = PlayButtonScale.ScaleY = 1.0;
        }), true);

        button.AddHandler(PointerCaptureLostEvent, new PointerEventHandler((_, _) =>
        {
            // Do not clear pointerPressedButton here: on WS_EX_NOACTIVATE windows ButtonBase
            // can lose or release capture before our PointerReleased handler runs.
            if (ReferenceEquals(button, PlayPauseButton))
                PlayButtonScale.ScaleX = PlayButtonScale.ScaleY = 1.0;
        }), true);
    }

    private void InvokeCapsuleButton(Button button, Action onInvoke)
    {
        var now = Environment.TickCount64;
        if (ReferenceEquals(lastInvokedButton, button) && now - lastButtonInvokeMs < 180) return;
        lastInvokedButton = button;
        lastButtonInvokeMs = now;
        if (ReferenceEquals(pointerPressedButton, button)) pointerPressedButton = null;
        onInvoke();
    }

    private void OnShellPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        pointerOverShell = true;
        SetExpanded(true, delayHitRegion: false);
    }

    private void OnShellPointerExited(object sender, PointerRoutedEventArgs e)
    {
        pointerOverShell = false;
        seekFocused = false;
        if (!dragging && !seekScrubbing)
            SetExpanded(false, delayHitRegion: true);
    }

    private void OnPrimaryRowPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (appearance.Locked) return;
        var point = e.GetCurrentPoint(RootViewport);
        if (!point.Properties.IsLeftButtonPressed) return;
        dragging = true;
        SetExpanded(true, delayHitRegion: false);
        DragRequested?.Invoke(point.Position.X, point.Position.Y);
        e.Handled = true;
    }

    private void OnPrimaryRowPointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        if (currentShape.IsMini || !snapshot.HasTrack || anchor.DurationMs <= 0 || snapshot.Timeline.Count == 0)
            return;

        var props = e.GetCurrentPoint(PrimaryRow).Properties;
        if (props.IsHorizontalMouseWheel || props.MouseWheelDelta == 0) return;

        // WinUI MouseWheelDelta is positive when scrolling up; invert to match DOM deltaY.
        var deltaY = -props.MouseWheelDelta;
        var now = Environment.TickCount64;
        if (now - wheelLastInputMs > 350 || (wheelAccum != 0 && Math.Sign(wheelAccum) != Math.Sign(deltaY)))
            wheelAccum = 0;

        wheelLastInputMs = now;
        wheelAccum += deltaY;
        if (Math.Abs(wheelAccum) < 30 || now - wheelLastStepMs < 120) return;

        var direction = wheelAccum > 0 ? 1 : -1;
        wheelAccum = 0;
        var lead = CapsulePlaybackLogic.RenderLeadMs(snapshot.LyricSource);
        var target = CapsulePlaybackLogic.FindAdjacentLyric(
            snapshot.Timeline, livePositionMs, currentCopy.DisplayedLineIndex, direction, lead);
        if (target is null) return;

        wheelLastStepMs = now;
        e.Handled = true;
        CommitSeekMs(target.StartMs);
    }

    private void TriggerControl(Action? action)
    {
        if (!snapshot.HasTrack || controlLocked) return;
        controlLocked = true;
        controlUnlockTimer.Stop();
        controlUnlockTimer.Start();
        action?.Invoke();
    }

    private void OnPreviousClicked(object sender, RoutedEventArgs e) => InvokeCapsuleButton(PreviousButton, () => TriggerControl(PreviousRequested));
    private void OnPlayPauseClicked(object sender, RoutedEventArgs e) => InvokeCapsuleButton(PlayPauseButton, () => TriggerControl(TogglePlaybackRequested));
    private void OnNextClicked(object sender, RoutedEventArgs e) => InvokeCapsuleButton(NextButton, () => TriggerControl(NextRequested));
    private void OnCloseClicked(object sender, RoutedEventArgs e) => InvokeCapsuleButton(CloseButton, () => CloseRequested?.Invoke());

    private void OnToolbarIconPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (sender is Button button && button.IsEnabled)
        {
            iconButtonHovered[button] = true;
            RefreshButtonBrushes();
        }
    }

    private void OnToolbarIconPointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (sender is Button button)
        {
            iconButtonHovered[button] = false;
            RefreshButtonBrushes();
        }
    }

    private void OnPlayButtonPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        playButtonHovered = true;
        RefreshButtonBrushes();
    }

    private void OnPlayButtonPointerExited(object sender, PointerRoutedEventArgs e)
    {
        playButtonHovered = false;
        PlayButtonScale.ScaleX = PlayButtonScale.ScaleY = 1.0;
        RefreshButtonBrushes();
    }

    private bool SeekEnabled => snapshot.HasTrack && anchor.DurationMs > 0;

    private double PositionFromSeekPointer(PointerRoutedEventArgs e)
    {
        var width = SeekHost.ActualWidth;
        if (width <= 0) return seekScrubMs;
        var ratio = Math.Clamp(e.GetCurrentPoint(SeekHost).Position.X / width, 0, 1);
        return Math.Clamp(ratio * anchor.DurationMs, 0, anchor.DurationMs);
    }

    private void OnSeekPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        seekHovered = true;
        UpdateSeekThumbVisibility();
    }

    private void OnSeekPointerExited(object sender, PointerRoutedEventArgs e)
    {
        seekHovered = false;
        UpdateSeekThumbVisibility();
    }

    private void OnSeekGotFocus(object sender, RoutedEventArgs e)
    {
        seekFocused = true;
        SetExpanded(true, delayHitRegion: false);
        UpdateSeekThumbVisibility();
    }

    private void OnSeekLostFocus(object sender, RoutedEventArgs e)
    {
        seekFocused = false;
        UpdateSeekThumbVisibility();
        if (!pointerOverShell && !dragging && !seekScrubbing)
            SetExpanded(false, delayHitRegion: true);
    }

    private void OnSeekPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (!SeekEnabled) return;
        if (!e.GetCurrentPoint(SeekHost).Properties.IsLeftButtonPressed) return;
        seekScrubMs = PositionFromSeekPointer(e);
        if (!SeekHost.CapturePointer(e.Pointer))
        {
            CommitSeekMs(seekScrubMs);
            e.Handled = true;
            return;
        }
        seekScrubbing = true;
        SetExpanded(true, delayHitRegion: false);
        UpdateSeekThumbVisibility();
        UpdateDisplayedProgressAndCopy(seekScrubMs, forceCopyUpdate: false);
        e.Handled = true;
    }

    private void OnSeekPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!seekScrubbing) return;
        seekScrubMs = PositionFromSeekPointer(e);
        UpdateDisplayedProgressAndCopy(seekScrubMs, forceCopyUpdate: false);
        e.Handled = true;
    }

    private void OnSeekPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!seekScrubbing) return;
        var targetMs = PositionFromSeekPointer(e);
        seekScrubbing = false;
        SeekHost.ReleasePointerCapture(e.Pointer);
        UpdateSeekThumbVisibility();
        CommitSeekMs(targetMs);
        if (!pointerOverShell && !seekFocused) SetExpanded(false, delayHitRegion: true);
        e.Handled = true;
    }

    private void OnSeekPointerCanceled(object sender, PointerRoutedEventArgs e) => CancelSeekScrub();
    private void OnSeekPointerCaptureLost(object sender, PointerRoutedEventArgs e) => CancelSeekScrub();

    private void CancelSeekScrub()
    {
        if (!seekScrubbing) return;
        seekScrubbing = false;
        UpdateSeekThumbVisibility();
        UpdateDisplayedProgressAndCopy(livePositionMs, forceCopyUpdate: true, forceProgressResync: true);
        if (!pointerOverShell && !dragging)
            SetExpanded(false, delayHitRegion: true);
    }

    private void OnSeekKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (!SeekEnabled) return;
        var duration = (double)anchor.DurationMs;
        var smallStep = Math.Max(1000, Math.Min(duration / 100.0, 5000));
        var largeStep = Math.Max(smallStep, Math.Min(duration / 10.0, 30000));
        var current = seekScrubbing ? seekScrubMs : livePositionMs;
        double? target = e.Key switch
        {
            VirtualKey.Left or VirtualKey.Down => current - smallStep,
            VirtualKey.Right or VirtualKey.Up => current + smallStep,
            VirtualKey.PageDown => current - largeStep,
            VirtualKey.PageUp => current + largeStep,
            VirtualKey.Home => 0,
            VirtualKey.End => duration,
            _ => null,
        };
        if (target is null) return;
        e.Handled = true;
        CommitSeekMs(Math.Clamp(target.Value, 0, duration));
    }

    private void CommitSeekMs(double targetMs)
    {
        var clamped = Math.Clamp(targetMs, 0, Math.Max(0, anchor.DurationMs));
        livePositionMs = clamped;
        anchor = anchor with
        {
            PositionMs = (long)Math.Round(clamped),
            SentAtMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
        };
        UpdateDisplayedProgressAndCopy(clamped, forceCopyUpdate: true, forceProgressResync: true);
        SeekRequested?.Invoke(clamped / 1000.0);
    }

    private void OnPrimarySlotSizeChanged(object sender, SizeChangedEventArgs e) =>
        PrimarySlot.Clip = new RectangleGeometry { Rect = new Rect(0, -2, e.NewSize.Width, e.NewSize.Height + 4) };

    private void OnSecondSlotSizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateSecondLineOverflow();
        ApplySecondLineOverflowMode();
    }

    private void OnSeekHostSizeChanged(object sender, SizeChangedEventArgs e) =>
        SyncProgressGpuSweep(seekScrubbing ? seekScrubMs : livePositionMs, forceResync: true);
}
