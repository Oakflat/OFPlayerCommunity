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
    // ---- state mapping ----

    private void Apply()
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("LibraryPageView.xaml.Apply");
        if (viewModel is null)
        {
            return;
        }

        var groupListVisible = viewModel.IsGroupListVisible;
        ImportPlaylistButton.IsEnabled = viewModel.CanImport;
        var showArtistAlbums = viewModel.IsArtistDetail && !viewModel.IsLyricsVisible && viewModel.Groups.Count > 0;
        ArtistAlbumsSection.Visibility = showArtistAlbums ? Visibility.Visible : Visibility.Collapsed;
        ArtistAlbumsLabel.Text = Localization.Get("nav.albums");
        var artistAlbumsSource = showArtistAlbums ? viewModel.Groups : null;
        if (!ReferenceEquals(ArtistAlbumsList.ItemsSource, artistAlbumsSource))
            ArtistAlbumsList.ItemsSource = artistAlbumsSource;
        ArtistSortSelector.Visibility = viewModel.IsArtistList ? Visibility.Visible : Visibility.Collapsed;
        ArtistSortSelector.SelectedIndex = viewModel.ArtistSortOption == "track-count" ? 1 : 0;
        var remoteMode = viewModel.IsRemoteMode;
        // Controls that act on a list of songs are absent where there is none (albums, artists, a
        // network library), not left on screen disabled. A format filter only appears when it can
        // narrow something, or while one is on and has to be switched off.
        var songTools = !groupListVisible && !remoteMode;
        SortSelector.Visibility = songTools && !viewModel.IsArtistList ? Visibility.Visible : Visibility.Collapsed;
        FormatSelector.Visibility = songTools && (viewModel.AvailableFormats.Count > 1 || viewModel.TypeFilter.Length > 0)
            ? Visibility.Visible : Visibility.Collapsed;
        SelectButton.Visibility = songTools ? Visibility.Visible : Visibility.Collapsed;
        var lyricsVisible = viewModel.IsLyricsVisible && !groupListVisible && !remoteMode;
        var selecting = viewModel.IsMultiSelect && !lyricsVisible && !groupListVisible && !remoteMode;
        PlayAllButton.IsEnabled = viewModel.IsConnected && !groupListVisible && !remoteMode && viewModel.TotalCount > 0;
        ImportButton.Visibility = lyricsVisible ? Visibility.Collapsed : Visibility.Visible;
        PlayAllButton.Visibility = lyricsVisible || viewModel.IsAlbumYearView ? Visibility.Collapsed : Visibility.Visible;
        RemotePanel.Visibility = remoteMode ? Visibility.Visible : Visibility.Collapsed;
        RemoteTitle.Visibility = Visibility.Collapsed;
        RemoteStatus.Text = viewModel.RemoteStatusText;
        RefreshRemoteButton.IsEnabled = remoteMode && !viewModel.IsRemoteBusy;

        // R4-4: library selector. Shown only when the provider actually exposes more
        // than one library, so single-library WebDAV roots do not get a dead control.
        RemoteLibraryRow.Visibility = remoteMode && viewModel.HasMultipleRemoteLibraries
            ? Visibility.Visible
            : Visibility.Collapsed;
        SyncRemoteLibrarySelector(viewModel);

        // R4-4: "load more" is only offered while the host reports truncation and the
        // request cap is not yet reached; otherwise say why it is unavailable.
        LoadMoreRemoteButton.Visibility = remoteMode && viewModel.CanLoadMoreRemote
            ? Visibility.Visible
            : Visibility.Collapsed;
        LoadMoreRemoteButton.IsEnabled = remoteMode && !viewModel.IsRemoteBusy;

        var showNotice = remoteMode && viewModel.IsRemoteTruncated && !viewModel.CanLoadMoreRemote;
        RemoteTruncationNotice.Text = showNotice ? Localization.Get("network.truncated") : string.Empty;
        RemoteTruncationNotice.Visibility = showNotice ? Visibility.Visible : Visibility.Collapsed;
        GroupsList.Visibility = groupListVisible && !remoteMode ? Visibility.Visible : Visibility.Collapsed;
        ApplyArtistSurfaces(viewModel);
        Tracks.Visibility = groupListVisible || lyricsVisible || remoteMode ? Visibility.Collapsed : Visibility.Visible;
        TrackListHeader.Visibility = !groupListVisible && !lyricsVisible && !remoteMode ? Visibility.Visible : Visibility.Collapsed;
        var enteringLyrics = lyricsVisible && LyricsPanel.Visibility != Visibility.Visible;
        LyricsPanel.Visibility = lyricsVisible ? Visibility.Visible : Visibility.Collapsed;
        if (enteringLyrics) CenterLyricsOnEntry();
        BackToGroupsButton.Visibility = viewModel.CanGoBackGroup && !lyricsVisible ? Visibility.Visible : Visibility.Collapsed;
        BackToGroupsLabel.Text = viewModel.GroupBackLabel;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(BackToGroupsButton, viewModel.GroupBackLabel);
        SortSelector.IsEnabled = !groupListVisible && !remoteMode;
        FormatSelector.IsEnabled = !groupListVisible && !remoteMode;
        Search.IsEnabled = viewModel.IsConnected && !remoteMode;

        SelectButton.IsEnabled = viewModel.IsConnected && !groupListVisible && !remoteMode && viewModel.TotalCount > 0;
        // The toolbar belongs to the list. Lyrics hide it; selecting replaces it with the selection's commands.
        var toolbarShown = !lyricsVisible && !selecting;
        Search.Visibility = toolbarShown && !remoteMode ? Visibility.Visible : Visibility.Collapsed;
        ToolbarActions.Visibility = toolbarShown && (songTools || viewModel.IsArtistList) ? Visibility.Visible : Visibility.Collapsed;
        SyncArtistSortWidth();
        // With lyrics open the page is about the playing track, so the header names it.
        PageTitle.Text = lyricsVisible ? viewModel.PlaybackTitle : remoteMode ? viewModel.ActiveRemoteName : viewModel.PageTitle;
        ColumnTrackNumber.Visibility = Visibility.Visible;
        var numberDigits = Math.Max(1, viewModel.TotalCount).ToString(System.Globalization.CultureInfo.InvariantCulture).Length;
        if (numberDigits != trackNumberDigits)
        {
            trackNumberDigits = numberDigits;
            trackNumberColumnWidth = TrackNumberColumnWidth(numberDigits);
            QueueTrackColumnLayout();
        }
        var total = viewModel.TotalCount.ToString("N0", OFPlayer_WinUI.Services.Localization.Culture);
        CountLabel.Text = lyricsVisible ? viewModel.PlaybackArtist
            : remoteMode ? Localization.Get("source.network")
            : !viewModel.IsConnected ? string.Empty
            : Localization.Format(!groupListVisible ? "library.count.songs"
                : viewModel.ActiveCollectionRef == "view:artists" && !viewModel.CanGoBackGroup ? "library.count.artists" : "library.count.albums",
                ("count", total));
        LoadMoreButton.IsEnabled = !groupListVisible && viewModel.HasMore && !viewModel.IsLoadingPage;
        LoadMoreButton.Visibility = !remoteMode && !groupListVisible && !lyricsVisible && viewModel.HasMore
            && viewModel.LoadedCount <= 24 ? Visibility.Visible : Visibility.Collapsed;
        PageProgress.IsActive = viewModel.IsLoadingPage && !lyricsVisible;
        PageProgress.Visibility = PageProgress.IsActive ? Visibility.Visible : Visibility.Collapsed;

        var canImport = viewModel.CanImport;
        ImportFilesButton.IsEnabled = canImport;
        ImportFolderButton.IsEnabled = canImport;
        ImportButton.IsEnabled = canImport;
        ImportPanel.Visibility = viewModel.IsImporting ? Visibility.Visible : Visibility.Collapsed;
        ImportProgress.Value = viewModel.ImportPercent;
        ImportLabel.Text = viewModel.ImportStatusText;
        LyricsStatus.Text = viewModel.LyricsStatusText;
        LyricsFileButton.IsEnabled = viewModel.CanEditPlaybackLyrics;
        SearchOnlineLyricsButton.IsEnabled = CanSearchOnlineLyrics(viewModel);
        ApplyLyricsOffsetStrip();
        ApplyFormatColumnPreference();
        // What the lyric file itself declares (title, artist, language, offset).
        LyricsMeta.Text = viewModel.LyricsMetaText;
        LyricsMeta.Visibility = string.IsNullOrWhiteSpace(viewModel.LyricsMetaText)
            ? Visibility.Collapsed
            : Visibility.Visible;
        // Leaving the list (lyrics, albums, a network library) ends a selection in progress.
        if (viewModel.IsMultiSelect && !selecting) EndSelection();

        // Alignment: drag reorder inside playlists (old front-end canReorderTracks).
        var canReorder = viewModel.CanReorderTracks && !lyricsVisible && !remoteMode;
        Tracks.CanDragItems = canReorder;
        Tracks.CanReorderItems = canReorder;
        Tracks.AllowDrop = canReorder;
        Tracks.IsHitTestVisible = !viewModel.IsSavingTrackOrder;
        SortSelector.IsEnabled = !groupListVisible && !remoteMode && !viewModel.IsSavingTrackOrder && viewModel.ActiveCollectionRef != "view:current-queue";

        // D3: reflect the persisted sort option in the selector.
        foreach (var sortItem in SortSelector.Items.OfType<ComboBoxItem>())
        {
            if (sortItem.Tag is string sortTag && sortTag == viewModel.SortOption)
            {
                if (!ReferenceEquals(SortSelector.SelectedItem, sortItem))
                {
                    SortSelector.SelectedItem = sortItem;
                }

                break;
            }
        }

        RemoveFromPlaylistBarButton.Visibility = InUserPlaylist ? Visibility.Visible : Visibility.Collapsed;
        var queueView = viewModel.ActiveCollectionRef == "view:current-queue";
        SelectionDeleteButton.Visibility = queueView ? Visibility.Collapsed : Visibility.Visible;
        SelectionQueueRemoveButton.Visibility = queueView ? Visibility.Visible : Visibility.Collapsed;
        var canEditQueue = viewModel.CanEditQueueTracks(SelectedRows().Select(row => row.Id));
        SelectionPlayNextButton.IsEnabled = SelectionQueueAppendButton.IsEnabled = SelectionQueueRemoveButton.IsEnabled = canEditQueue;
        var queueHint = Localization.Get(viewModel.CanEditLocalQueue ? "queue.currentKept" : "queue.localOnly");
        ToolTipService.SetToolTip(SelectionQueueRemoveButton, queueHint);

        SelectionBar.Visibility = selecting ? Visibility.Visible : Visibility.Collapsed;
        ApplyAlbumYears();
        ApplyToolbarLayout();
        // A row with nothing in it takes no room (albums, a network library).
        LibraryToolbar.Visibility = Search.Visibility == Visibility.Visible || ToolbarActions.Visibility == Visibility.Visible
            || AlbumYearPanel.Visibility == Visibility.Visible || selecting || viewModel.IsImporting ? Visibility.Visible : Visibility.Collapsed;
        var anySelected = viewModel.SelectedCount > 0;
        SelectionPlayButton.IsEnabled = SelectionAddButton.IsEnabled = SelectionFavoriteButton.IsEnabled =
            RemoveFromPlaylistBarButton.IsEnabled = SelectionDeleteButton.IsEnabled = anySelected;
        SelectionCountText.Text = anySelected
            ? Localization.Format("library.selection.count", ("count", viewModel.SelectedCount.ToString("N0", OFPlayer_WinUI.Services.Localization.Culture)))
            : Localization.Get("library.selection.none");
        CatalogFooter.Visibility = LoadMoreButton.Visibility;

        ApplyEmptyState(groupListVisible);
        RefreshTrackNavigation();
        RefreshLocateTarget();

        var panelKey = remoteMode ? "remote" : groupListVisible ? "groups" : lyricsVisible ? "lyrics" : "tracks";
        RefreshScrollMemory(viewModel);
        ApplyCollectionMotion(viewModel, panelKey);
    }

    private readonly record struct CollectionMotionScope(string Library, string? Collection, string? Group, int Depth);
    private readonly record struct CollectionMotionSection(CollectionMotionScope Scope, string Panel, int Order);

    private Func<string?, int>? collectionMotionOrder;
    private CollectionMotionSection? collectionMotionSection;
    private CollectionMotionScope? realizedTrackScope;
    private int pendingRowDirection;

    internal void AttachCollectionMotion(Func<string?, int> order)
    {
        collectionMotionOrder = order;
        RegisterPropertyChangedCallback(VisibilityProperty, (_, _) =>
        {
            pendingRowDirection = 0;
            RegionMotion.CancelListEntrance(Tracks);
            RegionMotion.CancelListEntrance(GroupsList);
        });
    }

    private static CollectionMotionScope MotionScope(MainViewModel model)
    {
        if (!model.IsInsideGroup) return new(model.ActiveLibraryId, model.ActiveCollectionRef, null, 0);
        var location = model.CaptureCatalogLocation();
        var depth = location.Kind == "album" && location.Artist is not null ? 2 : 1;
        return new(model.ActiveLibraryId, model.ActiveCollectionRef, location.Key, depth);
    }

    private void ApplyCollectionMotion(MainViewModel model, string panel)
    {
        var scope = MotionScope(model);
        var previous = collectionMotionSection;
        var order = previous is { } last && last.Scope.Library == scope.Library && last.Scope.Collection == scope.Collection
            ? last.Order : collectionMotionOrder?.Invoke(scope.Collection) ?? 0;
        var next = new CollectionMotionSection(scope, panel, order);
        collectionMotionSection = next;
        var canAnimate = IsLoaded && Visibility == Visibility.Visible && IsHitTestVisible && Motion.Enabled;

        if (previous is { } prior && prior != next)
        {
            RegionMotion.CancelListEntrance(Tracks);
            RegionMotion.CancelListEntrance(GroupsList);
            pendingRowDirection = 0;
            if (!canAnimate) return;

            var drill = scope.Library == prior.Scope.Library &&
                (scope.Depth != prior.Scope.Depth || scope.Group != prior.Scope.Group);
            var direction = drill
                ? pendingDrillDirection != 0 ? pendingDrillDirection : scope.Depth >= prior.Scope.Depth ? 1 : -1
                : order >= prior.Order ? 1 : -1;
            RegionMotion.RollTitle(PageTitle, direction);
            RegionMotion.RollTitle(CountLabel, direction, distance: 10);
            if (drill) RegionMotion.AnimateDrill(TrackViewport, direction > 0);
            else if (panel is "remote" or "lyrics" || prior.Panel is "remote" or "lyrics")
                RegionMotion.Reveal(TrackViewport, new(Y: 10 * direction, Opacity: 0.78f), 190);

            if (panel == "tracks" || (panel == "groups" && !drill)) pendingRowDirection = direction;
        }

        if (!canAnimate || pendingRowDirection == 0) return;
        if (panel == "tracks" && realizedTrackScope == scope && Tracks.Items.Count > 0)
        {
            RegionMotion.CascadeVisibleRows(Tracks, pendingRowDirection);
            pendingRowDirection = 0;
        }
        else if (panel == "groups" && GroupsList.Items.Count > 0)
        {
            RegionMotion.UnfoldVisibleTiles(GroupsList);
            pendingRowDirection = 0;
        }
    }

    private void ApplyEmptyState(bool groupListVisible)
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("LibraryPageView.xaml.ApplyEmptyState");
        if (viewModel is null)
        {
            return;
        }

        var connected = viewModel.IsConnected;
        var searching = !string.IsNullOrWhiteSpace(viewModel.SearchText);

        if (viewModel.IsRemoteMode)
        {
            EmptyStatePanel.Visibility = Visibility.Collapsed;
            return;
        }

        if (viewModel.IsLyricsVisible)
        {
            EmptyStatePanel.Visibility = Visibility.Collapsed;
        }
        else if (!connected)
        {
            // The status bar above carries the retry; this only explains the empty page.
            ShowEmptyState("\uE783", Localization.Get("library.empty.notReady"), Localization.Get("library.empty.notReady.hint"), null);
        }
        else if (viewModel.TotalCount == 0 && searching)
        {
            ShowEmptyState("\uE721", Localization.Get("library.empty.search"),
                Localization.Format("library.empty.search.hint", ("query", viewModel.SearchText)), Localization.Get("library.empty.search.clear"));
        }
        else if (viewModel.TotalCount == 0 && !groupListVisible && !viewModel.IsImporting)
        {
            // Only the library itself offers importing; an empty playlist or smart list just says so.
            var collection = viewModel.ActiveCollectionRef ?? string.Empty;
            if (InUserPlaylist) ShowEmptyState("\uE8D6", Localization.Get("library.empty.playlist"), Localization.Get("library.empty.playlist.hint"), null);
            else if (collection.StartsWith("view:", StringComparison.Ordinal)) ShowEmptyState("\uE8D6", Localization.Get("library.empty.view"), string.Empty, null);
            else ShowEmptyState("\uE8A5", Localization.Get("library.empty.library"), Localization.Get("library.empty.library.hint"), Localization.Get("library.menu.importFiles"));
        }
        else
        {
            EmptyStatePanel.Visibility = Visibility.Collapsed;
        }
    }

    private void ShowEmptyState(string glyph, string title, string hint, string? actionText)
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("LibraryPageView.xaml.ShowEmptyState");
        EmptyIcon.Glyph = glyph;
        EmptyTitle.Text = title;
        EmptyHint.Text = hint;
        EmptyHint.Visibility = hint.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        EmptyActionButton.Content = actionText;
        EmptyActionButton.Visibility = actionText is null ? Visibility.Collapsed : Visibility.Visible;
        EmptyStatePanel.Visibility = Visibility.Visible;
    }

    /// <summary>A playlist the user made (the library's own "all songs" list is not one).</summary>
    private bool InUserPlaylist => viewModel?.ActiveCollectionRef is { } collection
        && collection.StartsWith("playlist:", StringComparison.Ordinal)
        && viewModel.PlaylistsForLibrary(viewModel.ActiveLibraryId).Any(playlist => playlist.Id == collection["playlist:".Length..]);

    private async void EmptyStateAction(object sender, RoutedEventArgs args)
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.BeginOperation("LibraryPageView.xaml.EmptyStateAction");
        if (viewModel is null)
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(viewModel.SearchText))
        {
            Search.Text = string.Empty;
            viewModel.SetSearchText(string.Empty);
            return;
        }

        ImportFiles(this, new RoutedEventArgs());
    }
}
