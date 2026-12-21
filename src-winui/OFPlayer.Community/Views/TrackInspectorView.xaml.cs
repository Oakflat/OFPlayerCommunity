using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using OFPlayer_WinUI.Models;
using OFPlayer_WinUI.ViewModels;

namespace OFPlayer_WinUI.Views;

/// <summary>
/// Track details. Shows the selected row when there is one, otherwise the playing
/// track; a badge says which. It is the side panel on wide windows and the same
/// view inside a dialog on narrower ones.
/// </summary>
public sealed partial class TrackInspectorView : UserControl
{
    private MainViewModel? viewModel;
    internal Action<TrackDetail>? OpenEmbeddedScraper { get; set; }

    /// <summary>Hosted in a dialog: the dialog closes it, so the panel's own close button goes.</summary>
    public bool Embedded
    {
        get => CloseButton.Visibility == Visibility.Collapsed;
        set { CloseButton.Visibility = value ? Visibility.Collapsed : Visibility.Visible; RootGrid.Padding = new Thickness(value ? 0 : 14); }
    }

    public TrackInspectorView()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs args)
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("TrackInspectorView.xaml.OnLoaded");
        viewModel = MainViewModel.Active;

        if (viewModel is null)
        {
            return;
        }

        viewModel.PropertyChanged += OnViewModelPropertyChanged;
        Services.Localization.LanguageChanged += Apply;
        Apply();
    }

    private void OnUnloaded(object sender, RoutedEventArgs args)
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("TrackInspectorView.xaml.OnUnloaded");
        Services.Localization.LanguageChanged -= Apply;
        if (viewModel is not null)
        {
            viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        }
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("TrackInspectorView.xaml.OnViewModelPropertyChanged");
        switch (args.PropertyName)
        {
            case nameof(MainViewModel.SelectedTrackDetail):
            case nameof(MainViewModel.HasSelectedTrack):
            case nameof(MainViewModel.CurrentTrackDetail):
            case nameof(MainViewModel.PlaybackArtwork):
            case nameof(MainViewModel.IsConnected):
            case nameof(MainViewModel.IsRemoteMode):
                Apply();
                break;
            case nameof(MainViewModel.SelectedTrackIsFavorite):
            case nameof(MainViewModel.InspectorTrackIsFavorite):
            case nameof(MainViewModel.CanFavoriteInspectorTrack):
                ApplyFavoriteState();
                break;
        }
    }

    private void Apply()
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("TrackInspectorView.xaml.Apply");
        if (viewModel is null)
        {
            return;
        }

        var text = Services.Localization.Get;
        HeaderText.Text = text("inspector.title");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(CloseButton, text("inspector.close"));
        ToolTipService.SetToolTip(CloseButton, text("inspector.close"));
        LyricsButton.Content = text("player.lyrics");
        ScrapeButton.Content = Services.Localization.GetScraper("scrape");
        var selected = viewModel.SelectedTrackDetail;
        var nowPlaying = viewModel.CurrentTrackDetail;
        var detail = selected ?? nowPlaying;
        ScrapeButton.IsEnabled = CanScrape(detail);

        if (detail is null)
        {
            ModeBadge.Visibility = Visibility.Collapsed;
            TitleText.Text = text(viewModel.IsConnected ? "inspector.empty" : "inspector.notReady");
            FavoriteIcon.Glyph = "\uEB51";
            FavoriteText.Text = text("track.favorite");
            ArtistLinks.Children.Clear();
            MetaPanel.Children.Clear();
            CoverImage.Source = null;
            FavoriteButton.IsEnabled = false;
            FavoriteButton.Opacity = 0.5;
            LyricsButton.IsEnabled = false;
            return;
        }

        ModeText.Text = text(selected is not null ? "inspector.selected" : "inspector.playing");
        ModeBadge.Visibility = Visibility.Visible;
        TitleText.Text = detail.Title;
        ArtistLinks.Children.Clear();
        var local = selected is not null
            ? !viewModel.IsRemoteMode && !selected.Id.StartsWith("peer/", StringComparison.Ordinal)
            : viewModel.CanNavigateLocalMetadata;
        foreach (var artist in detail.Artists)
            ArtistLinks.Children.Add(CatalogLinks.Link(artist, () => viewModel.NavigateToArtistAsync(artist), local));
        if (ArtistLinks.Children.Count == 0)
            ArtistLinks.Children.Add(new TextBlock { Text = text("track.unknownArtist") });
        FillMeta(detail);
        _ = ArtworkLoader.ApplyAsync(CoverImage, detail.Artwork);

        ApplyFavoriteState();
        LyricsButton.IsEnabled = viewModel.IsConnected;
    }

    private bool CanScrape(TrackDetail? detail) => viewModel is { } model &&
        (model.SelectedTrackDetail is not null
            ? !model.IsRemoteMode && !model.SelectedTrackDetail.Id.StartsWith("peer/", StringComparison.Ordinal)
            : model.CanNavigateLocalMetadata) &&
        model.CanScrapeLocalTrack(detail);

    private async void OpenScraper(object sender, RoutedEventArgs args)
    {
        if (viewModel is not { } model || (model.SelectedTrackDetail ?? model.CurrentTrackDetail) is not { } track ||
            !CanScrape(track) || XamlRoot is not { } root) return;
        if (OpenEmbeddedScraper is { } open) open(track);
        else await MetadataScraperDialog.ShowTrackAsync(root, model, track);
    }

    private void ApplyFavoriteState()
    {
        if (viewModel is null)
        {
            return;
        }

        var detail = viewModel.SelectedTrackDetail ?? viewModel.CurrentTrackDetail;
        var text = Services.Localization.Get;
        if (detail is null)
        {
            FavoriteButton.IsEnabled = false;
            FavoriteButton.Opacity = 0.5;
            FavoriteIcon.Glyph = "\uEB51";
            FavoriteText.Text = text("track.favorite");
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(FavoriteButton, text("track.favorite"));
            return;
        }

        var canFavorite = viewModel.CanFavoriteInspectorTrack;
        var isFavorite = viewModel.InspectorTrackIsFavorite;
        FavoriteButton.IsEnabled = canFavorite;
        FavoriteButton.Opacity = canFavorite ? 1.0 : 0.5;
        FavoriteIcon.Glyph = isFavorite ? "\uEB52" : "\uEB51";
        FavoriteText.Text = text(isFavorite ? "track.favorited" : "track.favorite");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(FavoriteButton, text(isFavorite ? "track.unfavorite" : "track.favorite"));
    }

    private void FillMeta(TrackDetail detail)
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("TrackInspectorView.xaml.FillMeta");
        MetaPanel.Children.Clear();
        var text = Services.Localization.Get;
        MetaPanel.Children.Add(MetaLink(text("track.album"), detail.Album, () => viewModel!.NavigateToAlbumAsync(detail.Album)));
        MetaPanel.Children.Add(MetaLine(text("track.duration"), detail.DurationText));
        MetaPanel.Children.Add(MetaLine(text("track.format"), detail.Format));
        MetaPanel.Children.Add(MetaLine(text("track.bitrate"), detail.BitrateText));
        MetaPanel.Children.Add(MetaLine(text("track.sampleRate"), detail.SampleRateText));
        MetaPanel.Children.Add(MetaLine(text("track.bitDepth"), detail.BitDepthText));
        MetaPanel.Children.Add(MetaLine(text("track.file"), detail.FileName));
        if (!string.IsNullOrWhiteSpace(detail.AlbumArtist)) MetaPanel.Children.Add(MetaLink(text("track.albumArtist"), detail.AlbumArtist, () => viewModel!.NavigateToArtistAsync(detail.AlbumArtist)));
        if (!string.IsNullOrWhiteSpace(detail.Genre)) MetaPanel.Children.Add(MetaLine(text("track.genre"), detail.Genre));
        if (!string.IsNullOrWhiteSpace(detail.Date)) MetaPanel.Children.Add(MetaLine(text("track.date"), detail.Date));
        if (!string.IsNullOrWhiteSpace(detail.Track)) MetaPanel.Children.Add(MetaLine(text("track.number"), detail.Track));
        if (detail.Channels > 0) MetaPanel.Children.Add(MetaLine(text("track.channels"), detail.Channels.ToString(Services.Localization.Culture)));
    }

    private Grid MetaLink(string label, string value, Func<Task> navigate)
    {
        var row = MetaLine(label, value);
        if (!CatalogNames.IsKnown(value)) return row;
        row.Children.RemoveAt(1);
        var link = CatalogLinks.Link(value, navigate, viewModel is { } model && (model.SelectedTrackDetail is not null
            ? !model.IsRemoteMode && !model.SelectedTrackDetail.Id.StartsWith("peer/", StringComparison.Ordinal)
            : model.CanNavigateLocalMetadata));
        Grid.SetColumn(link, 1);
        row.Children.Add(link);
        return row;
    }

    private static Grid MetaLine(string label, string? value)
    {
        var row = new Grid { ColumnSpacing = 12 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(72) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.Children.Add(WindowTheme.Brush(new TextBlock { Text = label, FontSize = 12 }, "Foreground", "TextFillColorSecondaryBrush"));
        var text = new TextBlock { Text = string.IsNullOrWhiteSpace(value) ? "—" : value, FontSize = 12, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
        Grid.SetColumn(text, 1);
        row.Children.Add(text);
        return row;
    }

    private void CloseInspector(object sender, RoutedEventArgs args)
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.BeginOperation("TrackInspectorView.xaml.CloseInspector");
        viewModel?.CloseInspector();
    }

    private async void ToggleFavorite(object sender, RoutedEventArgs args)
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.BeginOperation("TrackInspectorView.xaml.ToggleFavorite");
        if (viewModel is not null)
        {
            await viewModel.ToggleInspectorFavoriteAsync();
        }
    }

    private async void OpenLyrics(object sender, RoutedEventArgs args)
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.BeginOperation("TrackInspectorView.xaml.OpenLyrics");
        if (viewModel is not null && !viewModel.IsLyricsVisible)
        {
            await viewModel.ToggleLyricsAsync();
        }
    }
}
