using Microsoft.UI.Composition;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using OFPlayer_WinUI.Services;
using OFPlayer_WinUI.Views;

namespace OFPlayer.Community;

public sealed partial class MainWindow
{
    private const string CreatePlaylistTag = "action:create-playlist";
    private const string SmartGroupTag = "group:smart";
    private const string CompactSmartGroupTag = "menu:smart";
    private const string OpenedPlayerTag = "opened:player";
    private const string MusicToolsTag = "tools:music";
    private const double SidebarOpenWidth = 224;
    private const double SidebarCompactWidth = 48;

    private sealed record NavEntry(string Tag, string Label, string? IconKey = null, string? Glyph = null,
        bool Header = false, bool Selectable = true, string? PlaylistId = null, IReadOnlyList<NavEntry>? Children = null);

    private static readonly (string View, string Label, string Icon)[] LibraryViews =
    {
        ("albums", "nav.albums", "MusicIcon.Albums"),
        ("artists", "nav.artists", "MusicIcon.Artists"),
        ("all-favorites", "nav.favorites", "MusicIcon.Favorites"),
        ("all-plays", "nav.recentPlays", "MusicIcon.History"),
        ("recent-imports", "nav.recentImports", "MusicIcon.RecentImports"),
        ("current-queue", "nav.queue", "MusicIcon.Queue"),
    };

    private bool navigationRefreshQueued, sidebarExpanded = true, createPlaylistOpen;
    private bool? compactSidebar;
    private int sidebarLayoutRevision;
    private double? sidebarSavedScrollOffset;
    private FrameTimeline? sidebarWidth;
    private CompositionPropertySet? sidebarMotion;
    private ScrollViewer? navigationScroller;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? smartHoverTimer;
    private bool smartHoverOpened, smartProgrammatic, smartEventsHooked, compactSmartNavigation;
    private MenuFlyout? compactSmartMenu;
    private bool SmartCollapsed => model.SmartPlaylistsPreference == "collapsed";

    private void ApplyNavigationStrings()
    {
        model.RefreshLocalizedText();
        ApplySidebarToggleLabel();
        MissingKeepButton.Content = Localization.Get("missing.keep");
        MissingReviewButton.Content = Localization.Get("missing.review");
        MissingTracksInfoBar.Title = Localization.Get("missing.title");
        ApplyMissingTracksReviewState();
        ApplyViewModelState();
        BuildNavigation();
    }

    private void ApplySidebarToggleLabel()
    {
        var label = Localization.Get(sidebarExpanded ? "nav.collapse" : "nav.expand");
        AutomationProperties.SetName(SidebarToggle, label);
        ToolTipService.SetToolTip(SidebarToggle, label);
    }

    private List<NavEntry> SmartNavEntries()
    {
        var entries = new List<NavEntry>();
        foreach (var playlist in model.PlaylistsForLibrary(model.ActiveLibraryId, includeSystem: true).Where(p => p.Kind == "system"))
            entries.Add(new($"playlist:{playlist.Id}",
                playlist.SystemKey == "all-tracks" ? Localization.Get("nav.allSongs") : playlist.Name,
                IconKey: "MusicIcon.AllTracks"));
        foreach (var (view, label, icon) in LibraryViews)
            entries.Add(new($"view:{view}", Localization.Get(label), IconKey: icon));
        return entries;
    }

    private List<NavEntry> DesiredNavigation()
    {
        if (videoMode) return [new("video:library", Localization.Get("source.video"), Glyph: "\uE173")];
        var entries = new List<NavEntry>();
        if (SmartCollapsed)
        {
            entries.Add(new(SmartGroupTag, Localization.Get("nav.smartPlaylists"), Glyph: "\uE71D", Selectable: false, Children: SmartNavEntries()));
            entries.Add(new(CompactSmartGroupTag, Localization.Get("nav.smartPlaylists"), Glyph: "\uE71D", Selectable: false));
        }
        else entries.AddRange(SmartNavEntries());

        entries.Add(new("header:playlists", Localization.Get("nav.playlists"), Header: true));
        entries.Add(new(CreatePlaylistTag, Localization.Get("nav.newPlaylist"), Glyph: "\uE710", Selectable: false));
        foreach (var playlist in model.PlaylistsForLibrary(model.ActiveLibraryId))
            entries.Add(new($"playlist:{playlist.Id}", playlist.Name, IconKey: "MusicIcon.EighthPair", PlaylistId: playlist.Id));
        return entries;
    }

    private static string? TagOf(object item) => (item as FrameworkElement)?.Tag as string;

    private IEnumerable<NavigationViewItem> AllNavigationItems()
    {
        foreach (var item in Navigation.MenuItems.Concat(Navigation.FooterMenuItems).OfType<NavigationViewItem>())
        {
            yield return item;
            foreach (var child in item.MenuItems.OfType<NavigationViewItem>()) yield return child;
        }
    }

    private void BuildNavigation()
    {
        if (navigationRefreshQueued || closing) return;
        navigationRefreshQueued = true;
        DispatcherQueue.TryEnqueue(() =>
        {
            navigationRefreshQueued = false;
            if (closing) return;
            navigating = true;
            try
            {
                var desired = DesiredNavigation();
                var offset = NavigationScroller()?.VerticalOffset;
                SyncNavigationItems(Navigation.MenuItems, desired);
                foreach (var entry in desired.Where(e => e.Children is not null))
                    if (Navigation.MenuItems.OfType<NavigationViewItem>().FirstOrDefault(i => TagOf(i) == entry.Tag) is { } group)
                        SyncNavigationItems(group.MenuItems, entry.Children!);

                var footerDesired = new List<NavEntry>
                {
                    new(OpenedPlayerTag, Localization.Get("opened.player"), Glyph: "\uE768"),
                    new(MusicToolsTag, Localization.Get("tools.title"), Glyph: "\uE90F"),
                };
                SyncNavigationItems(Navigation.FooterMenuItems, footerDesired);

                if (Navigation.SettingsItem is NavigationViewItem settings)
                {
                    settings.Content = Localization.Get("settings.title");
                    AutomationProperties.SetName(settings, Localization.Get("settings.title"));
                    ToolTipService.SetToolTip(settings, Localization.Get("settings.title"));
                }

                SyncNavigationSelection();
                if (offset is > 0)
                    DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
                    {
                        if (!closing && NavigationScroller() is { } scroller && Math.Abs(scroller.VerticalOffset - offset.Value) > 1)
                            scroller.ChangeView(null, Math.Min(offset.Value, scroller.ScrollableHeight), null, true);
                    });
            }
            finally { navigating = false; }
        });
    }

    private void SyncNavigationItems(IList<object> items, IReadOnlyList<NavEntry> desired)
    {
        for (var index = 0; index < desired.Count; index++)
        {
            var entry = desired[index];
            if (index < items.Count && TagOf(items[index]) == entry.Tag)
            {
                ApplyNavEntry(items[index], entry);
                continue;
            }
            var existing = -1;
            for (var probe = index + 1; probe < items.Count; probe++)
                if (TagOf(items[probe]) == entry.Tag) { existing = probe; break; }
            if (existing >= 0)
            {
                var moved = items[existing];
                items.RemoveAt(existing);
                items.Insert(index, moved);
                ApplyNavEntry(moved, entry);
            }
            else items.Insert(index, CreateNavItem(entry));
        }
        while (items.Count > desired.Count) items.RemoveAt(items.Count - 1);
    }

    private object CreateNavItem(NavEntry entry)
    {
        if (entry.Header)
            return new NavigationViewItemHeader { Tag = entry.Tag, Content = entry.Label, IsTabStop = false, Margin = new(0, 8, 0, 0) };
        var item = new NavigationViewItem
        {
            Tag = entry.Tag,
            Content = new TextBlock { Text = entry.Label, TextTrimming = TextTrimming.CharacterEllipsis },
            SelectsOnInvoked = entry.Selectable,
            Icon = entry.IconKey is not null
                ? AnimatedMusicIcon.TryCreate(entry.IconKey) ?? MusicIconGeometryLoader.CreatePathIcon(entry.IconKey)
                : new FontIcon { Glyph = entry.Glyph ?? "\uE8D6" },
        };
        if (entry.PlaylistId is not null) item.ContextFlyout = PlaylistMenu(entry.PlaylistId);
        if (entry.Tag == SmartGroupTag) WireSmartGroup(item);
        if (entry.Tag == CompactSmartGroupTag) WireCompactSmartMenu(item);
        ApplyNavEntry(item, entry);
        return item;
    }

    private void ApplyNavEntry(object item, NavEntry entry)
    {
        if (item is NavigationViewItemHeader header)
        {
            if (header.Content as string != entry.Label) header.Content = entry.Label;
            return;
        }
        if (item is not NavigationViewItem row) return;
        if (entry.Tag is SmartGroupTag or CompactSmartGroupTag)
            row.Visibility = (entry.Tag == CompactSmartGroupTag) == compactSmartNavigation ? Visibility.Visible : Visibility.Collapsed;
        if (row.Content is TextBlock text && text.Text != entry.Label) text.Text = entry.Label;
        AutomationProperties.SetName(row, entry.Label);
        if (entry.Tag == CreatePlaylistTag) row.IsEnabled = model.IsConnected;
        var count = entry.Tag.StartsWith("playlist:", StringComparison.Ordinal) ? model.Counts.ForPlaylist(entry.Tag[9..])
            : entry.Tag.StartsWith("view:", StringComparison.Ordinal) ? model.Counts.ForView(entry.Tag[5..]) : -1;
        var tip = count < 0 ? entry.Label : Localization.Format(entry.Tag is "view:albums" or "view:artists" ? "nav.tip.groups" : "nav.tip.songs",
            ("name", entry.Label), ("count", count.ToString("N0", Localization.Culture)));
        if (ToolTipService.GetToolTip(row) as string != tip) ToolTipService.SetToolTip(row, tip);
    }

    private void SyncNavigationSelection()
    {
        var outer = navigating;
        navigating = true;
        try
        {
            object? target;
            if (shellPage == ShellPage.Settings) target = Navigation.SettingsItem;
            else if (shellPage == ShellPage.Opened) target = AllNavigationItems().FirstOrDefault(i => TagOf(i) == OpenedPlayerTag);
            else if (shellPage == ShellPage.MusicTools) target = AllNavigationItems().FirstOrDefault(i => TagOf(i) == MusicToolsTag);
            else
            {
                var tag = videoMode ? "video:library" : model.IsRemoteMode ? null : model.ActiveCollectionRef;
                var selected = AllNavigationItems().FirstOrDefault(item => TagOf(item) == tag);
                if (selected is not null && Navigation.MenuItems.OfType<NavigationViewItem>().FirstOrDefault(group => group.MenuItems.Contains(selected)) is { IsExpanded: false } closed)
                    selected = compactSmartNavigation
                        ? Navigation.MenuItems.OfType<NavigationViewItem>().FirstOrDefault(i => TagOf(i) == CompactSmartGroupTag) ?? closed
                        : closed;
                target = selected;
            }
            if (!ReferenceEquals(Navigation.SelectedItem, target)) Navigation.SelectedItem = target;
        }
        finally { navigating = outer; }
    }

    private async void NavigationChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs e)
    {
        if (navigating) return;
        if (e.IsSettingsSelected) { ShowPage(ShellPage.Settings); return; }
        if (e.SelectedItem is not NavigationViewItem { Tag: string tag } || tag is SmartGroupTag or CompactSmartGroupTag or CreatePlaylistTag) return;
        if (tag == OpenedPlayerTag) { ShowPage(ShellPage.Opened); return; }
        if (tag == MusicToolsTag) { ShowPage(ShellPage.MusicTools); return; }
        if (tag == "video:library") { await OpenVideoPageAsync(); return; }
        await NavigateToCollectionAsync(tag);
    }

    private async Task NavigateToCollectionAsync(string tag)
    {
        model.CloseRemote();
        ShowPage(ShellPage.Library);
        if (model.IsLyricsVisible) await model.ToggleLyricsAsync();
        if (tag.StartsWith("playlist:", StringComparison.Ordinal)) await model.SelectPlaylistAsync(model.ActiveLibraryId, tag[9..]);
        else if (tag.StartsWith("view:", StringComparison.Ordinal)) await model.SelectViewAsync(tag[5..]);
        BuildNavigation();
    }

    private async void NavigationInvoked(NavigationView sender, NavigationViewItemInvokedEventArgs e)
    {
        var tag = TagOf(e.InvokedItemContainer);
        if (tag == CompactSmartGroupTag && e.InvokedItemContainer is NavigationViewItem anchor)
        {
            ShowCompactSmartMenu(anchor, hover: false);
            return;
        }
        if (tag != CreatePlaylistTag || createPlaylistOpen) return;
        createPlaylistOpen = true;
        try
        {
            if (await AskName(Localization.Get("nav.newPlaylist")) is { } name)
                await model.CreatePlaylistAsync(model.ActiveLibraryId, name);
        }
        finally { createPlaylistOpen = false; BuildNavigation(); }
    }

    private MenuFlyout PlaylistMenu(string id)
    {
        var menu = new MenuFlyout();
        menu.Opening += (_, _) =>
        {
            menu.Items.Clear();
            var rename = new MenuFlyoutItem { Text = Localization.Get("common.rename") + "…" };
            rename.Click += async (_, _) =>
            {
                var playlist = model.PlaylistsForLibrary(model.ActiveLibraryId).FirstOrDefault(p => p.Id == id);
                if (playlist is not null && await AskName(Localization.Get("playlist.rename.title"), playlist.Name) is { } name)
                    await model.RenamePlaylistAsync(id, name);
            };
            menu.Items.Add(rename);
            menu.Items.Add(new MenuFlyoutSeparator());
            var libraryId = model.ActiveLibraryId;
            foreach (var (label, delta) in new[] { (Localization.Get("common.moveUp"), -1), (Localization.Get("common.moveDown"), 1) })
            {
                var move = new MenuFlyoutItem { Text = label };
                move.Click += async (_, _) => await model.MovePlaylistAsync(libraryId, id, delta);
                menu.Items.Add(move);
            }
            menu.Items.Add(new MenuFlyoutSeparator());
            var delete = new MenuFlyoutItem { Text = Localization.Get("playlist.menu.delete") };
            delete.Click += async (_, _) =>
            {
                var playlist = model.PlaylistsForLibrary(model.ActiveLibraryId).FirstOrDefault(p => p.Id == id);
                if (playlist is not null && await Confirm(Localization.Format("playlist.delete.title", ("name", playlist.Name)),
                    Localization.Get("playlist.delete.body"), Localization.Get("common.delete")))
                    await model.DeletePlaylistAsync(id, playlist.Name);
            };
            menu.Items.Add(delete);
        };
        return menu;
    }

    private void WireSmartGroup(NavigationViewItem group)
    {
        if (!smartEventsHooked)
        {
            smartEventsHooked = true;
            Navigation.Expanding += (_, args) =>
            {
                if (!smartProgrammatic && TagOf(args.ExpandingItemContainer) == SmartGroupTag) smartHoverOpened = false;
                DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, SyncNavigationSelection);
            };
            Navigation.Collapsed += (_, _) => DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, SyncNavigationSelection);
        }
        group.PointerEntered += (_, _) => ScheduleSmartGroup(group, true);
        group.PointerExited += (_, _) => ScheduleSmartGroup(group, false);
    }

    private void ScheduleSmartGroup(NavigationViewItem group, bool open)
    {
        smartHoverTimer?.Stop();
        if (!sidebarExpanded || compactSmartNavigation || !group.IsLoaded || closing) return;
        if (open ? group.IsExpanded : !(group.IsExpanded && smartHoverOpened)) return;
        var timer = smartHoverTimer = DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromMilliseconds(open ? 250 : 450);
        timer.IsRepeating = false;
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            if (!ReferenceEquals(timer, smartHoverTimer) || !sidebarExpanded || compactSmartNavigation ||
                !SmartCollapsed || !group.IsLoaded || closing || group.IsExpanded == open) return;
            smartProgrammatic = true;
            try { smartHoverOpened = open; group.IsExpanded = open; }
            finally { smartProgrammatic = false; }
        };
        timer.Start();
    }

    private void CollapseSmartNavigationForPaneClose()
    {
        smartHoverTimer?.Stop();
        smartHoverTimer = null;
        smartHoverOpened = false;
        compactSmartMenu?.Hide();
        var inline = Navigation.MenuItems.OfType<NavigationViewItem>().FirstOrDefault(item => TagOf(item) == SmartGroupTag);
        if (inline is not null && inline.IsExpanded) inline.IsExpanded = false;
    }

    private void SetCompactSmartNavigation(bool compact)
    {
        if (compactSmartNavigation == compact) return;
        compactSmartNavigation = compact;
        smartHoverTimer?.Stop();
        smartHoverTimer = null;
        smartHoverOpened = false;
        compactSmartMenu?.Hide();
        var rows = Navigation.MenuItems.OfType<NavigationViewItem>();
        var inline = rows.FirstOrDefault(item => TagOf(item) == SmartGroupTag);
        var shortcut = rows.FirstOrDefault(item => TagOf(item) == CompactSmartGroupTag);
        if (inline is null || shortcut is null) return;
        (compact ? shortcut : inline).Visibility = Visibility.Visible;
        SyncNavigationSelection();
        if (compact && inline.IsExpanded && Navigation.IsPaneOpen) inline.IsExpanded = false;
        (compact ? inline : shortcut).Visibility = Visibility.Collapsed;
    }

    private void WireCompactSmartMenu(NavigationViewItem anchor)
    {
        var delay = DispatcherQueue.CreateTimer();
        delay.Interval = TimeSpan.FromMilliseconds(250);
        delay.IsRepeating = false;
        delay.Tick += (_, _) => ShowCompactSmartMenu(anchor, hover: true);
        anchor.PointerEntered += (_, args) =>
        {
            if (args.Pointer.PointerDeviceType == Microsoft.UI.Input.PointerDeviceType.Mouse) delay.Start();
        };
        anchor.PointerExited += (_, _) => delay.Stop();
        anchor.Unloaded += (_, _) =>
        {
            delay.Stop();
            if (compactSmartMenu is { } menu && ReferenceEquals(menu.Target, anchor)) menu.Hide();
        };
    }

    private void ShowCompactSmartMenu(NavigationViewItem anchor, bool hover)
    {
        if (!compactSmartNavigation || sidebarExpanded || !anchor.IsLoaded || !SmartCollapsed ||
            closing || navigating || compactSmartMenu is not null) return;

        var menu = new MenuFlyout();
        foreach (var entry in SmartNavEntries())
        {
            var item = new MenuFlyoutItem { Text = entry.Label };
            if (entry.IconKey is not null)
                item.Icon = MusicIconGeometryLoader.CreatePathIcon(entry.IconKey);
            var targetTag = entry.Tag;
            item.Click += async (_, _) => await NavigateToCollectionAsync(targetTag);
            menu.Items.Add(item);
        }
        menu.Closed += (_, _) => { if (ReferenceEquals(compactSmartMenu, menu)) compactSmartMenu = null; };
        compactSmartMenu = menu;
        menu.ShowAt(anchor, new FlyoutShowOptions
        {
            Placement = FlyoutPlacementMode.RightEdgeAlignedTop,
            ShowMode = hover ? FlyoutShowMode.TransientWithDismissOnPointerMoveAway : FlyoutShowMode.Standard,
        });
    }

    private void ToggleSidebar(object sender, RoutedEventArgs e)
    {
        sidebarExpanded = !sidebarExpanded;
        ApplySidebarWidth(animate: true);
    }

    private void ApplySidebarWidth(bool animate = false)
    {
        if (!sidebarExpanded && sidebarSavedScrollOffset is null)
            sidebarSavedScrollOffset = NavigationScroller()?.VerticalOffset ?? 0;
        var target = sidebarExpanded ? SidebarOpenWidth : SidebarCompactWidth;
        var revision = ++sidebarLayoutRevision;
        EnsureSidebarMotion();
        ApplySidebarToggleLabel();
        void Settle()
        {
            ContentBackdropPresentation.SetLayoutAnimating(false);
            if (sidebarExpanded) return;
            DispatcherQueue.TryEnqueue(() =>
            {
                if (closing || sidebarExpanded || revision != sidebarLayoutRevision) return;
                SetPaneCompact(true, revision);
            });
        }
        if (sidebarExpanded) SetPaneCompact(false, revision);
        if (animate && SidebarViewport.IsLoaded && !closing && Motion.Enabled)
        {
            ContentBackdropPresentation.SetLayoutAnimating(true);
            sidebarWidth!.AnimateTo(target, sidebarExpanded ? Motion.NormalMs : 200, Motion.Decelerate, Settle);
        }
        else
        {
            ContentBackdropPresentation.SetLayoutAnimating(false);
            sidebarWidth!.SetValue(target);
            Settle();
        }
    }

    private void SetPaneCompact(bool compact, int revision)
    {
        if (compact) CollapseSmartNavigationForPaneClose();
        ModeSwitch.Compact = compact;
        Sources.Compact = compact;
        Sources.Width = (compact ? SidebarCompactWidth : SidebarOpenWidth) - 8;
        ApplyNavigationPaneState(compact, revision, attempt: 0);
    }

    private void ApplyNavigationPaneState(bool compact, int revision, int attempt)
    {
        if (closing || revision != sidebarLayoutRevision || sidebarExpanded == compact) return;
        var desiredOpen = !compact;
        try
        {
            if (Navigation.PaneDisplayMode != NavigationViewPaneDisplayMode.Left)
                Navigation.PaneDisplayMode = NavigationViewPaneDisplayMode.Left;
            if (Navigation.IsPaneOpen != desiredOpen)
            {
                if (attempt > 0)
                {
                    var outer = navigating;
                    navigating = true;
                    try
                    {
                        Navigation.SelectedItem = null;
                        Navigation.IsPaneOpen = desiredOpen;
                    }
                    finally { navigating = outer; }
                }
                else
                {
                    Navigation.IsPaneOpen = desiredOpen;
                }
            }
        }
        catch (System.Runtime.InteropServices.COMException error) when (error.HResult == unchecked((int)0x80004005))
        {
            if (attempt < 4)
            {
                DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
                    ApplyNavigationPaneState(compact, revision, attempt + 1));
            }
            return;
        }

        var restoreOffset = sidebarSavedScrollOffset;
        if (!compact) sidebarSavedScrollOffset = null;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (closing || revision != sidebarLayoutRevision || sidebarExpanded == compact) return;
            SetCompactSmartNavigation(compact);
            SyncNavigationSelection();
            if (restoreOffset is double saved)
            {
                DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
                {
                    if (closing || revision != sidebarLayoutRevision || sidebarExpanded == compact) return;
                    if (NavigationScroller() is { } scroller)
                        scroller.ChangeView(null, Math.Clamp(saved, 0, scroller.ScrollableHeight), null, disableAnimation: true);
                });
            }
        });
    }

    private void EnsureSidebarMotion()
    {
        if (sidebarMotion is not null) return;
        var sidebar = ElementCompositionPreview.GetElementVisual(SidebarViewport);
        var compositor = sidebar.Compositor;
        var motion = sidebarMotion = compositor.CreatePropertySet();
        motion.InsertScalar("Width", (float)SidebarSpace.Width);
        var clip = compositor.CreateInsetClip();
        var reveal = compositor.CreateExpressionAnimation("224 - motion.Width");
        reveal.SetReferenceParameter("motion", motion);
        clip.StartAnimation("RightInset", reveal);
        sidebar.Clip = clip;
        sidebarWidth = new FrameTimeline(SidebarSpace.Width, width =>
        {
            SidebarSpace.Width = width;
            motion.InsertScalar("Width", (float)width);
        });
    }

    private ScrollViewer? NavigationScroller() =>
        navigationScroller ??= FindDescendant<ScrollViewer>(Navigation, viewer => viewer.Name == "MenuItemsScrollViewer");

    private static T? FindDescendant<T>(DependencyObject root, Func<T, bool> match) where T : DependencyObject
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            var child = VisualTreeHelper.GetChild(root, index);
            if (child is T typed && match(typed)) return typed;
            if (FindDescendant(child, match) is { } nested) return nested;
        }
        return null;
    }

    // ---- Title bar & minimum window size ----

    private void ConfigureTitleBar()
    {
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(TitleBar);
        if (AppWindowTitleBar.IsCustomizationSupported())
            AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Tall;
        AppWindow.Changed += (_, args) =>
        {
            if (args.DidSizeChange || args.DidPositionChange) SyncTitleBarInsets();
        };
        foreach (var bar in new[] { Status, MissingTracksInfoBar })
        {
            bar.Visibility = bar.IsOpen ? Visibility.Visible : Visibility.Collapsed;
            bar.RegisterPropertyChangedCallback(InfoBar.IsOpenProperty, (sender, _) =>
            {
                if (sender is InfoBar info) info.Visibility = info.IsOpen ? Visibility.Visible : Visibility.Collapsed;
            });
        }
    }

    private void TitleBarEntryLoaded(object sender, RoutedEventArgs e) => SyncTitleBarInsets();
    private void TitleBarEntrySizeChanged(object sender, SizeChangedEventArgs e) => SyncTitleBarInsets();

    private void SyncTitleBarInsets()
    {
        if (!ExtendsContentIntoTitleBar || TitleBar.Visibility != Visibility.Visible) return;
        if (TitleBar.XamlRoot is not { } root || !TitleBar.IsLoaded) return;
        var scale = root.RasterizationScale > 0 ? root.RasterizationScale : 1.0;
        var left = AppWindow.TitleBar.LeftInset / scale;
        var right = AppWindow.TitleBar.RightInset > 0 ? AppWindow.TitleBar.RightInset / scale : 138.0;
        var target = new Thickness(Math.Max(4, left + 4), 0, Math.Max(138, right + 6), 0);
        if (TitleBar.Padding != target) TitleBar.Padding = target;
        UpdateTitleBarRegions();
    }

    private void UpdateTitleBarRegions()
    {
        if (!ExtendsContentIntoTitleBar || TitleBar.Visibility != Visibility.Visible) return;
        if (TitleBar.XamlRoot is not { } root || !SidebarToggle.IsLoaded) return;
        var bounds = SidebarToggle.TransformToVisual(null).TransformBounds(new Windows.Foundation.Rect(0, 0, SidebarToggle.ActualWidth, SidebarToggle.ActualHeight));
        var scale = root.RasterizationScale;
        Microsoft.UI.Input.InputNonClientPointerSource.GetForWindowId(AppWindow.Id).SetRegionRects(
            Microsoft.UI.Input.NonClientRegionKind.Passthrough,
            [new Windows.Graphics.RectInt32((int)Math.Round(bounds.X * scale), (int)Math.Round(bounds.Y * scale),
                (int)Math.Round(bounds.Width * scale), (int)Math.Round(bounds.Height * scale))]);
    }

    private void ApplyMinimumWindowSize()
    {
        if (AppWindow.Presenter is not OverlappedPresenter presenter) return;
        var scale = ShellRoot.XamlRoot?.RasterizationScale ?? GetDpiForWindow(Hwnd) / 96.0;
        presenter.PreferredMinimumWidth = (int)Math.Ceiling(640 * scale);
        presenter.PreferredMinimumHeight = (int)Math.Ceiling(480 * scale);
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(nint window);
}
