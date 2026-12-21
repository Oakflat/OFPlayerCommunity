using System.Collections.Specialized;
using System.ComponentModel;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.Storage.Pickers;
using Windows.System;
using OFPlayer_WinUI.Models;
using OFPlayer_WinUI.ViewModels;
using OFPlayer_WinUI.Services;

namespace OFPlayer_WinUI.Views;

public sealed partial class LibraryPageView
{
    // ---- row-level actions (old front-end: inline favorite + more menu) ----

    private async void RowFavoriteClicked(object sender, RoutedEventArgs args)
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.BeginOperation("LibraryPageView.xaml.RowFavoriteClicked");
        if (viewModel is null || (sender as FrameworkElement)?.DataContext is not TrackQueryRow row)
        {
            return;
        }

        await viewModel.SetFavoriteAsync(row.Id, !row.Favorite);
    }

    private async void RowMoreClicked(object sender, RoutedEventArgs args)
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.BeginOperation("LibraryPageView.xaml.RowMoreClicked");
        if (viewModel is null || sender is not FrameworkElement anchor || anchor.DataContext is not TrackQueryRow row)
        {
            return;
        }

        BuildTrackMenu(new[] { row }).ShowAt(anchor);
    }

    private void RowFavoriteLoaded(object sender, RoutedEventArgs args)
    {
        if (sender is Button button) SetTip(button, Localization.Get("track.favorite.toggle"));
    }

    private void RowMoreLoaded(object sender, RoutedEventArgs args)
    {
        if (sender is Button button) SetTip(button, Localization.Get("common.more"));
    }

    /// <summary>
    /// Right-click, or the context-menu key on the focused row. The menu acts on the
    /// row it was opened on; when that row is part of a multi-selection it acts on
    /// the whole selection, matching the command bar.
    /// </summary>
    private void TracksContextRequested(UIElement sender, Microsoft.UI.Xaml.Input.ContextRequestedEventArgs args)
    {
        if (viewModel is null) return;
        TrackQueryRow? row;
        var hasPoint = args.TryGetPosition(Tracks, out var point);
        if (hasPoint) row = (args.OriginalSource as FrameworkElement)?.DataContext as TrackQueryRow;
        else row = (Microsoft.UI.Xaml.Input.FocusManager.GetFocusedElement(XamlRoot) as ListViewItem)?.Content as TrackQueryRow;
        if (row is null) return;
        args.Handled = true;
        var selected = SelectedRows();
        IReadOnlyList<TrackQueryRow> targets = viewModel.IsMultiSelect && selected.Count > 1 && selected.Contains(row) ? selected : new[] { row };
        var flyout = BuildTrackMenu(targets);
        if (hasPoint) flyout.ShowAt(Tracks, new Microsoft.UI.Xaml.Controls.Primitives.FlyoutShowOptions { Position = point });
        else if (Tracks.ContainerFromItem(row) is FrameworkElement container) flyout.ShowAt(container);
    }

    private MenuFlyout BuildTrackMenu(IReadOnlyList<TrackQueryRow> rows)
    {
        var model = viewModel!;
        var text = Localization.Get;
        var ids = model.Tracks.Where(rows.Contains).Select(row => row.Id).ToList();
        var single = rows.Count == 1 ? rows[0] : null;
        var flyout = new MenuFlyout();

        MenuFlyoutItem Item(string label, string glyph, Func<Task> action)
        {
            var item = new MenuFlyoutItem { Text = label, Icon = new FontIcon { Glyph = glyph } };
            item.Click += async (_, _) => await action();
            return item;
        }

        flyout.Items.Add(single is not null
            ? Item(text("player.play"), "\uE768", () => model.PlayTrackAsync(single))
            : Item(text("library.selection.play"), "\uE768", () => model.PlayRowsAsync(rows)));
        MenuFlyoutItem QueueItem(string key, string glyph, Func<Task> action)
        {
            var item = Item(text(key), glyph, action);
            item.IsEnabled = model.CanEditQueueTracks(ids);
            if (!item.IsEnabled) ToolTipService.SetToolTip(item, text(model.CanEditLocalQueue ? "queue.currentKept" : "queue.localOnly"));
            return item;
        }
        flyout.Items.Add(QueueItem("queue.next", "\uE893", () => model.PlayTracksNextAsync(ids)));
        flyout.Items.Add(QueueItem("queue.append", "\uE710", () => model.AppendTracksToQueueAsync(ids)));
        if (model.ActiveCollectionRef == "view:current-queue")
            flyout.Items.Add(QueueItem("queue.remove", "\uE738", () => model.RemoveTracksFromQueueAsync(ids)));
        flyout.Items.Add(new MenuFlyoutSeparator());
        if (single is not null && !model.IsRemoteMode && single.LibraryId.Length > 0)
        {
            var artists = single.Artists.Where(CatalogNames.IsKnown).ToArray();
            if (artists.Length == 1) flyout.Items.Add(Item(text("track.goToArtist"), "\uE77B", () => model.NavigateToArtistAsync(artists[0])));
            else if (artists.Length > 1)
            {
                var artistMenu = new MenuFlyoutSubItem { Text = text("track.goToArtist"), Icon = new FontIcon { Glyph = "\uE77B" } };
                foreach (var artist in artists) artistMenu.Items.Add(Item(artist, "\uE77B", () => model.NavigateToArtistAsync(artist)));
                flyout.Items.Add(artistMenu);
            }
            var albumItem = Item(text("track.goToAlbum"), "\uE93C", () => model.NavigateToAlbumAsync(single.Album));
            albumItem.IsEnabled = CatalogNames.IsKnown(single.Album);
            flyout.Items.Add(albumItem);
        }
        if (single?.IsFileMissing == true)
            flyout.Items.Add(Item(text("missing.file.manage"), "\uE838", () => ShowMissingFileAsync(single)));
        var favorite = !rows.All(row => row.Favorite);
        flyout.Items.Add(Item(text(favorite ? "track.favorite" : "track.unfavorite"), favorite ? "\uEB51" : "\uEB52",
            () => SetFavoriteAsync(rows, favorite)));
        var add = new MenuFlyoutSubItem { Text = text("track.addToPlaylist"), Icon = new FontIcon { Glyph = "\uE710" } };
        AddPlaylistTargets(add.Items, ids);
        flyout.Items.Add(add);
        if (InUserPlaylist) flyout.Items.Add(Item(text("track.removeFromPlaylist"), "\uE738", () => RemoveFromPlaylistAsync(ids)));
        if (model.ActiveCollectionRef != "view:current-queue")
        {
            flyout.Items.Add(new MenuFlyoutSeparator());
            flyout.Items.Add(Item(text("track.deleteFromLibrary"), "\uE74D", () => DeleteFromLibraryAsync(ids)));
        }
        return flyout;
    }

    /// <summary>The library's playlists as targets, and a way to start a new one with these songs.</summary>
    private void AddPlaylistTargets(IList<MenuFlyoutItemBase> items, IReadOnlyList<string> trackIds)
    {
        var model = viewModel!;
        var libraryId = model.ActiveLibraryId;
        foreach (var playlist in model.PlaylistsForLibrary(libraryId))
        {
            var target = new MenuFlyoutItem { Text = playlist.Name };
            var playlistId = playlist.Id;
            target.Click += async (_, _) => await model.AddTracksToPlaylistAsync(playlistId, trackIds);
            items.Add(target);
        }
        if (items.Count > 0) items.Add(new MenuFlyoutSeparator());
        var create = new MenuFlyoutItem { Text = Localization.Get("nav.newPlaylist") + "…", Icon = new FontIcon { Glyph = "\uE710" } };
        create.Click += async (_, _) =>
        {
            var name = await PromptForNameAsync(Localization.Get("nav.newPlaylist"), Localization.Get("playlist.name"), string.Empty);
            if (string.IsNullOrWhiteSpace(name)) return;
            if (await model.CreatePlaylistAsync(libraryId, name) is { Length: > 0 } created)
                await model.AddTracksToPlaylistAsync(created, trackIds);
        };
        items.Add(create);
    }

    private async Task SetFavoriteAsync(IReadOnlyList<TrackQueryRow> rows, bool favorite)
    {
        foreach (var row in rows) await viewModel!.SetFavoriteAsync(row.Id, favorite);
    }

    private async Task RemoveFromPlaylistAsync(IReadOnlyList<string> trackIds)
    {
        if (viewModel?.ActiveCollectionRef is not { } collection || !InUserPlaylist || trackIds.Count == 0) return;
        if (!await ConfirmDangerAsync(Localization.Format("track.removeFromPlaylist.title", ("count", trackIds.Count.ToString())),
                Localization.Get("track.removeFromPlaylist.body"), Localization.Get("common.remove"))) return;
        await viewModel.RemoveTracksFromPlaylistAsync(collection["playlist:".Length..], trackIds);
    }

    private async Task DeleteFromLibraryAsync(IReadOnlyList<string> trackIds)
    {
        if (viewModel is null || trackIds.Count == 0 || viewModel.ActiveCollectionRef == "view:current-queue") return;
        if (!await ConfirmDangerAsync(Localization.Format("track.delete.title", ("count", trackIds.Count.ToString())),
                Localization.Get("track.delete.body"), Localization.Get("common.delete"))) return;
        await DeleteTracksKeepingPositionAsync(viewModel, trackIds);
    }

    private async Task DeleteTracksKeepingPositionAsync(MainViewModel model, IReadOnlyList<string> trackIds)
    {
        var location = model.CaptureCatalogLocation();
        var panel = Tracks.ItemsPanelRoot as ItemsStackPanel;
        var viewer = FindTrackNavigationScrollViewer(Tracks);
        var index = panel?.FirstVisibleIndex ?? -1;
        var anchor = index >= 0 && index < model.Tracks.Count ? model.Tracks[index] : null;
        var windowStart = model.TrackWindowOffset;
        var originalOffset = viewer?.VerticalOffset ?? 0;
        var absoluteIndex = windowStart + index;
        var survivor = model.FindSurvivingTrack(absoluteIndex, trackIds);
        var top = anchor is not null && viewer is not null && Tracks.ContainerFromItem(anchor) is FrameworkElement first
            ? first.TransformToVisual(viewer).TransformPoint(default).Y : 0;
        await model.DeleteTracksAsync(trackIds, Localization.Format("track.delete.done", ("count", trackIds.Count.ToString())));
        bool SameView() => IsLoaded && model == viewModel && location == model.CaptureCatalogLocation();
        if (anchor is null || viewer is null || !SameView() || model.TotalCount == 0) return;
        var found = model.FindTrackIndex(survivor ?? anchor.Id);
        var target = found >= 0 ? found : Math.Clamp(absoluteIndex, 0, model.TotalCount - 1);
        var row = await model.NavigateToTrackIndexAsync(target, CancellationToken.None);
        if (!SameView() || row is null) return;
        Tracks.UpdateLayout();
        if (found == absoluteIndex && windowStart == model.TrackWindowOffset)
            viewer.ChangeView(null, Math.Clamp(originalOffset, 0, viewer.ScrollableHeight), null, true);
        else
            Tracks.ScrollIntoView(row, ScrollIntoViewAlignment.Leading);

        // Virtualization can adjust the offset as it measures the newly realized rows.
        // Align the surviving row once that layout has reached the screen.
        if (trackNavigationJumping) return;
        await WaitForTrackNavigationLayoutAsync(CancellationToken.None);
        if (SameView() && !trackNavigationJumping && Tracks.ContainerFromItem(row) is FrameworkElement landed)
        {
            var y = landed.TransformToVisual(viewer).TransformPoint(default).Y;
            viewer.ChangeView(null, Math.Clamp(viewer.VerticalOffset + y - top, 0, viewer.ScrollableHeight), null, true);
        }
    }

    // ---- row hover actions ----

    private void TrackRowPointerEntered(object sender, PointerRoutedEventArgs args) => SetRowActionsVisible(sender, true);

    private void TrackRowPointerExited(object sender, PointerRoutedEventArgs args) => SetRowActionsVisible(sender, false);

    private void TrackRowDataContextChanged(FrameworkElement sender, DataContextChangedEventArgs args) =>
        SetRowActionsVisible(sender, false);

    private static void SetRowActionsVisible(object sender, bool visible)
    {
        if (sender is not Grid row) return;
        var opacity = visible ? 1 : 0;
        foreach (var child in row.Children)
        {
            if (child is Button button) Motion.FadeProperty(button, opacity, 150);
            else if (child is Grid cell)
                foreach (var nested in cell.Children.OfType<Button>()) Motion.FadeProperty(nested, opacity, 150);
        }
    }
}
