using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using OFPlayer_WinUI.Services;
using Windows.Media.Playback;

namespace OFPlayer_WinUI.Views;

public sealed partial class OpenedPlayerView
{
    private static readonly double[] PlaybackRates = [0.5, 0.75, 1.0, 1.25, 1.5, 2.0];

    private bool TryGetSession(out MediaPlaybackSession? session)
    {
        session = null;
        if (player is not { } engine) return false;
        try
        {
            session = engine.PlaybackSession;
            return session is not null;
        }
        catch (COMException) { return false; }
        catch (ObjectDisposedException) { return false; }
    }

    private bool IsPlaying
    {
        get
        {
            if (!TryGetSession(out var session) || session is null) return false;
            try { return session.PlaybackState == MediaPlaybackState.Playing; }
            catch { return false; }
        }
    }

    private void SetSendEnabled(bool enabled)
    {
        if (SendButton is not null) SendButton.IsEnabled = enabled;
        if (MiniSendButton is not null) MiniSendButton.IsEnabled = enabled;
    }

    private void TogglePlayPause(object sender, RoutedEventArgs args) => TogglePlayPauseInternal(showOsd: false);

    private void TogglePlayPauseInternal(bool showOsd)
    {
        if (player is not { } engine) return;
        ShowChrome(keepVisible: false);
        try
        {
            if (IsPlaying)
            {
                engine.Pause();
                if (showOsd) ShowOsd("\uE769", Localization.Get("opened.pause"));
            }
            else
            {
                engine.Play();
                if (showOsd) ShowOsd("\uE768", Localization.Get("opened.play"));
                ScheduleChromeHide();
            }
        }
        catch (COMException) { }
        catch (ObjectDisposedException) { }
    }

    private void SeekBack(object sender, RoutedEventArgs args) => SeekBy(-10, showOsd: false);

    private void SeekForward(object sender, RoutedEventArgs args) => SeekBy(10, showOsd: false);

    private void SeekBy(double deltaSeconds, bool showOsd)
    {
        if (!TryGetSession(out var session) || session is null) return;
        try
        {
            if (!session.CanSeek) return;
            var duration = session.NaturalDuration;
            var target = session.Position + TimeSpan.FromSeconds(deltaSeconds);
            if (target < TimeSpan.Zero) target = TimeSpan.Zero;
            if (duration > TimeSpan.Zero && target > duration) target = duration;
            session.Position = target;
        }
        catch (COMException) { return; }
        catch (ObjectDisposedException) { return; }

        UpdatePlaybackProgress();
        ShowChrome(keepVisible: !IsPlaying);
        ScheduleChromeHide();
        if (showOsd)
        {
            var sign = deltaSeconds >= 0 ? "+" : "";
            ShowOsd(deltaSeconds >= 0 ? "\uE893" : "\uE892", $"{sign}{(int)deltaSeconds}s");
        }
    }

    private void SeekPointerPressed(object sender, PointerRoutedEventArgs args)
    {
        seekingSlider = true;
        chromeHideTimer.Stop();
    }

    private void SeekPointerEnded(object sender, PointerRoutedEventArgs args)
    {
        if (!seekingSlider) return;
        seekingSlider = false;
        CommitSliderSeek(PositionSlider.Value);
        ScheduleChromeHide();
    }

    private void SeekPointerCanceled(object sender, PointerRoutedEventArgs args)
    {
        seekingSlider = false;
        UpdatePlaybackProgress();
        ScheduleChromeHide();
    }

    private void SeekSliderChanged(object sender, RangeBaseValueChangedEventArgs args)
    {
        if (!initialized || updatingControls || !TryGetSession(out var session) || session is null) return;
        long durationMs;
        try { durationMs = (long)session.NaturalDuration.TotalMilliseconds; }
        catch { return; }
        if (durationMs <= 0) return;

        var previewMs = (long)(args.NewValue * 1000);
        CurrentTimeText.Text = OpenedFiles.FormatTime(previewMs);
        UpdateDurationText(previewMs, durationMs);

        if (!seekingSlider) CommitSliderSeek(args.NewValue);
    }

    private void CommitSliderSeek(double seconds)
    {
        if (!TryGetSession(out var session) || session is null) return;
        try
        {
            if (!session.CanSeek) return;
            var duration = session.NaturalDuration;
            var target = TimeSpan.FromSeconds(Math.Max(0, seconds));
            if (duration > TimeSpan.Zero && target > duration) target = duration;
            session.Position = target;
        }
        catch (COMException) { return; }
        catch (ObjectDisposedException) { return; }
        UpdatePlaybackProgress();
    }

    private void ToggleRemainingTime(object sender, RoutedEventArgs args)
    {
        showRemainingTime = !showRemainingTime;
        UpdatePlaybackProgress();
    }

    private void UpdatePlaybackProgress()
    {
        if (current is null || !TryGetSession(out var session) || session is null) return;
        long durationMs;
        long positionMs;
        try
        {
            durationMs = session.NaturalDuration > TimeSpan.Zero
                ? (long)session.NaturalDuration.TotalMilliseconds
                : current.Duration;
            positionMs = Math.Clamp((long)session.Position.TotalMilliseconds, 0, Math.Max(durationMs, 0));
        }
        catch { return; }

        if (!seekingSlider)
        {
            updatingControls = true;
            try
            {
                var maxSeconds = Math.Max(1, durationMs / 1000.0);
                if (Math.Abs(PositionSlider.Maximum - maxSeconds) > 0.05)
                    PositionSlider.Maximum = maxSeconds;
                var valueSeconds = Math.Clamp(positionMs / 1000.0, 0, maxSeconds);
                if (Math.Abs(PositionSlider.Value - valueSeconds) > 0.05)
                    PositionSlider.Value = valueSeconds;
            }
            finally { updatingControls = false; }

            var curText = OpenedFiles.FormatTime(positionMs);
            if (CurrentTimeText.Text != curText) CurrentTimeText.Text = curText;
            UpdateDurationText(positionMs, durationMs);
        }

        var summary = durationMs > 0
            ? $"{OpenedFiles.FormatTime(positionMs)} / {OpenedFiles.FormatTime(durationMs)}"
            : OpenedFiles.FormatTime(positionMs);
        var miniMeta = string.IsNullOrWhiteSpace(currentSubtitle) ? summary : $"{currentSubtitle} · {summary}";
        if (MiniMeta.Text != miniMeta) MiniMeta.Text = miniMeta;
    }

    private void UpdateDurationText(long positionMs, long durationMs)
    {
        var text = durationMs <= 0
            ? "0:00"
            : showRemainingTime
                ? "-" + OpenedFiles.FormatTime(Math.Max(0, durationMs - positionMs))
                : OpenedFiles.FormatTime(durationMs);
        if (DurationTimeText.Text != text) DurationTimeText.Text = text;
    }

    private void UpdatePlayPauseLabels()
    {
        if (!initialized) return;
        var playing = IsPlaying;
        var glyph = playing ? "\uE769" : "\uE768";
        var label = Localization.Get(playing ? "opened.pause" : "opened.play");
        if (StagePlayIcon.Glyph != glyph) StagePlayIcon.Glyph = glyph;
        if (MiniPlayIcon.Glyph != glyph) MiniPlayIcon.Glyph = glyph;
        SetControlLabel(StagePlayButton, label + " (Space)");
        SetControlLabel(MiniPlayButton, label);
    }

    private void ToggleMute(object sender, RoutedEventArgs args) => ToggleMuteInternal(showOsd: false);

    private void ToggleMuteInternal(bool showOsd)
    {
        if (isMuted)
        {
            isMuted = false;
            if (savedVolume <= 0.001) savedVolume = lastNonZeroVolume > 0.001 ? lastNonZeroVolume : 0.5;
        }
        else
        {
            if (savedVolume > 0.001) lastNonZeroVolume = savedVolume;
            isMuted = true;
        }

        ApplyPlayerVolume();
        SyncVolumeControls();
        if (showOsd)
            ShowOsd(isMuted ? "\uE74F" : "\uE767",
                isMuted ? Localization.Get("opened.mute") : $"{(int)Math.Round(savedVolume * 100)}%");
    }

    private void VolumeSliderChanged(object sender, RangeBaseValueChangedEventArgs args)
    {
        if (!initialized || updatingControls) return;
        ApplyVolume(args.NewValue / 100.0, syncMainSlider: false, syncFlyoutSlider: true);
    }

    private void FlyoutVolumeSliderChanged(object sender, RangeBaseValueChangedEventArgs args)
    {
        if (!initialized || updatingControls) return;
        ApplyVolume(args.NewValue / 100.0, syncMainSlider: true, syncFlyoutSlider: false);
    }

    private void AdjustVolume(double delta)
    {
        var baseVolume = isMuted ? 0 : savedVolume;
        ApplyVolume(Math.Clamp(baseVolume + delta, 0, 1), syncMainSlider: true, syncFlyoutSlider: true);
        ShowOsd(isMuted || savedVolume <= 0.001 ? "\uE74F" : "\uE767",
            $"{(int)Math.Round((isMuted ? 0 : savedVolume) * 100)}%");
    }

    private void ApplyVolume(double volume, bool syncMainSlider, bool syncFlyoutSlider)
    {
        savedVolume = Math.Clamp(volume, 0, 1);
        if (savedVolume > 0.001)
        {
            lastNonZeroVolume = savedVolume;
            isMuted = false;
        }
        else
        {
            isMuted = true;
        }

        ApplyPlayerVolume();
        SyncVolumeControls(syncMainSlider, syncFlyoutSlider);
    }

    private void ApplyPlayerVolume()
    {
        if (player is not { } engine) return;
        try
        {
            engine.Volume = savedVolume;
            engine.IsMuted = isMuted;
        }
        catch (COMException) { }
        catch (ObjectDisposedException) { }
    }

    private void SyncVolumeControls(bool syncMainSlider = true, bool syncFlyoutSlider = true)
    {
        if (!initialized || VolumeSlider is null || FlyoutVolumeSlider is null || VolumePercentText is null) return;
        updatingControls = true;
        try
        {
            var percent = isMuted ? 0 : Math.Round(savedVolume * 100);
            if (syncMainSlider && Math.Abs(VolumeSlider.Value - percent) > 0.1) VolumeSlider.Value = percent;
            if (syncFlyoutSlider && Math.Abs(FlyoutVolumeSlider.Value - percent) > 0.1) FlyoutVolumeSlider.Value = percent;
            var label = $"{(int)percent}%";
            if (VolumePercentText.Text != label) VolumePercentText.Text = label;
        }
        finally { updatingControls = false; }
        UpdateMuteLabels();
    }

    private void UpdateMuteLabels()
    {
        if (!initialized || VolumeIcon is null || CompactVolumeIcon is null || MuteButton is null || CompactVolumeButton is null) return;
        var glyph = isMuted || savedVolume <= 0.001 ? "\uE74F" : savedVolume < 0.5 ? "\uE993" : "\uE767";
        if (VolumeIcon.Glyph != glyph) VolumeIcon.Glyph = glyph;
        if (CompactVolumeIcon.Glyph != glyph) CompactVolumeIcon.Glyph = glyph;
        var label = Localization.Get(isMuted ? "opened.unmute" : "opened.mute");
        SetControlLabel(MuteButton, label + " (M)");
        SetControlLabel(CompactVolumeButton, Localization.Get("opened.volume"));
    }

    private void DockFlyoutOpened(object? sender, object args)
    {
        activeFlyouts++;
        chromeHideTimer.Stop();
        ShowChrome(keepVisible: true);
    }

    private void DockFlyoutClosed(object? sender, object args)
    {
        if (activeFlyouts > 0) activeFlyouts--;
        ScheduleChromeHide();
    }

    private void SpeedMenuOpening(object sender, object args)
    {
        activeFlyouts++;
        chromeHideTimer.Stop();
        ShowChrome(keepVisible: true);
        SpeedMenu.Items.Clear();
        foreach (var rate in PlaybackRates)
        {
            var item = new ToggleMenuFlyoutItem
            {
                Text = FormatRate(rate),
                IsChecked = Math.Abs(playbackRate - rate) < 0.01,
            };
            item.Click += (_, _) =>
            {
                playbackRate = rate;
                SpeedLabel.Text = FormatRate(rate);
                if (TryGetSession(out var session) && session is not null)
                {
                    try { session.PlaybackRate = rate; } catch { }
                }
            };
            SpeedMenu.Items.Add(item);
        }
    }

    private static string FormatRate(double rate) =>
        Math.Abs(rate - Math.Round(rate)) < 0.01 ? $"{(int)Math.Round(rate)}×" : $"{rate:0.##}×";

    private void ToggleAspect(object sender, RoutedEventArgs args)
    {
        if (!currentIsVideo) return;
        fillAspect = !fillAspect;
        Surface.Stretch = fillAspect ? Stretch.UniformToFill : Stretch.Uniform;
        UpdateAspectLabels();
        RefreshVideoPresentation();
    }

    private void UpdateAspectLabels()
    {
        if (!initialized || AspectIcon is null || AspectButton is null) return;
        var glyph = fillAspect ? "\uE73F" : "\uE740";
        if (AspectIcon.Glyph != glyph) AspectIcon.Glyph = glyph;
        SetControlLabel(AspectButton, Localization.Get(fillAspect ? "opened.aspectFit" : "opened.aspectFill"));
    }

    private void StageTapped(object sender, TappedRoutedEventArgs args)
    {
        if (DrawerHost.Visibility == Visibility.Visible)
        {
            HideDrawer();
            return;
        }
        ShowChrome(keepVisible: false);
        singleTapTimer.Stop();
        singleTapTimer.Start();
    }

    private void StageDoubleTapped(object sender, DoubleTappedRoutedEventArgs args)
    {
        singleTapTimer.Stop();
        if (!currentIsVideo) return;
        ToggleAspect(this, new RoutedEventArgs());
        ShowOsd(fillAspect ? "\uE73F" : "\uE740",
            Localization.Get(fillAspect ? "opened.aspectFill" : "opened.aspectFit"));
    }

    private void StageWheelChanged(object sender, PointerRoutedEventArgs args)
    {
        var delta = args.GetCurrentPoint(StageHitArea).Properties.MouseWheelDelta;
        if (delta == 0) return;
        args.Handled = true;
        AdjustVolume(delta > 0 ? 0.05 : -0.05);
    }

    private void StagePointerMoved(object sender, PointerRoutedEventArgs args)
    {
        if (!stageOpen || !currentIsVideo) return;
        ShowChrome(keepVisible: false);
        ScheduleChromeHide();
    }

    private void ChromePointerEntered(object sender, PointerRoutedEventArgs args)
    {
        pointerOverChrome = true;
        chromeHideTimer.Stop();
        ShowChrome(keepVisible: true);
    }

    private void ChromePointerExited(object sender, PointerRoutedEventArgs args)
    {
        pointerOverChrome = false;
        ScheduleChromeHide();
    }

    private bool ShouldKeepChromeVisible =>
        !stageOpen || !currentIsVideo || !IsPlaying || pointerOverChrome || seekingSlider ||
        activeFlyouts > 0 || DrawerHost.Visibility == Visibility.Visible;

    private void ScheduleChromeHide()
    {
        chromeHideTimer.Stop();
        if (!ShouldKeepChromeVisible) chromeHideTimer.Start();
    }

    private void ShowChrome(bool keepVisible)
    {
        if (keepVisible) chromeHideTimer.Stop();
        if (chromeVisible && StageTopBar.Visibility == Visibility.Visible && StageDockHost.Visibility == Visibility.Visible)
            return;
        chromeVisible = true;
        Motion.Show(StageTopBar, offsetY: -12, durationMs: 220);
        Motion.Show(StageDockHost, offsetY: 18, durationMs: 240);
        UpdateVideoGlassLayout();
        if (currentIsVideo) RefreshVideoGlass(force: true);
    }

    private void HideVideoChrome()
    {
        if (ShouldKeepChromeVisible) return;
        chromeVisible = false;
        Motion.Hide(StageTopBar, offsetY: -10, durationMs: 220);
        Motion.Hide(StageDockHost, offsetY: 14, durationMs: 220);
    }

    private void ShowOsd(string glyph, string text)
    {
        if (!stageOpen) return;
        OsdIcon.Glyph = glyph;
        OsdText.Text = text;
        OpenedPlayerMotion.FlashOsd(StageOsd, holdMs: 520);
        UpdateVideoGlassLayout();
    }

    private void ChooseTarget(object sender, RoutedEventArgs args)
    {
        var anchor = sender as FrameworkElement ?? SendButton;
        var menu = new MenuFlyout { Placement = FlyoutPlacementMode.Top };
        menu.Opened += DockFlyoutOpened;
        menu.Closed += DockFlyoutClosed;
        foreach (var target in Targets?.Invoke() ?? [])
        {
            var option = new MenuFlyoutItem { Text = target.Name, Icon = new FontIcon { Glyph = "\uE7F4" } };
            option.Click += async (_, _) =>
            {
                if (current is not { } file || player is not { } engine || SendFile is null) return;
                var request = generation;
                SetSendEnabled(false);
                try
                {
                    await SendFile(target.Id, file, () =>
                    {
                        if (request != generation || engine != player) throw new OperationCanceledException();
                        var play = engine.PlaybackSession.PlaybackState == MediaPlaybackState.Playing;
                        engine.Pause();
                        Checkpoint();
                        var position = (long)engine.PlaybackSession.Position.TotalMilliseconds;
                        return (!started && file.Duration > 0 && position >= file.Duration ? 0L : position, play);
                    });
                    if (request == generation)
                        ShowActiveNotice(Localization.Get("opened.sent") + " · " + target.Name, InfoBarSeverity.Success);
                }
                catch (Exception ex)
                {
                    if (request == generation)
                        ShowActiveNotice(Localization.Get("opened.sendError") + " " + ex.Message, InfoBarSeverity.Warning);
                }
                finally
                {
                    if (request == generation) SetSendEnabled(started);
                }
            };
            menu.Items.Add(option);
        }
        if (menu.Items.Count == 0)
            menu.Items.Add(new MenuFlyoutItem { Text = Localization.Get("opened.noTarget"), IsEnabled = false });
        menu.ShowAt(anchor);
    }
}
