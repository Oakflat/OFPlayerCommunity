using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using OFPlayer.WinUI.Core.Scraper;
using OFPlayer_WinUI.Models;
using OFPlayer_WinUI.Services;
using OFPlayer_WinUI.ViewModels;

namespace OFPlayer_WinUI.Views;

public sealed partial class MetadataScraperDialog : ContentDialog
{
    private enum Mode { Artist, Track, Album, Lyrics }

    private readonly MainViewModel model;
    private readonly Mode mode;
    private readonly string? artistKey;
    private readonly string artistName;
    private readonly TrackDetail? track;
    private readonly CancellationTokenSource lifetime = new();
    private IReadOnlyDictionary<string, ScraperProviderDescriptor> providers =
        new Dictionary<string, ScraperProviderDescriptor>();
    private bool initialized;
    private bool available;
    private bool searching;
    private bool applying;
    private XamlRoot? observedRoot;
    private long outcomeScrollableToken;
    private double? outcomeScrollTarget;

    private MetadataScraperDialog(MainViewModel model, Mode mode, string artist, string? title = null,
        string? album = null, string? artistKey = null, TrackDetail? track = null)
    {
        this.model = model;
        this.mode = mode;
        this.artistKey = artistKey;
        artistName = artist;
        this.track = track;
        InitializeComponent();

        var text = Localization.GetScraper;
        Title = text(mode switch
        {
            Mode.Artist => "artistTitle",
            Mode.Track => "trackTitle",
            Mode.Album => "albumTitle",
            _ => "lyricsTitle",
        });
        CloseButtonText = text("close");
        PrimaryButtonText = mode == Mode.Album ? "" : text(mode == Mode.Lyrics ? "saveLyrics" : "apply");
        SearchButton.Content = text("search");
        ArtistBox.Header = text("artist");
        ArtistBox.Text = CatalogNames.IsKnown(artist) ? artist : "";
        TitleBox.Header = text("title");
        TitleBox.Text = title ?? "";
        AlbumBox.Header = text("album");
        AlbumBox.Text = CatalogNames.IsKnown(album) ? album! : "";
        TitleBox.Visibility = mode is Mode.Track or Mode.Lyrics ? Visibility.Visible : Visibility.Collapsed;
        AlbumBox.Visibility = mode == Mode.Artist ? Visibility.Collapsed : Visibility.Visible;
        Grid.SetColumn(AlbumBox, mode == Mode.Album ? 1 : 2);
        if (mode == Mode.Artist) Grid.SetColumnSpan(ArtistBox, 3);
        if (mode == Mode.Album) Grid.SetColumnSpan(AlbumBox, 2);
        TrackOptions.Visibility = mode == Mode.Track ? Visibility.Visible : Visibility.Collapsed;
        UpdateCover.Content = text("updateCover");
        WriteTags.Content = text("writeTags");
        ReplaceLyrics.Content = text("replaceLyrics");
        AutomationProperties.SetName(Candidates, text("search"));
        var scrollLeft = text("scrollLeft");
        var scrollRight = text("scrollRight");
        ToolTipService.SetToolTip(OutcomePrevButton, scrollLeft);
        AutomationProperties.SetName(OutcomePrevButton, scrollLeft);
        ToolTipService.SetToolTip(OutcomeNextButton, scrollRight);
        AutomationProperties.SetName(OutcomeNextButton, scrollRight);
        outcomeScrollableToken = OutcomeScroller.RegisterPropertyChangedCallback(
            ScrollViewer.ScrollableWidthProperty, (_, _) => UpdateOutcomeScrollButtons());
        initialized = true;
        UpdateControls();
    }

    internal static Task ShowArtistAsync(XamlRoot root, MainViewModel model, string key, string artist) =>
        new MetadataScraperDialog(model, Mode.Artist, artist, artistKey: key).ShowOnAsync(root);

    internal static Task ShowTrackAsync(XamlRoot root, MainViewModel model, TrackDetail track) =>
        new MetadataScraperDialog(model, Mode.Track, ArtistOf(track), track.Title, track.Album, track: track).ShowOnAsync(root);

    internal static Task ShowAlbumAsync(XamlRoot root, MainViewModel model, string artist, string album) =>
        new MetadataScraperDialog(model, Mode.Album, artist, album: album).ShowOnAsync(root);

    internal static Task ShowLyricsAsync(XamlRoot root, MainViewModel model, TrackDetail track) =>
        new MetadataScraperDialog(model, Mode.Lyrics, ArtistOf(track), track.Title, track.Album, track: track).ShowOnAsync(root);

    private static string ArtistOf(TrackDetail track) => track.Artists.FirstOrDefault(CatalogNames.IsKnown) ?? track.Artist;

    private async Task ShowOnAsync(XamlRoot root)
    {
        XamlRoot = root;
        observedRoot = root;
        root.Changed += OnRootChanged;
        SyncDialogWidth(root);
        try { await ShowAsync(); }
        catch (InvalidOperationException) { lifetime.Cancel(); }
        finally
        {
            DetachObservers();
            lifetime.Dispose();
        }
    }

    private void OnRootChanged(XamlRoot sender, XamlRootChangedEventArgs args) => SyncDialogWidth(sender);

    private void SyncDialogWidth(XamlRoot root)
    {
        DialogBody.Width = Math.Clamp(root.Size.Width - 112, 240, 680);
        UpdateOutcomeScrollButtons();
    }

    private void DetachObservers()
    {
        if (observedRoot is not null)
        {
            observedRoot.Changed -= OnRootChanged;
            observedRoot = null;
        }
        if (outcomeScrollableToken != 0)
        {
            OutcomeScroller.UnregisterPropertyChangedCallback(ScrollViewer.ScrollableWidthProperty, outcomeScrollableToken);
            outcomeScrollableToken = 0;
        }
    }

    private async void OnOpened(ContentDialog sender, ContentDialogOpenedEventArgs args)
    {
        var cancel = lifetime.Token;
        searching = true;
        UpdateControls();
        try
        {
            var config = await model.GetScraperConfigAsync(cancel, refresh: true);
            if (cancel.IsCancellationRequested) return;
            if (!config.Enabled)
            {
                SetMessage("enableFirst", InfoBarSeverity.Informational);
                return;
            }
            providers = (await model.ListScraperProvidersAsync(cancel)).ToDictionary(provider => provider.Id);
            if (!cancel.IsCancellationRequested) available = true;
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
        catch (Exception) { if (!cancel.IsCancellationRequested) SetMessage("unavailable"); }
        finally
        {
            searching = false;
            if (!cancel.IsCancellationRequested) UpdateControls();
        }
        if (!cancel.IsCancellationRequested && available && QueryIsValid) await SearchAsync(forceRefresh: false);
    }

    private void OnClosing(ContentDialog sender, ContentDialogClosingEventArgs args) => args.Cancel = applying;
    private void OnClosed(ContentDialog sender, ContentDialogClosedEventArgs args)
    {
        DetachObservers();
        lifetime.Cancel();
    }

    private bool QueryIsValid => !string.IsNullOrWhiteSpace(ArtistBox.Text) && (mode switch
    {
        Mode.Artist => true,
        Mode.Album => !string.IsNullOrWhiteSpace(AlbumBox.Text),
        _ => !string.IsNullOrWhiteSpace(TitleBox.Text),
    });

    private void OnQueryChanged(object sender, TextChangedEventArgs args)
    {
        if (!initialized || searching || applying) return;
        ClearResults();
        if (available) SetMessage(null);
        UpdateControls();
    }

    private async void OnSearch(object sender, RoutedEventArgs args) => await SearchAsync(forceRefresh: true);

    private async Task SearchAsync(bool forceRefresh)
    {
        if (searching || applying || !available || !QueryIsValid) return;
        var cancel = lifetime.Token;
        var artist = ArtistBox.Text.Trim();
        var title = TitleBox.Text.Trim();
        var album = AlbumBox.Text.Trim();
        // Duration is a match hint only while the query still describes the original track.
        ulong? durationMs = track is { DurationSeconds: > 0 and < 86_400 } detail &&
            title == detail.Title && artist == ArtistOf(detail) ? (ulong)Math.Round(detail.DurationSeconds * 1000) : null;
        searching = true;
        SetMessage(null);
        ClearResults();
        UpdateControls();
        try
        {
            switch (mode)
            {
                case Mode.Artist:
                    var fetch = await model.FetchArtistAsync(artistKey!, artist, forceRefresh, cancel);
                    if (!cancel.IsCancellationRequested) ShowBundle(fetch.Bundle);
                    break;
                case Mode.Track:
                    var tracks = await model.SearchScraperTrackAsync(artist, title, album, durationMs, forceRefresh, cancel);
                    if (!cancel.IsCancellationRequested) ShowBundle(tracks);
                    break;
                case Mode.Album:
                    var albums = await model.SearchScraperAlbumAsync(artist, album, forceRefresh, cancel);
                    if (!cancel.IsCancellationRequested) ShowBundle(albums);
                    break;
                case Mode.Lyrics:
                    var lyrics = await model.SearchScraperLyricsAsync(artist, title, album, durationMs, forceRefresh, cancel);
                    if (!cancel.IsCancellationRequested) ShowBundle(lyrics);
                    break;
            }
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
        catch (Exception) { if (!cancel.IsCancellationRequested) SetMessage("searchFailed"); }
        finally
        {
            searching = false;
            if (!cancel.IsCancellationRequested) UpdateControls();
        }
    }

    private void ShowBundle<T>(ScrapeBundle<T> bundle) where T : ScraperCandidate
    {
        var options = new List<ScraperCandidateOption>();
        if (bundle.Merged is { } merged) options.Add(new(merged, true, providers));
        options.AddRange(bundle.Candidates.Select(candidate => new ScraperCandidateOption(candidate, false, providers)));
        Candidates.ItemsSource = options;
        CandidatesFrame.Visibility = options.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        Candidates.SelectedItem = options.FirstOrDefault();
        foreach (var outcome in bundle.Outcomes)
        {
            var badge = ScraperCandidateOption.OutcomeLabel(outcome, providers);
            OutcomeBadges.Children.Add(WindowTheme.Brushes(new Border
            {
                Padding = new Thickness(9, 4, 9, 4),
                CornerRadius = new CornerRadius(6),
                BorderThickness = new Thickness(1),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock { Text = badge, FontSize = 12 },
            }, ("Background", "CardBackgroundFillColorSecondaryBrush"), ("BorderBrush", "CardStrokeColorDefaultBrush")));
        }
        OutcomeStrip.Visibility = bundle.Outcomes.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        outcomeScrollTarget = null;
        OutcomeScroller.ChangeView(0, null, null, true);
        UpdateOutcomeScrollButtons();
        DispatcherQueue?.TryEnqueue(UpdateOutcomeScrollButtons);
        if (options.Count == 0) SetMessage("noResults", InfoBarSeverity.Informational);
    }

    private void ClearResults()
    {
        Candidates.ItemsSource = null;
        CandidatesFrame.Visibility = Visibility.Collapsed;
        LyricsPreviewFrame.Visibility = Visibility.Collapsed;
        OutcomeBadges.Children.Clear();
        OutcomeStrip.Visibility = Visibility.Collapsed;
        outcomeScrollTarget = null;
        OutcomeScroller.ChangeView(0, null, null, true);
        UpdateOutcomeScrollButtons();
        ReplaceLyrics.IsChecked = false;
    }

    private void OnOutcomePrevious(object sender, RoutedEventArgs args) => MoveOutcomeStrip(-1);
    private void OnOutcomeNext(object sender, RoutedEventArgs args) => MoveOutcomeStrip(1);
    private void OnOutcomeViewChanged(object? sender, ScrollViewerViewChangedEventArgs args)
    {
        if (!args.IsIntermediate) outcomeScrollTarget = null;
        UpdateOutcomeScrollButtons();
    }
    private void OnOutcomeSizeChanged(object sender, SizeChangedEventArgs args) => UpdateOutcomeScrollButtons();

    private void MoveOutcomeStrip(int direction)
    {
        var anchor = outcomeScrollTarget ?? OutcomeScroller.HorizontalOffset;
        var step = Math.Max(180, OutcomeScroller.ViewportWidth * 0.65);
        var target = Math.Clamp(anchor + direction * step, 0, OutcomeScroller.ScrollableWidth);
        outcomeScrollTarget = target;
        OutcomeScroller.ChangeView(target, null, null, false);
    }

    private void UpdateOutcomeScrollButtons()
    {
        var visible = OutcomeStrip.Visibility == Visibility.Visible;
        var overflow = visible && (OutcomeStrip.ActualWidth > 0
            ? OutcomeBadges.ActualWidth > OutcomeStrip.ActualWidth + 1
            : OutcomeScroller.ScrollableWidth > 1);
        OutcomePrevButton.Visibility = OutcomeNextButton.Visibility = overflow ? Visibility.Visible : Visibility.Collapsed;
        if (!overflow && OutcomeScroller.HorizontalOffset > 0)
            OutcomeScroller.ChangeView(0, null, null, true);
        OutcomePrevButton.IsEnabled = overflow && OutcomeScroller.HorizontalOffset > 1;
        OutcomeNextButton.IsEnabled = overflow && OutcomeScroller.HorizontalOffset < OutcomeScroller.ScrollableWidth - 1;
    }

    private void OnCandidateChanged(object sender, SelectionChangedEventArgs args)
    {
        if (!initialized) return;
        var lyrics = (Candidates.SelectedItem as ScraperCandidateOption)?.Candidate as LyricsCandidate;
        LyricsText.Text = lyrics?.Preview ?? "";
        LyricsPreviewFrame.Visibility = LyricsText.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        ReplaceLyrics.Visibility = lyrics is { Instrumental: false } && track is not null &&
            File.Exists(Path.ChangeExtension(track.FilePath, ".lrc")) ? Visibility.Visible : Visibility.Collapsed;
        UpdateControls();
    }

    private void OnOptionChanged(object sender, RoutedEventArgs args)
    {
        if (initialized) UpdateControls();
    }

    private void UpdateControls()
    {
        var busy = searching || applying;
        SearchProgress.IsActive = busy;
        SearchProgress.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        SearchButton.IsEnabled = available && !busy && QueryIsValid;
        ArtistBox.IsEnabled = TitleBox.IsEnabled = AlbumBox.IsEnabled = Candidates.IsEnabled =
            UpdateCover.IsEnabled = WriteTags.IsEnabled = ReplaceLyrics.IsEnabled = !busy;
        IsPrimaryButtonEnabled = !busy && CanApply(Candidates.SelectedItem as ScraperCandidateOption);
    }

    private bool CanApply(ScraperCandidateOption? option)
    {
        if (option is null || option.PreviewOnly) return false;
        return option.Candidate switch
        {
            ArtistCandidate => artistKey is not null,
            TrackCandidate candidate => model.CanScrapeLocalTrack(track) &&
                (!string.IsNullOrWhiteSpace(candidate.Title) || !string.IsNullOrWhiteSpace(candidate.Artist) ||
                 !string.IsNullOrWhiteSpace(candidate.Album) || !string.IsNullOrWhiteSpace(candidate.AlbumArtist) ||
                 !string.IsNullOrWhiteSpace(candidate.Isrc) || candidate.TrackNumber > 0 || candidate.DiscNumber > 0 ||
                 candidate.Year > 0 || candidate.Genres.Count > 0 ||
                 !string.IsNullOrWhiteSpace(candidate.CoverUrl) && (UpdateCover.IsChecked == true || WriteTags.IsChecked == true)),
            LyricsCandidate candidate => model.CanScrapeLocalTrack(track) && model.CanEditPlaybackLyrics &&
                model.CanNavigateLocalMetadata && model.Playback.ActiveTrackId == track?.Id &&
                !candidate.Instrumental && !string.IsNullOrWhiteSpace(candidate.Preview) &&
                (ReplaceLyrics.Visibility == Visibility.Collapsed || ReplaceLyrics.IsChecked == true),
            _ => false,
        };
    }

    private async void OnApply(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        var option = Candidates.SelectedItem as ScraperCandidateOption;
        if (searching || applying || !CanApply(option))
        {
            args.Cancel = true;
            return;
        }

        var deferral = args.GetDeferral();
        applying = true;
        UpdateControls();
        SetMessage(null);
        try
        {
            switch (option!.Candidate)
            {
                case ArtistCandidate artist:
                    await model.ApplyArtistProfileAsync(artistKey!, artistName, artist);
                    break;
                case TrackCandidate metadata:
                    await model.ApplyTrackMetadataAsync(track!.Id, metadata, UpdateCover.IsChecked == true, WriteTags.IsChecked == true);
                    break;
                case LyricsCandidate lyrics:
                    await model.SaveTrackLyricsAsync(track!.Id, lyrics);
                    break;
            }
        }
        catch (Exception)
        {
            args.Cancel = true;
            SetMessage("operationFailed");
        }
        finally
        {
            applying = false;
            UpdateControls();
            deferral.Complete();
        }
    }

    private void SetMessage(string? key, InfoBarSeverity severity = InfoBarSeverity.Error)
    {
        Message.Severity = severity;
        Message.Message = key is null ? "" : Localization.GetScraper(key);
        Message.Visibility = key is not null ? Visibility.Visible : Visibility.Collapsed;
        Message.IsOpen = key is not null;
    }
}
