using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using OFPlayer_WinUI.Services;
using OFPlayer_WinUI.ViewModels;
using OFPlayer_WinUI.Views;
using Windows.Graphics;

namespace OFPlayer.Community;

public sealed partial class MainWindow
{
#if DEBUG || OFPLAYER_DEV
    private OfPlayer.Development.DevelopmentSession? developmentSession;
#endif
    private TrayIconHost? trayIcon;
    private TrayMenu? trayMenu;
    private bool trayTooltipSubscribed;
    private bool inTray, closePrompt, exiting;
    private ImmersiveOverlayView? immersiveOverlay;

    private ImmersiveOverlayView ImmersiveOverlay
    {
        get
        {
            if (immersiveOverlay is not null) return immersiveOverlay;
            var overlay = new ImmersiveOverlayView();
            overlay.CloseRequested += (_, _) => ExitImmersive();
            overlay.ToggleTaskbarRequested += (_, _) => ToggleImmersiveTaskbar();
            ImmersiveHost.Children.Add(overlay);
            ImmersiveHost.Visibility = Visibility.Visible;
            return immersiveOverlay = overlay;
        }
    }

    private TrayMenuState CurrentTrayState() => new(
        ShellRoot.RequestedTheme, model.PlaybackTitle, model.PlaybackArtist,
        model.IsPlaying, model.CanPlay, model.CanSkip,
        CapsuleWindow.IsVisible, CapsuleWindow.IsOpening);

    private void InitializeTray()
    {
#if DEBUG || OFPLAYER_DEV
        if (developmentSession is null)
        {
            try
            {
                developmentSession = new("community-desktop", DispatcherQueue,
                    () => (model.IsConnected, model.IsPlaying, inTray), ExitApplication);
                model.DevelopmentNativeShutdown += () => developmentSession.Phase("native.shutdown");
            }
            catch (Exception error) { PreviewLog.Write("Dev session unavailable: " + error.GetType().Name); }
        }
#endif
        try
        {
            trayIcon = new(
                command => DispatcherQueue.TryEnqueue(async () => await TrayAction(command)),
                (x, y) => DispatcherQueue.TryEnqueue(() => OpenTrayMenu(new PointInt32(x, y))),
                error => DispatcherQueue.TryEnqueue(() =>
                {
                    RestoreFromTray();
                    FailureText.Capture(error, "Tray");
                }));
            trayIcon.Show();
            if (!trayTooltipSubscribed)
            {
                trayTooltipSubscribed = true;
                model.PropertyChanged += (_, args) =>
                {
                    if (args.PropertyName is nameof(MainViewModel.Playback) or nameof(MainViewModel.PlaybackTitle)
                        or nameof(MainViewModel.PlaybackArtist) or nameof(MainViewModel.IsConnected))
                        SyncTrayTooltip();
                };
            }
            SyncTrayTooltip();
        }
        catch (Exception error)
        {
            FailureText.Capture(error, "Initialize tray");
        }
    }

    private void SyncTrayTooltip()
    {
        if (trayIcon is null) return;
        var active = model.IsConnected && model.Playback.ActiveTrackId is not null
            && !string.IsNullOrWhiteSpace(model.PlaybackTitle);
        var tip = !active ? "OFPlayer Community"
            : string.IsNullOrWhiteSpace(model.PlaybackArtist) ? model.PlaybackTitle
            : $"{model.PlaybackTitle} — {model.PlaybackArtist}";
        trayIcon.SetTooltip(tip);
    }

    private void OpenTrayMenu(PointInt32 at)
    {
        if (closing) return;
        try
        {
            trayMenu ??= new();
            trayMenu.Invoked -= TrayMenuInvoked;
            trayMenu.Invoked += TrayMenuInvoked;
            trayMenu.Open(at, CurrentTrayState());
        }
        catch (Exception error)
        {
            RestoreFromTray();
            FailureText.Capture(error, "Open tray menu");
        }
    }

    private async void TrayMenuInvoked(TrayCommand command) => await TrayAction(command);

    private async Task TrayAction(TrayCommand command)
    {
        if (closing) return;
        try
        {
            switch (command)
            {
                case TrayCommand.Open:
                    RestoreFromTray();
                    break;
                case TrayCommand.PlayPause:
                    await model.TogglePlaybackAsync();
                    break;
                case TrayCommand.Previous:
                    await model.PlayPreviousAsync();
                    break;
                case TrayCommand.Next:
                    await model.PlayNextAsync();
                    break;
                case TrayCommand.Capsule:
                    if (CapsuleWindow.IsOpening) break;
                    if (CapsuleWindow.IsOpen) CapsuleWindow.HideIfOpen();
                    else CapsuleWindow.ShowOrActivate();
                    break;
                case TrayCommand.Exit:
                    await ExitApplication();
                    break;
            }
        }
        catch (Exception error)
        {
            RestoreFromTray();
            FailureText.Capture(error, "Tray action");
        }
    }

    private async Task WarmNativeSurfacesAsync()
    {
        await Task.Delay(750);
        if (closing) return;
        CapsuleWindow.Preload();
        if (immersiveActive) return;
        var overlay = ImmersiveOverlay;
        Motion.SetOpacity(overlay, 0);
        overlay.IsHitTestVisible = false;
        overlay.Preload();
        overlay.SetBackgroundMode(inTray);
        PreviewLog.Write("community native surfaces: startup prewarm ready");
    }

    private bool IsWindowMinimized() =>
        AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized };

    private void UpdateBackgroundPresentationState()
    {
        if (closing) return;
        var background = inTray || !AppWindow.IsVisible || IsWindowMinimized();
        PlaybackBar?.SetPresentationActive(!background);
        immersiveOverlay?.SetBackgroundMode(background);
        CapsuleWindow.SetBackgroundMode(background);
    }

    private void OnAppWindowChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (args.DidPresenterChange || args.DidVisibilityChange || args.DidSizeChange)
            DispatcherQueue.TryEnqueue(UpdateBackgroundPresentationState);
    }

    private void EnterTray()
    {
        if (inTray || closing) return;
        if (trayIcon is null) InitializeTray();
        if (trayIcon is null)
        {
            if (AppWindow.Presenter is OverlappedPresenter p) p.Minimize();
            UpdateBackgroundPresentationState();
            return;
        }

        try
        {
            trayIcon.Show();
            inTray = true;
            ExitImmersive();
            AppWindow.Hide();
            PlaybackBar.SetPresentationActive(false);
            StopShellAnimations();
            ClearContentBackdrop();
            ArtworkLoader.TrimCache();
            UpdateBackgroundPresentationState();
        }
        catch (Exception error)
        {
            RestoreFromTray();
            FailureText.Capture(error, "Enter tray");
        }
    }

    internal void RestoreFromTray()
    {
        if (closing) return;
        var wasInTray = inTray;
        inTray = false;
        if (AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } presenter)
            presenter.Restore();
        AppWindow.Show();
        BringWindowToForeground();
        UpdateBackgroundPresentationState();
        if (wasInTray)
        {
            Localization.ApplyPreference(model.LanguagePreference);
            ApplyTheme();
            ApplyShellLayout(model.LayoutTier);
            ApplyMissingTracksReviewState();
            ApplyViewModelState();
            BuildNavigation();
            ApplyContentBackdrop();
        }
    }

    private async void Closing(AppWindow sender, AppWindowClosingEventArgs e)
    {
        if (closeReady) return;
        e.Cancel = true;
        if (closing || closePrompt) return;
        var choice = model.CloseBehaviorPreference;
        if (choice == "ask")
        {
            closePrompt = true;
            try
            {
                var remember = new CheckBox { Content = Localization.Get("close.remember") };
                var panel = new StackPanel { Spacing = 12 };
                panel.Children.Add(new TextBlock { Text = Localization.Get("close.body"), TextWrapping = TextWrapping.Wrap });
                panel.Children.Add(remember);
                panel.Children.Add(OFPlayer_WinUI.WindowTheme.Brush(new TextBlock
                {
                    Text = Localization.Get("close.remember.hint"),
                    FontSize = 12,
                    TextWrapping = TextWrapping.Wrap,
                }, "Foreground", "TextFillColorSecondaryBrush"));
                var result = await new ContentDialog
                {
                    XamlRoot = ShellRoot.XamlRoot,
                    Title = Localization.Format("close.title", ("app", "OFPlayer Community")),
                    Content = panel,
                    PrimaryButtonText = Localization.Get("close.minimize"),
                    SecondaryButtonText = Localization.Get("close.quit"),
                    CloseButtonText = Localization.Get("common.cancel"),
                    DefaultButton = ContentDialogButton.Primary,
                }.ShowAsync();
                if (result == ContentDialogResult.None) return;
                choice = result == ContentDialogResult.Primary ? "minimize" : "exit";
                if (remember.IsChecked == true) await model.SetCloseBehaviorAsync(choice);
            }
            finally { closePrompt = false; }
        }

        if (choice == "minimize")
        {
            EnterTray();
            return;
        }

        await ExitApplication();
    }

    private async Task ExitApplication()
    {
        if (exiting || closing) return;
        exiting = true;
        closing = true;
#if DEBUG || OFPLAYER_DEV
        developmentSession?.Phase("draining");
#endif
        AppWindow.Changed -= OnAppWindowChanged;
        StopShellAnimations();
        smartHoverTimer?.Stop();
        Localization.LanguageChanged -= ApplyNavigationStrings;
        videoTimer?.Stop();
        videoProgressTimer?.Stop();
        contentBackdropLoad?.Cancel();
        CloseOpenedPlayer();
        try
        {
            trayMenu?.Close();
            trayIcon?.Dispose();
            if (immersiveOverlay is not null) await immersiveOverlay.ReleaseAsync();
            CapsuleWindow.CloseIfOpen();
            media?.Dispose();
            await SaveVideos();
            video?.Dispose();
            await model.DisposeAsync();
#if DEBUG || OFPLAYER_DEV
            developmentSession?.Phase(PreviewLog.IsDrained ? "logs.flushed" : "cleaned");
#endif
            await OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.FlushAndStopAsync();
#if DEBUG || OFPLAYER_DEV
            developmentSession?.Phase("cleaned");
#endif
        }
        catch (Exception error)
        {
            PreviewLog.Write("Community shutdown: " + error.Message);
#if DEBUG || OFPLAYER_DEV
            developmentSession?.Phase("failed." + error.GetType().Name);
#endif
        }
        finally
        {
            Current = null;
            closeReady = true;
            Close();
        }
    }
}
