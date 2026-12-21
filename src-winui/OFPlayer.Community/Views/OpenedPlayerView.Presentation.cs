using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using OFPlayer_WinUI.Services;
using Windows.Media.Playback;
using Windows.System;
using Windows.UI.Core;

namespace OFPlayer_WinUI.Views;

public sealed partial class OpenedPlayerView
{
    private void AttachTactileMotion()
    {
        BindScaleFeedback(StagePlayButton, hoverScale: 1.05f, pressScale: 0.93f);
        BindScaleFeedback(MiniPlayButton, hoverScale: 1.05f, pressScale: 0.93f);
        ContinueCard.PointerEntered += (_, _) => OpenedPlayerMotion.AnimateOffsetY(ContinueCard, -1.5f, 160);
        ContinueCard.PointerExited += (_, _) =>
        {
            OpenedPlayerMotion.AnimateOffsetY(ContinueCard, 0f, 180);
            OpenedPlayerMotion.AnimateScale(ContinueCard, 1f, 180);
        };
        ContinueCard.AddHandler(PointerPressedEvent,
            new PointerEventHandler((_, _) => OpenedPlayerMotion.AnimateScale(ContinueCard, 0.992f, 110)), true);
        ContinueCard.AddHandler(PointerReleasedEvent,
            new PointerEventHandler((_, _) => OpenedPlayerMotion.AnimateScale(ContinueCard, 1f, 180)), true);
        ContinueCard.AddHandler(PointerCaptureLostEvent,
            new PointerEventHandler((_, _) => OpenedPlayerMotion.AnimateScale(ContinueCard, 1f, 180)), true);
    }

    private static void BindScaleFeedback(FrameworkElement element, float hoverScale, float pressScale)
    {
        var hovering = false;
        element.PointerEntered += (_, _) =>
        {
            hovering = true;
            OpenedPlayerMotion.AnimateScale(element, hoverScale, 150);
        };
        element.PointerExited += (_, _) =>
        {
            hovering = false;
            OpenedPlayerMotion.AnimateScale(element, 1f, 170);
        };
        element.AddHandler(PointerPressedEvent,
            new PointerEventHandler((_, _) => OpenedPlayerMotion.AnimateScale(element, pressScale, 90)), true);
        element.AddHandler(PointerReleasedEvent,
            new PointerEventHandler((_, _) => OpenedPlayerMotion.AnimateScale(element, hovering ? hoverScale : 1f, 170)), true);
        element.AddHandler(PointerCaptureLostEvent,
            new PointerEventHandler((_, _) => OpenedPlayerMotion.AnimateScale(element, hovering ? hoverScale : 1f, 170)), true);
    }

    private void UpdateAudioCoverBreathing()
    {
        if (currentIsVideo || AudioStage.Visibility != Visibility.Visible) return;
        OpenedPlayerMotion.AnimateScale(AudioCoverFrame, IsPlaying ? 1.0f : 0.94f, durationMs: 280);
    }

    private void ApplyStrings()
    {
        Heading.Text = Localization.Get("opened.player");
        OpenButtonLabel.Text = Localization.Get("opened.file");
        EmptyOpenLabel.Text = Localization.Get("opened.file");
        DropHint.Text = Localization.Get("opened.drop");
        EmptySubtitle.Text = Localization.Get("opened.emptySubtitle");
        ContinueOverline.Text = Localization.Get("opened.continue");
        Recent.Text = Localization.Get("opened.recent");
        FilterAll.Content = Localization.Get("opened.filter.all");
        FilterAudio.Content = Localization.Get("opened.filter.audio");
        FilterVideo.Content = Localization.Get("opened.filter.video");
        SearchBox.PlaceholderText = Localization.Get("opened.search");
        ClearButtonLabel.Text = Localization.Get("opened.clear");
        NoMatchText.Text = Localization.Get("opened.noMatches");
        RelocateButton.Content = Localization.Get("opened.relocateFile");
        SendButtonLabel.Text = Localization.Get("opened.send");
        DrawerTitle.Text = Localization.Get("opened.drawerTitle");
        DrawerSearchBox.PlaceholderText = Localization.Get("opened.search");
        DrawerEmptyText.Text = Localization.Get("opened.noMatches");
        DragOverlayLabel.Text = Localization.Get("opened.dropRelease");
        VolumeFlyoutLabel.Text = Localization.Get("opened.volume");

        SetControlLabel(OpenButton, Localization.Get("opened.file") + " (Ctrl+O)");
        SetControlLabel(EmptyOpenButton, Localization.Get("opened.file") + " (Ctrl+O)");
        SetControlLabel(StageOpenButton, Localization.Get("opened.file") + " (Ctrl+O)");
        SetControlLabel(SendButton, Localization.Get("opened.send") + " (Ctrl+H)");
        SetControlLabel(MiniSendButton, Localization.Get("opened.send") + " (Ctrl+H)");
        SetControlLabel(StageDrawerButton, Localization.Get("opened.drawerTitle"));
        SetControlLabel(StageCollapseButton, Localization.Get("opened.collapse") + " (Esc)");
        SetControlLabel(MiniExpandButton, Localization.Get("opened.openStage"));
        SetControlLabel(MiniCloseButton, Localization.Get("opened.stopAndClose"));
        SetControlLabel(SeekBackButton, Localization.Get("opened.seekBack"));
        SetControlLabel(SeekForwardButton, Localization.Get("opened.seekForward"));
        SetControlLabel(SpeedButton, Localization.Get("opened.speed"));
        SetControlLabel(DrawerCloseButton, Localization.Get("common.close"));
        SetControlLabel(ClearButton, Localization.Get("opened.clear"));

        UpdatePlayPauseLabels();
        UpdateMuteLabels();
        UpdateAspectLabels();
    }

    private static void SetControlLabel(FrameworkElement element, string text)
    {
        if (AutomationProperties.GetName(element) == text) return;
        AutomationProperties.SetName(element, text);
        ToolTipService.SetToolTip(element, text);
    }

    private void ViewSizeChanged(object sender, SizeChangedEventArgs args)
    {
        if (!initialized) return;
        ApplyResponsiveLayout(args.NewSize.Width, args.NewSize.Height);
    }

    private void ApplyResponsiveLayout(double width, double height)
    {
        if (width <= 0) return;

        var narrowToolbar = width < 720;
        Grid.SetRow(RecentActions, narrowToolbar ? 1 : 0);
        Grid.SetColumn(RecentActions, narrowToolbar ? 0 : 1);
        Grid.SetColumnSpan(RecentActions, narrowToolbar ? 2 : 1);
        RecentActions.HorizontalAlignment = narrowToolbar ? HorizontalAlignment.Stretch : HorizontalAlignment.Right;

        ClearButtonLabel.Visibility = width < 520 ? Visibility.Collapsed : Visibility.Visible;

        var compactDock = width < 580;
        VolumeBlock.Visibility = compactDock ? Visibility.Collapsed : Visibility.Visible;
        CompactVolumeButton.Visibility = compactDock ? Visibility.Visible : Visibility.Collapsed;

        var coverSize = height < 540 || width < 520 ? 152 : 216;
        AudioCoverFrame.Width = coverSize;
        AudioCoverFrame.Height = coverSize;
        AudioFallbackIcon.FontSize = coverSize < 180 ? 48 : 64;

        HistoryDrawer.Width = Math.Clamp(width - 32, 260, 348);
    }

    private void UpdateMiniBarInset()
    {
        var inset = MiniBar.Visibility == Visibility.Visible ? 86 : 16;
        if (Math.Abs(Files.Padding.Bottom - inset) > 0.5)
            Files.Padding = new Thickness(0, 0, 0, inset);
    }

    private void EnterStage()
    {
        stageOpen = true;
        Motion.DismissQuick(HomeView, offsetY: -6, durationMs: 140);
        MiniBar.Visibility = Visibility.Collapsed;
        UpdateMiniBarInset();
        OpenedPlayerMotion.ShowZoom(StageView, fromScale: 0.985f, offsetY: 10, durationMs: Motion.NormalMs);
        UpdateAudioCoverBreathing();
        ResumeStageRendering();
    }

    private void BackToHome(object sender, RoutedEventArgs args)
    {
        HideDrawer(immediate: true);
        if (currentIsVideo && TryGetSession(out var session) && session?.PlaybackState == MediaPlaybackState.Playing)
            try { player?.Pause(); } catch { }

        stageOpen = false;
        chromeHideTimer.Stop();
        Motion.DismissQuick(StageView, offsetY: 10, durationMs: 150, completed: SuspendStageRendering);
        Motion.Show(HomeView, offsetY: -6, durationMs: 220, restart: true);
        if (current is not null)
        {
            Motion.Show(MiniBar, offsetY: 28, durationMs: 240, restart: true);
        }
        else
        {
            MiniBar.Visibility = Visibility.Collapsed;
        }
        UpdateMiniBarInset();
        if (historyDirty) Refresh();
    }

    private void OpenStage(object sender, RoutedEventArgs args)
    {
        if (current is null) return;
        EnterStage();
        ShowChrome(keepVisible: !IsPlaying);
        ScheduleChromeHide();
    }

    private void StopAndClose(object sender, RoutedEventArgs args) => CloseFile();

    private void ShowActiveNotice(string message, InfoBarSeverity severity)
    {
        if (stageOpen) ShowStageNotice(message, severity);
        else ShowHomeNotice(message, severity);
    }

    private void ShowHomeNotice(string message, InfoBarSeverity severity, bool showRelocate = false)
    {
        HomeNotice.Severity = severity;
        HomeNotice.Message = message;
        RelocateButton.Visibility = showRelocate ? Visibility.Visible : Visibility.Collapsed;
        HomeNotice.IsOpen = true;
        Motion.Show(HomeNotice, offsetY: -6, durationMs: Motion.FastMs);
    }

    private void ShowStageNotice(string message, InfoBarSeverity severity)
    {
        StageNotice.Severity = severity;
        StageNotice.Message = message;
        StageNotice.IsOpen = true;
        Motion.Show(StageNotice, offsetY: -8, durationMs: Motion.FastMs);
    }

    private void DismissHomeNotice(InfoBar sender, object args) => DismissHomeNoticeInternal();

    private void DismissHomeNoticeInternal()
    {
        missingFilePath = null;
        RelocateButton.Visibility = Visibility.Collapsed;
        HomeNotice.IsOpen = false;
        HomeNotice.Visibility = Visibility.Collapsed;
    }

    private void DismissStageNotice(InfoBar sender, object args) => DismissStageNoticeInternal();

    private void DismissStageNoticeInternal()
    {
        StageNotice.IsOpen = false;
        StageNotice.Visibility = Visibility.Collapsed;
    }

    private void ShowMissingFileNotice(string path)
    {
        missingFilePath = path;
        ShowHomeNotice(Localization.Get("opened.missingFile"), InfoBarSeverity.Warning, showRelocate: true);
    }

    private void ViewKeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (!initialized) return;
        var focused = FocusManager.GetFocusedElement(XamlRoot);
        var typing = focused is TextBox or AutoSuggestBox;
        var ctrl = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(CoreVirtualKeyStates.Down);
        var shift = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift).HasFlag(CoreVirtualKeyStates.Down);

        if (ctrl && args.Key == VirtualKey.O)
        {
            args.Handled = true;
            Pick(this, new RoutedEventArgs());
            return;
        }
        if (args.Key == VirtualKey.Escape)
        {
            if (DrawerHost.Visibility == Visibility.Visible)
            {
                args.Handled = true;
                HideDrawer();
                return;
            }
            if (stageOpen && !typing)
            {
                args.Handled = true;
                BackToHome(this, new RoutedEventArgs());
                return;
            }
        }
        if (typing || player is null || !stageOpen) return;

        switch (args.Key)
        {
            case VirtualKey.Space:
                args.Handled = true;
                TogglePlayPauseInternal(showOsd: true);
                break;
            case VirtualKey.Left:
                args.Handled = true;
                SeekBy(shift ? -30 : -5, showOsd: true);
                break;
            case VirtualKey.Right:
                args.Handled = true;
                SeekBy(shift ? 30 : 5, showOsd: true);
                break;
            case VirtualKey.Up:
                args.Handled = true;
                AdjustVolume(0.05);
                break;
            case VirtualKey.Down:
                args.Handled = true;
                AdjustVolume(-0.05);
                break;
            case VirtualKey.M:
                args.Handled = true;
                ToggleMuteInternal(showOsd: true);
                break;
        }
    }
}
