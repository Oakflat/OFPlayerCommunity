using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using OFPlayer.WinUI.Core.Navigation;
using OFPlayer_WinUI.Views;

namespace OFPlayer.Community;

public sealed partial class MainWindow
{
    private ShellPage shellWorld = ShellPage.Library;
    private int shellTransitionRevision;

    private void PagesHostLoaded(object sender, RoutedEventArgs args)
    {
        PagesHost.Loaded -= PagesHostLoaded;
        PageTransition.AttachPerspectiveHost(PagesHost, PagesMask, PagesViewport);
        LibraryPage.AttachCollectionMotion(LibraryCollectionOrder);
        SettingsPage.AttachSectionMotion();
        MusicToolsPage.AttachSectionMotion();
    }

    private void InitializePlaybackBarInset()
    {
        PlaybackBar.SizeChanged += (_, _) => ApplyPlaybackBarInset();
        PlaybackBar.RegisterPropertyChangedCallback(UIElement.VisibilityProperty, (_, _) => ApplyPlaybackBarInset());
    }

    private void ApplyPlaybackBarInset()
    {
        if (LibraryPage is null || PlaybackBar is null) return;
        var inset = PlaybackBar.Visibility == Visibility.Visible ? PlaybackBar.ActualHeight : 0;
        LibraryPage.SetPlaybackBarInset(inset);
        var clear = new Thickness(0, 0, 0, inset);
        foreach (var page in new FrameworkElement[] { SettingsPage, MusicToolsPage, VideoPage })
            page.Margin = clear;
        InspectorHost.Padding = clear;
    }

    private FrameworkElement PageElement(ShellPage page) => page switch
    {
        ShellPage.Settings => SettingsPage,
        ShellPage.MusicTools => MusicToolsPage,
        ShellPage.Opened => OpenedPlayer,
        ShellPage.Video => VideoPage,
        _ => LibraryPage,
    };

    private void TransitionShellPage(ShellPage previous, ShellPage page, bool navigatingBack)
    {
        var world = page == ShellPage.Video ? ShellPage.Video : ShellPage.Library;
        var worldSwitch = shellWorld != world;
        var plan = ShellTransitionPlanner.Plan(previous.ToString(), page.ToString(),
            worldSwitch ? WorldOrder(shellWorld) : SidebarPageOrder(previous),
            worldSwitch ? WorldOrder(world) : SidebarPageOrder(page), navigatingBack, worldSwitch);
        shellWorld = world;

        var revision = ++shellTransitionRevision;
        var outgoing = previous == page ? null : PageElement(previous);
        var incoming = PageElement(page);
        foreach (var child in PagesHost.Children.OfType<FrameworkElement>())
        {
            if (child != incoming && child != outgoing && child.Visibility == Visibility.Visible)
                PageTransition.Collapse(child);
        }

        PageTransition.Transition(outgoing, incoming, PagesHost.IsLoaded ? plan.Kind : ShellTransitionKind.None, plan.Direction);
        if (!PagesHost.IsLoaded || !Motion.Enabled) return;

        switch (page)
        {
            case ShellPage.Opened: OpenedPlayer.PlayStageEntrance(); break;
            case ShellPage.MusicTools: MusicToolsPage.PlayPageEntrance(); break;
        }

        if (plan.Kind is ShellTransitionKind.WorldHorizontal or ShellTransitionKind.WorldVideo)
            DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () => CascadeSidebar(revision, plan.Direction));
    }

    private void CascadeSidebar(int revision, int direction)
    {
        if (revision != shellTransitionRevision || closing || !Motion.Enabled || !sidebarExpanded ||
            sidebarWidth?.IsRunning == true || !Navigation.IsPaneOpen)
            return;

        var labels = SidebarCascadeItems().Select(item => item.Content)
            .OfType<TextBlock>().Where(label => label.IsLoaded && label.ActualWidth > 0 && label.Visibility == Visibility.Visible)
            .Cast<UIElement>().Take(10).ToArray();
        RegionMotion.CascadeElementsHorizontal(labels, direction);
    }

    private IEnumerable<NavigationViewItem> SidebarCascadeItems()
    {
        foreach (var item in Navigation.MenuItems.OfType<NavigationViewItem>())
        {
            yield return item;
            if (!item.IsExpanded) continue;
            foreach (var child in item.MenuItems.OfType<NavigationViewItem>())
                yield return child;
        }
    }

    private static int WorldOrder(ShellPage page) => page == ShellPage.Video ? 1 : 0;

    private int SidebarPageOrder(ShellPage page)
    {
        if (page is ShellPage.Library or ShellPage.Video) return 0;
        var tag = page switch
        {
            ShellPage.Opened => OpenedPlayerTag,
            ShellPage.MusicTools => MusicToolsTag,
            _ => null,
        };
        for (var i = 0; i < Navigation.FooterMenuItems.Count; i++)
            if (tag is not null && TagOf(Navigation.FooterMenuItems[i]) == tag) return 1 + i;
        return 1 + Navigation.FooterMenuItems.Count;
    }

    private int LibraryCollectionOrder(string? collection)
    {
        var order = 0;
        foreach (var entry in SmartNavEntries())
        {
            if (entry.Tag == collection) return order;
            order++;
        }
        foreach (var playlist in model.PlaylistsForLibrary(model.ActiveLibraryId))
        {
            if (collection == $"playlist:{playlist.Id}") return order;
            order++;
        }
        return order;
    }
}
