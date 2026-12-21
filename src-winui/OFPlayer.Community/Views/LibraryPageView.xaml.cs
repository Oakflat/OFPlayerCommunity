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

/// <summary>
/// The library page. Its header names the collection and carries the two page
/// actions (play it, add music to it); the toolbar finds and arranges; selecting
/// several songs turns the toolbar into that selection's command bar. Lyrics of the
/// playing track take the list's place when asked for from the playback bar.
/// The shell (MainWindow) only hosts and navigates; page logic lives here.
/// </summary>
public sealed partial class LibraryPageView : UserControl
{
    private static readonly string[] AudioFileExtensions =
    {
        ".mp3", ".mp2", ".mp1", ".mpa", ".wav", ".wave", ".flac", ".ogg", ".oga",
        ".m4a", ".m4b", ".m4r", ".mp4", ".aac", ".adts", ".aif", ".aiff", ".aifc", ".caf", ".mka",
        ".dsf", ".dff",
    };

    private MainViewModel? viewModel;
    private bool applyQueued;
    /// <summary>R4-4: guards the remote library selector against re-entrant SelectionChanged.</summary>
    private bool suppressRemoteLibraryChange;

    protected override Windows.Foundation.Size MeasureOverride(Windows.Foundation.Size availableSize)
    {
        using var perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("layout.catalog.measure");
        return base.MeasureOverride(availableSize);
    }

    protected override Windows.Foundation.Size ArrangeOverride(Windows.Foundation.Size finalSize)
    {
        using var perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("layout.catalog.arrange");
        return base.ArrangeOverride(finalSize);
    }

    public LibraryPageView()
    {
        InitializeComponent();
        Tracks.ContainerContentChanging += OnTrackContainerChanging;
        LyricsList.ContainerContentChanging += OnLyricContainerChanging;
        Tracks.AddHandler(UIElement.KeyDownEvent, new KeyEventHandler(TracksKeyDown), true);
        Tracks.AddHandler(UIElement.PointerWheelChangedEvent, new PointerEventHandler(TrackNavigationUserScroll), true);
        Tracks.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(TrackNavigationUserScroll), true);
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs args)
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("LibraryPageView.xaml.OnLoaded");
        viewModel = MainViewModel.Active;

        if (viewModel is null)
        {
            return;
        }

        viewModel.PropertyChanged += OnViewModelPropertyChanged;
        viewModel.MissingFileRequested += MissingFileRequested;
        viewModel.NavigationChanged += Apply;
        InitializeArtistProfiles(viewModel);
        viewModel.ScrapedTrackSelectionReady += RestoreScrapedTrackSelection;
        Localization.LanguageChanged += OnLanguageChanged;
        SyncSearchFromModel();
        QueuePlayingSelection();
        ApplyStrings();
        Tracks.ItemsSource = viewModel.Tracks;
        GroupsList.ItemsSource = viewModel.Groups;
        LyricsList.ItemsSource = viewModel.LyricsLines;
        viewModel.ActiveLyricsChanged += OnActiveLyricsChanged;
        viewModel.Tracks.CollectionChanged += OnTracksCollectionChanged;
        viewModel.Groups.CollectionChanged += OnGroupsCollectionChanged;
        // Apply selects the current collection's restored sort option.
        RemoteList.ItemsSource = viewModel.RemoteTrackItems;
        FitSelectorToOptions(SortSelector);
        FitSelectorToOptions(FormatSelector);
        InitializeTrackNavigation();
        InitializeScrollMemory();
        Apply();
    }

    private void OnUnloaded(object sender, RoutedEventArgs args)
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("LibraryPageView.xaml.OnUnloaded");
        viewModel?.CancelTrackReorder();
        trackReorderContext = null;
        DisposeArtistProfiles();
        DisposeScrollMemory();
        DisposeTrackNavigation();
        lyricFollow?.Stop();
        Localization.LanguageChanged -= OnLanguageChanged;
        if (viewModel is not null)
        {
            viewModel.PropertyChanged -= OnViewModelPropertyChanged;
            viewModel.MissingFileRequested -= MissingFileRequested;
            viewModel.NavigationChanged -= Apply;
            viewModel.ScrapedTrackSelectionReady -= RestoreScrapedTrackSelection;
            viewModel.ActiveLyricsChanged -= OnActiveLyricsChanged;
            viewModel.Tracks.CollectionChanged -= OnTracksCollectionChanged;
            viewModel.Groups.CollectionChanged -= OnGroupsCollectionChanged;
        }
    }

    private void RestoreScrapedTrackSelection(TrackQueryRow row)
    {
        if (!IsLoaded || Visibility != Visibility.Visible || Tracks.Visibility != Visibility.Visible) return;
        if (ReferenceEquals(Tracks.SelectedItem, row)) UpdateTrackSelection();
        else Tracks.SelectedItem = row;
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("LibraryPageView.xaml.OnViewModelPropertyChanged");
        switch (args.PropertyName)
        {
            case nameof(MainViewModel.SearchText):
                SyncSearchFromModel();
                QueueApply();
                break;
            case nameof(MainViewModel.Playback):
                // Progress frames arrive here too; only a different song moves the "go to playing" button.
                if (viewModel?.Playback.ActiveTrackId != lastSelectionPlaybackId) QueuePlayingSelection();
                if (viewModel?.Playback.ActiveTrackId != locatePlayingId) RefreshLocateTarget();
                break;
            case nameof(MainViewModel.AvailableFormats):
                RebuildFormatSelector();
                // Whether the filter is offered at all depends on how many formats there are.
                QueueApply();
                break;
            case nameof(MainViewModel.TypeFilter):
            case nameof(MainViewModel.SortOption):
            case nameof(MainViewModel.ArtistSortOption):
            case nameof(MainViewModel.IsSavingTrackOrder):
            case nameof(MainViewModel.IsEditingQueue):
            case nameof(MainViewModel.CanEditLocalQueue):
            case nameof(MainViewModel.PageTitle):
            case nameof(MainViewModel.TotalCount):
            case nameof(MainViewModel.LoadedCount):
            case nameof(MainViewModel.SelectedCount):
            case nameof(MainViewModel.QueueTrackCount):
            case nameof(MainViewModel.IsMultiSelect):
            case nameof(MainViewModel.IsLyricsVisible):
            case nameof(MainViewModel.LyricsStatusText):
            case nameof(MainViewModel.LyricsMetaText):
            case nameof(MainViewModel.LyricsOffsetMs):
            case nameof(MainViewModel.IsLyricsOffsetDirty):
            case nameof(MainViewModel.IsLyricsOffsetBusy):
            case nameof(MainViewModel.CanWriteLyricsOffsetToFile):
            case nameof(MainViewModel.ShowTrackFormatColumn):
            case nameof(MainViewModel.IsGroupListVisible):
            case nameof(MainViewModel.IsAlbumYearView):
            case nameof(MainViewModel.AlbumYearFilterAvailable):
            case nameof(MainViewModel.AlbumYearFilterState):
            case nameof(MainViewModel.AlbumYearOptions):
            case nameof(MainViewModel.SelectedAlbumYear):
            case nameof(MainViewModel.AlbumYearTotalCount):
            case nameof(MainViewModel.AlbumSortAvailable):
            case nameof(MainViewModel.AlbumSortOption):
            case nameof(MainViewModel.AlbumSortDefaultLoaded):
            case nameof(MainViewModel.AlbumSortDefaultWritable):
            case nameof(MainViewModel.AlbumSortDefaultBusy):
            case nameof(MainViewModel.AlbumSortDefaultUnconfirmed):
            case nameof(MainViewModel.CanSaveAlbumSortDefault):
            case nameof(MainViewModel.CanRefreshAlbumSortDefault):
            case nameof(MainViewModel.ActiveLibraryId):
            case nameof(MainViewModel.IsInsideGroup):
            case nameof(MainViewModel.IsLoadingPage):
            case nameof(MainViewModel.HasMore):
            case nameof(MainViewModel.IsImporting):
            case nameof(MainViewModel.ImportPercent):
            case nameof(MainViewModel.ImportStatusText):
            case nameof(MainViewModel.IsConnected):

            case nameof(MainViewModel.CanImport):
            case nameof(MainViewModel.IsRemoteMode):
            case nameof(MainViewModel.IsRemoteBusy):
            case nameof(MainViewModel.ActiveRemoteName):
            case nameof(MainViewModel.RemoteStatusText):
            case nameof(MainViewModel.CanLoadMoreRemote):
            case nameof(MainViewModel.IsRemoteTruncated):
            case nameof(MainViewModel.HasMultipleRemoteLibraries):
            case nameof(MainViewModel.RemoteLibraries):
            case nameof(MainViewModel.SelectedRemoteLibrary):
            case nameof(MainViewModel.TrackNavigationIdentity):
            case nameof(MainViewModel.TrackWindowOffset):
            case nameof(MainViewModel.CurrentTrackDetail):
            case nameof(MainViewModel.CanEditPlaybackLyrics):
                QueueApply();
                break;
        }
    }

    private void OnLanguageChanged()
    {
        if (!IsLoaded) return;
        ApplyStrings();
        RebuildFormatSelector();
        Apply();
    }

    /// <summary>Every fixed string on this page; re-read when the language changes.</summary>
    private void ApplyStrings()
    {
        ApplyArtistScraperStrings();
        var text = Localization.Get;
        ApplyAlbumYearStrings();
        PlayAllLabel.Text = text("library.playAll");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(PlayAllButton, text("library.playAll"));
        ImportLabelText.Text = text("library.import");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(ImportButton, text("library.import"));
        ImportFilesButton.Text = text("library.menu.importFiles");
        ImportFolderButton.Text = text("library.menu.importFolder");
        ImportPlaylistButton.Text = text("library.menu.importPlaylist");
        CancelImportButton.Content = text("library.import.cancel");
        Search.PlaceholderText = text("library.search");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(Search, text("library.search"));
        foreach (var item in SortSelector.Items.OfType<ComboBoxItem>())
            item.Content = text("library.sort." + (item.Tag as string));
        foreach (var item in ArtistSortSelector.Items.OfType<ComboBoxItem>())
            item.Content = text("library.artistSort." + (item.Tag as string));
        SetTip(ArtistSortSelector, text("library.sort"));
        FitSelectorToOptions(ArtistSortSelector);
        artistSortNaturalMinWidth = ArtistSortSelector.MinWidth;
        SyncArtistSortWidth();
        var artistSortIndex = ArtistSortSelector.SelectedIndex;
        if (artistSortIndex >= 0) { ArtistSortSelector.SelectedIndex = -1; ArtistSortSelector.SelectedIndex = artistSortIndex; }
        // A ComboBox keeps showing the old text of its selected item; reselecting re-reads it.
        // (Selecting the same option again is a no-op for the view model.)
        var sortIndex = SortSelector.SelectedIndex;
        if (sortIndex >= 0) { SortSelector.SelectedIndex = -1; SortSelector.SelectedIndex = sortIndex; }
        SetTip(SortSelector, text("library.sort"));
        SetTip(FormatSelector, text("library.format"));
        FormatSelector.PlaceholderText = text("library.format.all");
        SelectLabel.Text = text("library.select");
        // The accessible name matches the visible label; the tip says a little more.
        ToolTipService.SetToolTip(SelectButton, text("library.select.tip"));
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(SelectButton, text("library.select"));
        SetTip(MoreButton, text("common.more"));
        SetTip(LocateButton, text("library.locatePlaying"));
        TrackNavigationMenuItem.Text = text("player.navRail.aria");
        ColumnTitle.Text = RemoteColumnTitle.Text = text("track.title");
        ColumnAlbum.Text = text("track.album");
        ColumnDuration.Text = RemoteColumnDuration.Text = text("track.duration");
        ColumnFormat.Text = RemoteColumnFormat.Text = text("track.format");
        RemoteColumnSize.Text = text("track.size");
        SelectionPlayButton.Label = text("library.selection.play");
        SelectionPlayNextButton.Label = text("queue.next");
        SelectionQueueAppendButton.Label = text("queue.append");
        SelectionQueueRemoveButton.Label = text("queue.remove");
        SelectionAddButton.Label = text("track.addToPlaylist");
        SelectionFavoriteButton.Label = text("track.favorite");
        SetTip(ArtistAlbumsPrevButton, text("library.albums.previous"));
        SetTip(ArtistAlbumsNextButton, text("library.albums.next"));
        RemoveFromPlaylistBarButton.Label = text("track.removeFromPlaylist");
        SelectionDeleteButton.Label = text("track.deleteFromLibrary");
        SelectAllButton.Label = text("library.selection.all");
        SelectionDoneButton.Label = text("common.done");
        RefreshRemoteButton.Content = text("common.refresh");
        CloseRemoteButton.Content = text("network.back");
        RemoteLibraryLabel.Text = text("network.folder");
        RemoteLibrarySelector.PlaceholderText = text("network.folder.default");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(RemoteLibrarySelector, text("network.folder"));
        LoadMoreRemoteButton.Content = text("common.loadMore");
        LoadMoreButton.Content = text("common.loadMore");
        CloseLyricsLabel.Text = text("lyrics.back");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(CloseLyricsButton, text("lyrics.back"));
        LyricsFileButton.Content = text("lyrics.file");
        BindLyricsButton.Text = text("lyrics.file.bind");
        ClearLyricsButton.Text = text("lyrics.file.clear");
        ReparseLyricsButton.Text = text("lyrics.file.reload");
        FitSelectorToOptions(SortSelector);
    }

    private static void SetTip(Control control, string label)
    {
        ToolTipService.SetToolTip(control, label);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(control, label);
    }

    private void QueueApply()
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("LibraryPageView.xaml.QueueApply");
        if (applyQueued) return;
        applyQueued = DispatcherQueue.TryEnqueue(() =>
        {
            applyQueued = false;
            if (!IsLoaded) return;
            Apply();
        });
    }

    // ---- import ----

    private async void ImportFiles(object sender, RoutedEventArgs args)
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.BeginOperation("LibraryPageView.xaml.ImportFiles");
        if (viewModel?.CanImport != true)
        {
            return;
        }

        var paths = await PickAudioFilesAsync();
        if (paths is null)
        {
            return;
        }

        await viewModel.StartImportFilesAsync(paths);
    }

    private async void ImportFolder(object sender, RoutedEventArgs args)
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.BeginOperation("LibraryPageView.xaml.ImportFolder");
        if (viewModel?.CanImport != true)
        {
            return;
        }

        var directory = await PickFolderAsync();
        if (directory is null)
        {
            return;
        }

        await viewModel.StartImportDirectoryAsync(directory);
    }

    private async void ImportPlaylist(object sender, RoutedEventArgs args)
    {
        if (viewModel is not null) await PlaylistImportUI.RunAsync(viewModel, XamlRoot);
    }

    private async void CancelImport(object sender, RoutedEventArgs args)
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.BeginOperation("LibraryPageView.xaml.CancelImport");
        if (viewModel is not null)
        {
            await viewModel.CancelImportAsync();
        }
    }

    // ---- pickers and dialogs (page-scoped) ----

    private async Task<IReadOnlyList<string>?> PickAudioFilesAsync()
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("LibraryPageView.xaml.PickAudioFilesAsync");
        try
        {
            var picker = new FileOpenPicker
            {
                SuggestedStartLocation = PickerLocationId.MusicLibrary,
                ViewMode = PickerViewMode.List,
            };
            InitializePicker(picker);

            foreach (var extension in AudioFileExtensions)
            {
                picker.FileTypeFilter.Add(extension);
            }

            using var pickerWindow = new FilePickerWindowScope(PickerHost.MainWindowHandle);
            var files = await picker.PickMultipleFilesAsync();
            return files.Count == 0 ? null : files.Select(file => file.Path).ToList();
        }
        catch (Exception error)
        {
            PreviewLog.Write($"file picker failed: {error.GetType().Name}: {error.Message}");
            return null;
        }
    }

    private async Task<string?> PickFolderAsync()
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("LibraryPageView.xaml.PickFolderAsync");
        try
        {
            var picker = new FolderPicker { SuggestedStartLocation = PickerLocationId.MusicLibrary };
            InitializePicker(picker);
            picker.FileTypeFilter.Add("*");

            var folder = await picker.PickSingleFolderAsync();
            return folder?.Path;
        }
        catch (Exception error)
        {
            PreviewLog.Write($"folder picker failed: {error.GetType().Name}: {error.Message}");
            return null;
        }
    }

    private async Task<string?> PickLyricsFileAsync()
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("LibraryPageView.xaml.PickLyricsFileAsync");
        try
        {
            var picker = new FileOpenPicker
            {
                SuggestedStartLocation = PickerLocationId.MusicLibrary,
                ViewMode = PickerViewMode.List,
            };
            InitializePicker(picker);
            picker.FileTypeFilter.Add(".lrc");
            picker.FileTypeFilter.Add(".ttml");
            picker.FileTypeFilter.Add(".txt");

            var file = await picker.PickSingleFileAsync();
            return file?.Path;
        }
        catch (Exception error)
        {
            PreviewLog.Write($"lyrics picker failed: {error.GetType().Name}: {error.Message}");
            return null;
        }
    }

    private static void InitializePicker(object picker)
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("LibraryPageView.xaml.InitializePicker");
        var handle = PickerHost.MainWindowHandle;

        if (handle != IntPtr.Zero)
        {
            WinRT.Interop.InitializeWithWindow.Initialize(picker, handle);
        }
    }

    private async Task<string?> PromptForNameAsync(string title, string placeholder, string initial)
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("LibraryPageView.xaml.PromptForNameAsync");
        if (XamlRoot is null)
        {
            return null;
        }

        var input = new TextBox
        {
            Text = initial,
            PlaceholderText = placeholder,
            SelectionStart = initial.Length,
        };
        input.MinWidth = 320;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(input, placeholder);
        var dialog = new ContentDialog
        {
            Title = title,
            Content = input,
            PrimaryButtonText = Localization.Get("common.create"),
            CloseButtonText = Localization.Get("common.cancel"),
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = XamlRoot,
        };

        try { return await dialog.ShowAsync() == ContentDialogResult.Primary ? input.Text.Trim() : null; }
        catch (Exception error)
        {
            PreviewLog.Write($"name prompt deferred: {error.GetType().Name}: {error.Message}");
            return null;
        }
    }

    private async Task<bool> ConfirmDangerAsync(string title, string message, string primaryText)
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("LibraryPageView.xaml.ConfirmDangerAsync");
        if (XamlRoot is null)
        {
            return false;
        }

        var dialog = new ContentDialog
        {
            Title = title,
            Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, MaxWidth = 420 },
            PrimaryButtonText = primaryText,
            CloseButtonText = Localization.Get("common.cancel"),
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = XamlRoot,
        };

        try { return await dialog.ShowAsync() == ContentDialogResult.Primary; }
        catch (Exception error)
        {
            PreviewLog.Write($"confirmation deferred: {error.GetType().Name}: {error.Message}");
            return false;
        }
    }
}
