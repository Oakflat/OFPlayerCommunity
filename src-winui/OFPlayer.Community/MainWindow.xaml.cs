using System.ComponentModel;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using OFPlayer_WinUI.Services;
using OFPlayer_WinUI.ViewModels;
using OFPlayer_WinUI.Views;
using Windows.Foundation;
using Windows.Graphics;

namespace OFPlayer.Community;

public sealed partial class MainWindow : Window
{
    private enum ShellPage
    {
        Library,
        Settings,
        MusicTools,
        Opened,
        Video,
    }

    private readonly MainViewModel model;
    private SystemMediaSession? media;
    private ShellPage shellPage = ShellPage.Library;
    private bool navigating, closing, closeReady, autoConnectStarted;
    private bool videoMode => shellPage == ShellPage.Video;
    private FrameTimeline? inspectorWidth;
    private bool? inspectorShown;
    private FrameTimeline? notificationHeight;
    private readonly Dictionary<InfoBar, bool> infoBarTargets = new();
    private bool immersiveActive;
    private SizeInt32 windowSizeBeforeImmersive;
    private bool immersiveTaskbarHidden;

    internal new static MainWindow? Current { get; private set; }
    internal nint Hwnd => WinRT.Interop.WindowNative.GetWindowHandle(this);

    public MainWindow()
    {
        Current = this;
        model = new MainViewModel(action =>
        {
            if (closing) return;
            if (DispatcherQueue.HasThreadAccess) action();
            else DispatcherQueue.TryEnqueue(() => { if (!closing) action(); });
        });
        InitializeComponent();
        Title = "OFPlayer Community";
        ConfigureTitleBar();
        InitializeFullScreenGuard();
        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets/AppIcon.ico"));
        try
        {
            SystemBackdrop = new ThinDesktopAcrylicBackdrop();
        }
        catch
        {
            SystemBackdrop = new MicaBackdrop();
        }

        ShellRoot.ActualThemeChanged += (_, _) => ApplyCaptionTheme();
        ApplyCaptionTheme();
        ApplyMinimumWindowSize();

        ModeSwitch.PlaceChosen += place =>
        {
            if (place == SidebarPlace.Video) _ = OpenVideoPageAsync();
            else ShowPage(ShellPage.Library);
        };

        model.NavigationChanged += BuildNavigation;
        model.PropertyChanged += ModelChanged;
        model.LibrarySurfaceRequested += () => ShowPage(ShellPage.Library);
        model.LibraryActivated += async id =>
        {
            model.CloseRemote();
            ShowPage(ShellPage.Library);
            await model.SelectLibraryAsync(id);
        };

        Sources.NewLibraryRequested += async (_, _) =>
        {
            if (await AskName(Localization.Get("source.newLibrary")) is { } name)
                await model.CreateLibraryAsync(name);
        };
        Sources.AddRemoteRequested += async (_, _) => await AddRemote();
        Sources.LibraryContextMenuFactory = LibraryMenu;
        Sources.RemoteConnectionSelected += async (_, connection) =>
        {
            ShowPage(ShellPage.Library);
            await model.OpenRemoteConnectionAsync(connection);
        };
        Sources.RemoveRemoteRequested += async (_, connection) =>
        {
            if (await Confirm(Localization.Format("network.remove.title", ("name", connection.Name)),
                Localization.Get("network.remove.body"), Localization.Get("common.remove")))
                await model.DeleteRemoteConnectionAsync(connection);
        };

        PlaybackBar.QueueRequested += async (_, _) =>
        {
            ShowPage(ShellPage.Library);
            await model.SelectViewAsync("current-queue");
        };
        PlaybackBar.DetailsRequested += async (_, _) =>
        {
            var inspector = new TrackInspectorView { Embedded = true };
            var dialog = new ContentDialog
            {
                XamlRoot = ShellRoot.XamlRoot,
                Title = Localization.Get("player.details"),
                Content = inspector,
                CloseButtonText = Localization.Get("common.close"),
            };
            inspector.OpenEmbeddedScraper = track =>
            {
                dialog.Hide();
                DispatcherQueue.TryEnqueue(() => _ = OpenEmbeddedScraperAsync(track));
            };
            await dialog.ShowAsync();
        };
        PlaybackBar.ImmersiveRequested += (_, _) => EnterImmersive();

        var escapeAccelerator = new KeyboardAccelerator { Key = Windows.System.VirtualKey.Escape };
        escapeAccelerator.Invoked += (_, acceleratorArgs) =>
        {
            if (fullScreen)
            {
                acceleratorArgs.Handled = true;
                VideoFullScreenClicked(this, new RoutedEventArgs());
                return;
            }
            if (immersiveActive)
            {
                acceleratorArgs.Handled = true;
                if (immersiveOverlay?.TryHandleEscape() == true) return;
                ExitImmersive();
            }
        };
        ShellRoot.KeyboardAccelerators.Add(escapeAccelerator);

        Status.Closing += (_, closingArgs) =>
        {
            if (closingArgs.Reason == InfoBarCloseReason.CloseButton) closingArgs.Cancel = true;
        };

        InitializePlaybackBarInset();
        InitializeShortcuts();

        ShellRoot.Loaded += (_, _) =>
        {
            ApplySidebarWidth();
            ApplyNavigationStrings();
            Localization.LanguageChanged += ApplyNavigationStrings;
            SyncTitleBarInsets();
            ApplyPlaybackBarInset();
            InitializeVideo();
            InitializeTray();
            try { media = new SystemMediaSession(Hwnd, DispatcherQueue, model); }
            catch (Exception error) { PreviewLog.Write($"system media initialization failed: {error.GetType().Name}"); }
        };

        AppWindow.Closing += Closing;
        AppWindow.Changed += OnAppWindowChanged;

        bool sized = false;
        Activated += (_, e) =>
        {
            if (e.WindowActivationState != WindowActivationState.Deactivated)
                model.RecordAppActivity();
            if (!autoConnectStarted && e.WindowActivationState != WindowActivationState.Deactivated)
            {
                autoConnectStarted = true;
                _ = ConnectAndWarmAsync();
            }
            if (sized || e.WindowActivationState == WindowActivationState.Deactivated) return;
            sized = true;
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                if (closing) return;
                var scale = ShellRoot.XamlRoot?.RasterizationScale is > 0 and var s ? s : 1.0;
                var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
                var width = Math.Min((int)Math.Round(1360 * scale), (int)(area.Width * 0.92));
                var height = Math.Min((int)Math.Round(860 * scale), (int)(area.Height * 0.92));
                AppWindow.Resize(new SizeInt32(width, height));
            });
        };
    }

    private async Task ConnectAndWarmAsync()
    {
        _ = WarmNativeSurfacesAsync();
        await model.ConnectAsync();
        if (closing) return;
        Localization.ApplyPreference(model.LanguagePreference);
        BuildNavigation();
        ApplyTheme();
        ApplyContentBackdrop();
        ApplyViewModelState();
        ApplyMissingTracksReviewState();
        if (model.IsConnected) await LoadVideos();
    }

    private async Task OpenEmbeddedScraperAsync(OFPlayer_WinUI.Models.TrackDetail track)
    {
        if (closing || ShellRoot.XamlRoot is null) return;
        await MetadataScraperDialog.ShowTrackAsync(ShellRoot.XamlRoot, model, track);
    }

    private void ApplyCaptionTheme()
    {
        var dark = ShellRoot.ActualTheme == ElementTheme.Dark;
        AppWindow.TitleBar.ButtonForegroundColor = dark ? Microsoft.UI.Colors.White : Microsoft.UI.Colors.Black;
        AppWindow.TitleBar.ButtonInactiveForegroundColor = dark ? Microsoft.UI.Colors.LightGray : Microsoft.UI.Colors.DimGray;
        AppWindow.TitleBar.ButtonBackgroundColor = Microsoft.UI.Colors.Transparent;
        AppWindow.TitleBar.ButtonInactiveBackgroundColor = Microsoft.UI.Colors.Transparent;
        AppWindow.TitleBar.ButtonHoverBackgroundColor = dark
            ? Windows.UI.Color.FromArgb(255, 60, 60, 60)
            : Windows.UI.Color.FromArgb(255, 225, 225, 225);
        AppWindow.TitleBar.ButtonHoverForegroundColor = dark ? Microsoft.UI.Colors.White : Microsoft.UI.Colors.Black;
    }

    private void ApplyTheme()
    {
        ShellRoot.RequestedTheme = model.ThemePreference switch
        {
            "dark" => ElementTheme.Dark,
            "light" => ElementTheme.Light,
            _ => ElementTheme.Default,
        };
        ApplyCaptionTheme();
        ApplyContentBackdrop();
    }

    private void ModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (closing) return;
        if (e.PropertyName is nameof(MainViewModel.ActiveCollectionRef) or nameof(MainViewModel.IsRemoteMode)
            or nameof(MainViewModel.SmartPlaylistsPreference) or nameof(MainViewModel.IsConnected))
            BuildNavigation();
        if (AffectsContentBackdrop(e.PropertyName))
            ApplyContentBackdrop(e.PropertyName);
        if (trayMenu?.IsOpen == true)
            trayMenu.Update(CurrentTrayState());
        if (e.PropertyName is nameof(MainViewModel.PendingMissingTracksReview) or nameof(MainViewModel.IsMissingCleanupRunning)
            or nameof(MainViewModel.ActiveLibraryId) or nameof(MainViewModel.IsRemoteMode))
            ApplyMissingTracksReviewState();
        if (e.PropertyName == nameof(MainViewModel.ThemePreference))
            ApplyTheme();
        if (e.PropertyName == nameof(MainViewModel.LanguagePreference))
            Localization.ApplyPreference(model.LanguagePreference);
        if (e.PropertyName == nameof(MainViewModel.IsInspectorOpen))
            ApplyShellLayout(model.LayoutTier, animateInspector: true);
        if (e.PropertyName is nameof(MainViewModel.ImmersiveTaskbarHidden) or nameof(MainViewModel.ImmersiveTaskbarModePreference))
            ApplyImmersiveTaskbarPreference();
        if (e.PropertyName is nameof(MainViewModel.StatusMessage) or nameof(MainViewModel.StatusKind)
            or nameof(MainViewModel.StatusDetail) or nameof(MainViewModel.StatusFailureTitle)
            or nameof(MainViewModel.IsConnected) or nameof(MainViewModel.IsBusy))
            ApplyViewModelState();
    }

    private void ShowPage(ShellPage page, bool navigatingBack = false)
    {
        var previous = shellPage;
        if (previous == ShellPage.Video && page != ShellPage.Video)
            video?.Stop();
        if (previous == ShellPage.Opened && page != ShellPage.Opened)
            LeaveOpenedPlayer();

        shellPage = page;
        ModeSwitch.SelectedPlace = page == ShellPage.Video ? SidebarPlace.Video : SidebarPlace.Music;
        Sources.Visibility = page == ShellPage.Video ? Visibility.Collapsed : Visibility.Visible;
        PlaybackBar.Visibility = page is ShellPage.Video or ShellPage.Opened ? Visibility.Collapsed : Visibility.Visible;

        TransitionShellPage(previous, page, navigatingBack);
        ApplyShellLayout(model.LayoutTier);
        ApplyPlaybackBarInset();
        BuildNavigation();
        if (page == ShellPage.Video) RefreshVideoUI();
    }

    private async Task OpenVideoPageAsync()
    {
        await model.SuspendForVideoAsync();
        ShowPage(ShellPage.Video);
    }

    private void ApplyViewModelState()
    {
        if (Status is null) return;
        Status.Message = model.StatusMessage;
        FailureDetailsButton.Content = Localization.Get("failure.details.open");
        FailureDetailsButton.Visibility = model.StatusDetail.Length > 0 &&
            model.StatusKind is StatusKind.Error or StatusKind.Warning ? Visibility.Visible : Visibility.Collapsed;
        Status.Severity = model.StatusKind switch
        {
            StatusKind.Error => InfoBarSeverity.Error,
            StatusKind.Warning => InfoBarSeverity.Warning,
            StatusKind.Success => InfoBarSeverity.Success,
            _ => InfoBarSeverity.Informational,
        };
        ConnectButton.Content = model.ConnectButtonText;
        ConnectButton.IsEnabled = !model.IsBusy && !model.IsConnected;
        ConnectButton.Visibility = model.IsConnected ? Visibility.Collapsed : Visibility.Visible;
        Status.Title = model.StatusFailureTitle.Length > 0 ? model.StatusFailureTitle : "OFPlayer Community";
        Status.IsClosable = model.IsConnected && model.StatusKind is StatusKind.Error or StatusKind.Warning;
        SetInfoBarOpen(Status, !model.IsConnected || model.StatusKind is StatusKind.Error or StatusKind.Warning);
    }

    private void DismissStatusNotification(InfoBar sender, object args) => model.DismissStatusNotification();

    private async void ShowFailureDetails(object sender, RoutedEventArgs args)
    {
        if (string.IsNullOrWhiteSpace(model.StatusDetail) || ShellRoot.XamlRoot is null) return;
        var box = new TextBox
        {
            Text = model.StatusDetail,
            IsReadOnly = true,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            MaxHeight = 320,
            MinWidth = 420,
        };
        await new ContentDialog
        {
            XamlRoot = ShellRoot.XamlRoot,
            Title = Localization.Get("failure.details.title"),
            Content = box,
            CloseButtonText = Localization.Get("common.close"),
        }.ShowAsync();
    }

    private async void ConnectCore(object sender, RoutedEventArgs args) => await model.ConnectAsync();

    // ---- Layout tiers, Inspector & InfoBar animation ----

    private void ShellSizeChanged(object sender, SizeChangedEventArgs args)
    {
        var width = args.NewSize.Width;
        if (shellWindowStage == ShellWindowStage.Normal)
        {
            if (ShellRoot.Clip is null) ShellRoot.Clip = ShellClip;
            ShellClip.Rect = new Rect(0, 0, width, args.NewSize.Height);
        }
        else
        {
            ShellRoot.Clip = null;
        }
        var tier = width >= 1280 ? "wide" : width >= 960 ? "medium" : "compact";
        model.SetLayoutTier(tier);
        ApplyShellLayout(tier);
        if (shellWindowStage == ShellWindowStage.Normal)
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, UpdateTitleBarRegions);
        ApplyPlaybackBarInset();
    }

    private void ApplyShellLayout(string tier, bool animateInspector = false)
    {
        var compact = tier == "compact";
        if (compactSidebar != compact)
        {
            compactSidebar = compact;
            sidebarExpanded = !compact;
            ApplySidebarWidth();
        }
        ApplyInspector(shellPage == ShellPage.Library && tier == "wide" && model.IsInspectorOpen, animateInspector);
    }

    private void ApplyInspector(bool show, bool animate)
    {
        if (inspectorShown == show) return;
        inspectorShown = show;
        inspectorWidth ??= new FrameTimeline(0, width => InspectorColumn.Width = new GridLength(width));
        animate = animate && ContentSurface.IsLoaded && !closing && Motion.Enabled;
        if (show)
        {
            if (animate)
            {
                Motion.Show(InspectorHost, durationMs: Motion.NormalMs);
                inspectorWidth.AnimateTo(320, Motion.SlowMs, Motion.Decelerate);
            }
            else
            {
                Motion.SetOpacity(InspectorHost, 1);
                InspectorHost.Visibility = Visibility.Visible;
                inspectorWidth.SetValue(320);
            }
            return;
        }

        if (animate)
        {
            Motion.Hide(InspectorHost, collapse: false);
            inspectorWidth.AnimateTo(0, Motion.NormalMs, Motion.Decelerate, () => InspectorHost.Visibility = Visibility.Collapsed);
        }
        else
        {
            inspectorWidth.SetValue(0);
            InspectorHost.Visibility = Visibility.Collapsed;
        }
    }

    private void SetInfoBarOpen(InfoBar bar, bool open)
    {
        var current = infoBarTargets.TryGetValue(bar, out var known)
            ? known : bar.IsOpen && bar.Visibility == Visibility.Visible;
        if (current == open) return;
        infoBarTargets[bar] = open;

        var host = NotificationHost;
        var animate = host.IsLoaded && host.ActualWidth > 0 && !closing && Motion.Enabled;
        if (!animate)
        {
            notificationHeight?.Stop();
            host.Height = double.NaN;
            host.Clip = null;
            Motion.SetOpacity(bar, 1);
            bar.IsOpen = open;
            bar.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
            return;
        }

        notificationHeight ??= new FrameTimeline(host.ActualHeight, height =>
        {
            host.Height = height;
            host.Clip = new RectangleGeometry { Rect = new Rect(0, 0, host.ActualWidth, height) };
        });
        var start = notificationHeight.IsRunning ? notificationHeight.Value : host.ActualHeight;
        double target;
        if (open)
        {
            bar.IsOpen = true;
            Motion.Show(bar, offsetY: -8, durationMs: Motion.NormalMs);
            notificationHeight.Stop();
            host.Height = double.NaN;
            host.Measure(new Size(host.ActualWidth, double.PositiveInfinity));
            target = host.DesiredSize.Height;
        }
        else
        {
            target = Math.Max(0, start - (bar.ActualHeight + bar.Margin.Top + bar.Margin.Bottom));
            Motion.Hide(bar, offsetY: -8, completed: () => { if (!infoBarTargets.GetValueOrDefault(bar)) bar.IsOpen = false; });
        }

        notificationHeight.SetValue(start);
        notificationHeight.AnimateTo(target, Motion.NormalMs, Motion.Decelerate, () =>
        {
            host.Height = double.NaN;
            host.Clip = null;
        });
    }

    private void StopShellAnimations()
    {
        sidebarWidth?.Stop();
        inspectorWidth?.Stop();
        notificationHeight?.Stop();
    }

    // ---- Pure-Native Edge-to-Edge Immersive Overlay ----

    private void EnterImmersive()
    {
        if (immersiveActive) return;
        immersiveActive = true;
        windowMaximizedBeforeImmersive = AppWindow.Presenter is OverlappedPresenter current
            && current.State == OverlappedPresenterState.Maximized;
        windowPositionBeforeImmersive = AppWindow.Position;
        windowSizeBeforeImmersive = AppWindow.Size;
        immersiveMaximizedWorkArea = false;

        var hideTaskbar = model.ImmersiveTaskbarModePreference == "hide";
        immersiveTaskbarHidden = hideTaskbar;
        TitleBar.Visibility = Visibility.Collapsed;
        var overlay = ImmersiveOverlay;
        overlay.IsHitTestVisible = true;
        overlay.Start();
        overlay.SetTaskbarHidden(hideTaskbar);
        if (hideTaskbar) ApplyImmersiveWindowMode(true);
        else if (windowMaximizedBeforeImmersive) ApplyMaximizedImmersiveWorkArea();
        else ApplyFloatingImmersiveChrome();
        overlay.NotifyWebEnter();
        Motion.Show(overlay, durationMs: Motion.NormalMs);
    }

    private void ExitImmersive()
    {
        if (!immersiveActive) return;
        immersiveActive = false;
        immersiveTaskbarHidden = false;
        var wasMaximized = windowMaximizedBeforeImmersive;
        var hadWorkAreaSnap = immersiveMaximizedWorkArea;
        var restorePresenter = AppWindow.Presenter.Kind != AppWindowPresenterKind.Overlapped;
        windowMaximizedBeforeImmersive = false;
        immersiveMaximizedWorkArea = false;

        var overlay = immersiveOverlay;
        if (overlay is null) return;
        overlay.IsHitTestVisible = false;
        overlay.NotifyWebExit();
        RestoreNormalShellChrome();

        void FadeOut()
        {
            if (immersiveActive || immersiveOverlay != overlay) return;
            if (inTray)
            {
                Motion.SetOpacity(overlay, 0);
                overlay.Visibility = Visibility.Collapsed;
                return;
            }
            Motion.Hide(overlay, durationMs: 200, collapse: false);
        }

        if (!restorePresenter && !hadWorkAreaSnap)
        {
            FadeOut();
            return;
        }

        var restorePos = windowPositionBeforeImmersive;
        var restoreSize = windowSizeBeforeImmersive;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (immersiveActive) return;
            if (wasMaximized && AppWindow.Presenter is OverlappedPresenter restored)
                restored.Maximize();
            else if (restoreSize.Width > 0 && restoreSize.Height > 0)
                AppWindow.MoveAndResize(new RectInt32(restorePos.X, restorePos.Y, restoreSize.Width, restoreSize.Height));
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, FadeOut);
        });
    }

    private void ToggleImmersiveTaskbar()
    {
        var next = !immersiveTaskbarHidden;
        immersiveTaskbarHidden = next;
        ApplyImmersiveWindowMode(next);
        _ = model.SetImmersiveTaskbarModeAsync(next ? "hide" : "show");
    }

    internal void ApplyImmersiveTaskbarPreference()
    {
        var hide = model.ImmersiveTaskbarModePreference == "hide";
        immersiveOverlay?.SetTaskbarHidden(hide);
        if (!immersiveActive)
        {
            immersiveTaskbarHidden = hide;
            return;
        }
        if (immersiveTaskbarHidden == hide) return;
        immersiveTaskbarHidden = hide;
        ApplyImmersiveWindowMode(hide);
    }

    private void ApplyImmersiveWindowMode(bool hideTaskbar)
    {
        if (hideTaskbar)
        {
            immersiveMaximizedWorkArea = false;
            ApplyEdgeToEdgeFullScreen();
            return;
        }
        if (immersiveActive && windowMaximizedBeforeImmersive)
        {
            ApplyMaximizedImmersiveWorkArea();
            return;
        }
        if (!immersiveActive)
        {
            RestoreNormalShellChrome();
            return;
        }
        ApplyFloatingImmersiveChrome();
        var restorePos = windowPositionBeforeImmersive;
        var restoreSize = windowSizeBeforeImmersive;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (immersiveActive && !immersiveTaskbarHidden && restoreSize.Width > 0 && restoreSize.Height > 0)
            {
                AppWindow.MoveAndResize(new RectInt32(restorePos.X, restorePos.Y, restoreSize.Width, restoreSize.Height));
                AlignContentBridgeToClient();
            }
        });
    }

    // ---- Shared dialogs & library context menu ----

    private MenuFlyout LibraryMenu(string id)
    {
        var library = model.Libraries.First(l => l.Id == id);
        var displayName = MainViewModel.LibraryDisplayName(library);
        var menu = new MenuFlyout();
        var importPlaylist = new MenuFlyoutItem { Text = Localization.Get("library.menu.importPlaylist") };
        importPlaylist.Click += async (_, _) => await PlaylistImportUI.RunAsync(model, ShellRoot.XamlRoot, id);
        menu.Items.Add(importPlaylist);
        menu.Items.Add(new MenuFlyoutSeparator());
        var newPlaylist = new MenuFlyoutItem { Text = Localization.Get("nav.newPlaylist") + "…" };
        newPlaylist.Click += async (_, _) => { if (await AskName(Localization.Get("nav.newPlaylist")) is { } name) await model.CreatePlaylistAsync(id, name); };
        menu.Items.Add(newPlaylist);
        var rename = new MenuFlyoutItem { Text = Localization.Get("common.rename") + "…" };
        rename.Click += async (_, _) => { if (await AskName(Localization.Get("library.rename.title"), displayName) is { } name) await model.RenameLibraryAsync(id, name); };
        menu.Items.Add(rename);
        menu.Items.Add(new MenuFlyoutSeparator());
        foreach (var (label, delta) in new[] { (Localization.Get("common.moveUp"), -1), (Localization.Get("common.moveDown"), 1) })
        {
            var move = new MenuFlyoutItem { Text = label };
            move.Click += async (_, _) => await model.MoveLibraryAsync(id, delta);
            menu.Items.Add(move);
        }
        menu.Items.Add(new MenuFlyoutSeparator());
        var remove = new MenuFlyoutItem { Text = Localization.Get("library.menu.delete") };
        remove.Click += async (_, _) =>
        {
            if (await Confirm(Localization.Format("library.delete.title", ("name", displayName)),
                Localization.Get("library.delete.body"), Localization.Get("common.delete")))
                await model.DeleteLibraryAsync(id, displayName);
        };
        menu.Items.Add(remove);
        return menu;
    }

    internal async Task<string?> AskName(string title, string value = "")
    {
        var box = new TextBox { Text = value, MinWidth = 300, MaxLength = 200 };
        var d = new ContentDialog
        {
            XamlRoot = ShellRoot.XamlRoot,
            Title = title,
            Content = box,
            PrimaryButtonText = Localization.Get("common.save"),
            CloseButtonText = Localization.Get("common.cancel"),
            DefaultButton = ContentDialogButton.Primary,
        };
        return await d.ShowAsync() == ContentDialogResult.Primary && box.Text.Trim().Length > 0 ? box.Text.Trim() : null;
    }

    internal async Task<bool> Confirm(string title, string text, string? primaryButtonText = null) => await new ContentDialog
    {
        XamlRoot = ShellRoot.XamlRoot,
        Title = title,
        Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, MaxWidth = 420 },
        PrimaryButtonText = primaryButtonText ?? Localization.Get("common.delete"),
        CloseButtonText = Localization.Get("common.cancel"),
        DefaultButton = ContentDialogButton.Close,
    }.ShowAsync() == ContentDialogResult.Primary;

    private async Task AddRemote()
    {
        var name = new TextBox { Header = Localization.Get("network.add.name"), PlaceholderText = Localization.Get("network.add.name.hint") };
        var provider = new ComboBox
        {
            Header = Localization.Get("network.add.type"),
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        provider.Items.Add(new ComboBoxItem { Content = "WebDAV", Tag = "webdav" });
        provider.Items.Add(new ComboBoxItem { Content = "Navidrome / Subsonic", Tag = "subsonic" });
        provider.SelectedIndex = 0;
        var endpoint = new TextBox { Header = Localization.Get("network.add.address"), PlaceholderText = "https://" };
        var path = new TextBox { Header = Localization.Get("network.add.root"), PlaceholderText = "/" };
        var user = new TextBox { Header = Localization.Get("network.add.user") };
        var password = new PasswordBox { Header = Localization.Get("network.add.password") };
        var status = new InfoBar { IsClosable = false, IsOpen = false };
        var probeButton = new Button { Content = Localization.Get("network.add.test") };
        var panel = new StackPanel { Spacing = 10, Width = 380 };
        foreach (var c in new UIElement[] { name, provider, endpoint, path, user, password, probeButton, status })
            panel.Children.Add(c);

        RemoteConnectionDraft BuildDraft() => new(
            name.Text,
            (provider.SelectedItem as ComboBoxItem)?.Tag as string ?? "webdav",
            endpoint.Text, path.Text, user.Text, password.Password);

        probeButton.Click += async (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(endpoint.Text))
            {
                status.Message = Localization.Get("network.add.needAddress");
                status.Severity = InfoBarSeverity.Warning;
                status.IsOpen = true;
                return;
            }
            probeButton.IsEnabled = false;
            status.Message = Localization.Get("network.add.testing");
            status.Severity = InfoBarSeverity.Informational;
            status.IsOpen = true;
            try
            {
                var (ok, message) = await model.TestRemoteConnectionAsync(BuildDraft());
                status.Message = message;
                status.Severity = ok ? InfoBarSeverity.Success : InfoBarSeverity.Error;
                status.IsOpen = true;
            }
            finally { probeButton.IsEnabled = true; }
        };

        var d = new ContentDialog
        {
            XamlRoot = ShellRoot.XamlRoot,
            Title = Localization.Get("network.add.title"),
            Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto },
            PrimaryButtonText = Localization.Get("common.save"),
            CloseButtonText = Localization.Get("common.cancel"),
            DefaultButton = ContentDialogButton.Primary,
        };
        d.PrimaryButtonClick += (_, args) =>
        {
            if (!string.IsNullOrWhiteSpace(name.Text) && !string.IsNullOrWhiteSpace(endpoint.Text)) return;
            args.Cancel = true;
            status.Message = Localization.Get("network.add.needName");
            status.Severity = InfoBarSeverity.Warning;
            status.IsOpen = true;
        };
        if (await d.ShowAsync() == ContentDialogResult.Primary)
            await model.SaveRemoteConnectionAsync(BuildDraft());
    }
}
