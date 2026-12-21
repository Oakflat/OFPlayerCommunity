using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using OFPlayer.WinUI.Core.Stats;
using OFPlayer_WinUI.Models;
using OFPlayer_WinUI.Services;
using Windows.UI;

namespace OFPlayer_WinUI.Views;

/// <summary>
/// Listening history with scoped requests, daily activity and artwork rankings.
/// Late requests are ignored when the range changes or the dialog closes.
/// </summary>
public sealed partial class ListeningStatsDialog : ContentDialog
{
    private const double MinimumScrollerWidth = 280;
    private int HeatmapDays = 120;
    private Func<int, Task<ListeningStatsData?>>? loader;
    private int revision;
    private bool closed;
    private bool hasLoadedOnce;

    public void Initialize(Func<int, Task<ListeningStatsData?>> load) => loader = load;

    private async void RangeChanged(object sender, SelectionChangedEventArgs args)
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.BeginOperation("ListeningStatsDialog.xaml.RangeChanged");
        if (Range.SelectedItem is ComboBoxItem item && int.TryParse(item.Tag?.ToString(), out var days))
            HeatmapDays = days;
        if (loader is not null) await ReloadAsync();
    }

    private async void RefreshClicked(object sender, RoutedEventArgs args)
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.BeginOperation("ListeningStatsDialog.xaml.RefreshClicked");
        await ReloadAsync();
    }

    private async Task ReloadAsync()
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("ListeningStatsDialog.xaml.ReloadAsync");
        if (loader is null || closed) return;
        var request = ++revision;
        BusyIndicator.Visibility = Visibility.Visible;
        Results.Visibility = hasLoadedOnce ? Visibility.Visible : Visibility.Collapsed;
        Results.Opacity = hasLoadedOnce ? 0.65 : 1.0;
        if (!hasLoadedOnce) Notice.IsOpen = false;
        try
        {
            var data = await loader(HeatmapDays);
            if (!closed && request == revision) LoadFrom(data);
        }
        catch (Exception)
        {
            if (!closed && request == revision) ShowEmpty(Localization.Get("stats.loadFailed"));
        }
        finally
        {
            if (!closed && request == revision)
            {
                BusyIndicator.Visibility = Visibility.Collapsed;
                Results.Opacity = 1.0;
            }
        }
    }

    private async void OnArtworkLoaded(object sender, RoutedEventArgs args)
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("ListeningStatsDialog.xaml.OnArtworkLoaded");
        if (sender is Image image && image.DataContext is StatsRowItem row)
            await ArtworkLoader.ApplyAsync(image, row.Artwork);
    }

    public ListeningStatsDialog()
    {
        InitializeComponent();
        ApplyStrings();
        Opened += async (_, _) =>
        {
            Scroller.Width = Math.Max(MinimumScrollerWidth, Math.Min(760, XamlRoot.Size.Width - 100));
            Scroller.MaxHeight = Math.Max(180, XamlRoot.Size.Height - 210);
            await ReloadAsync();
        };
        Closed += (_, _) => { closed = true; revision++; };
    }

    private void ApplyStrings()
    {
        Title = Localization.Get("stats.title");
        CloseButtonText = Localization.Get("stats.done");
        SubtitleLabel.Text = Localization.Get("stats.subtitle");
        TotalLabel.Text = Localization.Get("stats.total");
        PlaysLabel.Text = Localization.Get("stats.plays");
        ActiveLabel.Text = Localization.Get("stats.active");
        StreakLabel.Text = Localization.Get("stats.streak");
        CalendarLabel.Text = Localization.Get("stats.calendar");
        TopTracksTab.Header = Localization.Get("stats.topTracks");
        TopAlbumsTab.Header = Localization.Get("stats.topAlbums");
        TopArtistsTab.Header = Localization.GetCommunity("stats.topArtists");
        RefreshButton.Content = Localization.Get("stats.refresh");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(Range, Localization.Get("stats.range"));
        foreach (var item in Range.Items.OfType<ComboBoxItem>())
            item.Content = item.Tag?.ToString() == "365" ? Localization.Get("stats.range.year")
                : Localization.Format("stats.range.days", ("count", item.Tag?.ToString() ?? ""));
    }

    public void LoadFrom(ListeningStatsData? data)
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("ListeningStatsDialog.xaml.LoadFrom");
        if (data is null)
        {
            ShowEmpty(Localization.Get("stats.unavailable"));
            return;
        }

        hasLoadedOnce = true;
        Results.Visibility = Visibility.Visible;
        Results.Opacity = 1.0;
        Notice.IsOpen = data.Summary.PlayCount == 0;
        Notice.Severity = InfoBarSeverity.Informational;
        Notice.Message = Localization.Get("stats.empty");
        var summary = data.Summary;
        StatTotal.Text = ListeningDurationFormatter.Format(summary.TotalSeconds);
        StatPlays.Text = summary.PlayCount.ToString("N0", Localization.Culture);
        StatActive.Text = summary.ActiveDays.ToString("N0", Localization.Culture);
        StatStreak.Text = summary.LongestStreakDays > 0
            ? Localization.Format("stats.days", ("count", summary.LongestStreakDays.ToString("N0", Localization.Culture))) : "—";
        var collection = Localization.Format("stats.collection", ("tracks", summary.TrackCount.ToString("N0", Localization.Culture)),
            ("albums", summary.AlbumCount.ToString("N0", Localization.Culture)));
        PeakLine.Text = summary.PeakDay is { Length: > 0 }
            ? Localization.Format("stats.peak", ("date", DisplayDate(summary.PeakDay)), ("duration", ListeningDurationFormatter.Format(summary.PeakDaySeconds))) + " · " + collection
            : collection;

        BuildHeatmap(data.Daily);
        BuildTopTracks(data.TopTracks);
        BuildAlbumGroups(data.AlbumGroups);
        BuildTopArtists(data.TopArtists);
    }

    private void ShowEmpty(string message)
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("ListeningStatsDialog.xaml.ShowEmpty");
        Notice.Message = message;
        Notice.Severity = InfoBarSeverity.Warning;
        Notice.IsOpen = true;
        Results.Visibility = Visibility.Collapsed;
    }

    private void BuildHeatmap(IReadOnlyList<ListeningStatsDay> daily)
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("ListeningStatsDialog.xaml.BuildHeatmap");
        HeatmapHost.Children.Clear();
        HeatmapHost.ColumnDefinitions.Clear();
        HeatmapHost.RowDefinitions.Clear();

        var byDate = new Dictionary<DateOnly, double>();
        foreach (var day in daily)
        {
            if (ListeningCalendar.TryParseDate(day.Date, out var date)) byDate[date] = day.Seconds;
        }

        var last = DateOnly.FromDateTime(DateTime.Today);
        var start = last.AddDays(-(HeatmapDays - 1));
        var leading = ((int)start.DayOfWeek + 6) % 7; // Monday = 0
        var totalCells = leading + HeatmapDays;
        var weeks = (int)Math.Ceiling(totalCells / 7.0);
        var maxSeconds = byDate.Where(day => day.Key >= start && day.Key <= last)
            .Select(day => day.Value).DefaultIfEmpty(0).Max();
        var scrollerWidth = double.IsNaN(Scroller.Width) ? MinimumScrollerWidth : Scroller.Width;
        var viewportWidth = CalendarScroller.ActualWidth > 0
            ? CalendarScroller.ActualWidth : Math.Max(0, scrollerWidth - 64);
        CalendarRange.Text = Localization.Format("stats.calendar.intensity", ("start", start.ToString("d", Localization.Culture)), ("end", last.ToString("d", Localization.Culture)));

        if (HeatmapDays <= 30)
        {
            CalendarRange.Text = Localization.Format("stats.calendar.daily", ("start", start.ToString("d", Localization.Culture)), ("end", last.ToString("d", Localization.Culture)));
            for (var dayIndex = 0; dayIndex < HeatmapDays; dayIndex++)
            {
                var date = start.AddDays(dayIndex);
                var seconds = byDate.GetValueOrDefault(date);
                HeatmapHost.ColumnDefinitions.Add(new ColumnDefinition());
                var column = new Grid
                {
                    Height = 128,
                };
                column.RowDefinitions.Add(new RowDefinition { Height = new GridLength(100) });
                column.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                var bar = new Border
                {
                    Height = maxSeconds > 0 ? Math.Max(2, seconds / maxSeconds * 96) : 2,
                    VerticalAlignment = VerticalAlignment.Bottom,
                    Margin = new Thickness(2, 0, 2, 0),
                    CornerRadius = new CornerRadius(3),
                    Background = LevelBrush(seconds, maxSeconds),
                };
                var description = date.ToString("d", Localization.Culture) + " · " + ListeningDurationFormatter.Format(seconds);
                ToolTipService.SetToolTip(column, description);
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(column, description);
                column.Children.Add(bar);
                if (HeatmapDays == 7 || dayIndex % 5 == 0 || dayIndex == HeatmapDays - 1)
                {
                    var label = new TextBlock { Text = date.Day.ToString(), FontSize = 10, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 6, 0, 0) };
                    Grid.SetRow(label, 1);
                    column.Children.Add(label);
                }
                Grid.SetColumn(column, dayIndex);
                HeatmapHost.Children.Add(column);
            }
            SizeCalendar(viewportWidth);
            return;
        }

        for (var column = 0; column < weeks; column++)
        {
            HeatmapHost.ColumnDefinitions.Add(new ColumnDefinition());
        }

        for (var row = 0; row < 7; row++)
        {
            HeatmapHost.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        }

        for (var index = leading; index < totalCells; index++)
        {
            var date = start.AddDays(index - leading);
            var seconds = byDate.GetValueOrDefault(date);

            var cell = new Border
            {
                Margin = new Thickness(1),
                CornerRadius = new CornerRadius(2),
                Background = LevelBrush(seconds, maxSeconds),
            };
            ToolTipService.SetToolTip(cell, date.ToString("d", Localization.Culture) + " · " +
                (seconds > 0 ? ListeningDurationFormatter.Format(seconds) : Localization.Get("stats.noHistory")));

            Grid.SetColumn(cell, index / 7);
            Grid.SetRow(cell, index % 7);
            HeatmapHost.Children.Add(cell);
        }
        SizeCalendar(viewportWidth);
    }

    private void CalendarSizeChanged(object sender, SizeChangedEventArgs args) => SizeCalendar(args.NewSize.Width);

    private void SizeCalendar(double viewportWidth)
    {
        if (viewportWidth <= 0 || HeatmapHost.ColumnDefinitions.Count == 0) return;
        var weekly = HeatmapHost.RowDefinitions.Count > 0;
        var scale = XamlRoot?.RasterizationScale is > 0 and var s ? s : 1.0;
        var width = ListeningCalendar.ColumnWidth(viewportWidth, HeatmapHost.ColumnDefinitions.Count,
            weekly, scale);
        HeatmapHost.Width = width * HeatmapHost.ColumnDefinitions.Count;
        if (weekly)
            foreach (var cell in HeatmapHost.Children.OfType<Border>()) cell.Width = cell.Height = Math.Max(0, width - 2);
    }

    private void BuildTopTracks(IReadOnlyList<ListeningStatsTrackRow> tracks)
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("ListeningStatsDialog.xaml.BuildTopTracks");
        var rows = tracks
            .Take(10)
            .Select((track, index) => new StatsRowItem(
                (index + 1).ToString(),
                track.Title,
                string.IsNullOrWhiteSpace(track.Artist) ? "—" : track.Artist,
                FormatRank(track.PlayCount, track.ListenSeconds), track.Artwork))
            .ToList();

        TopTracksList.ItemsSource = rows;
        TopTracksList.Visibility = rows.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void BuildAlbumGroups(IReadOnlyList<ListeningStatsAlbumRow> albums)
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("ListeningStatsDialog.xaml.BuildAlbumGroups");
        var rows = albums
            .Take(6)
            .Select((album, index) => new StatsRowItem(
                (index + 1).ToString(),
                album.Album,
                string.IsNullOrWhiteSpace(album.AlbumArtist) ? "—" : album.AlbumArtist,
                FormatRank(album.PlayCount, album.ListenSeconds), album.Artwork))
            .ToList();

        AlbumGroupsList.ItemsSource = rows;
        AlbumGroupsList.Visibility = rows.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void BuildTopArtists(IReadOnlyList<ListeningStatsArtistRow> artists)
    {
        var rows = artists.Select((artist, index) => new StatsRowItem(
            (index + 1).ToString(),
            artist.Artist,
            Localization.FormatCommunity("stats.artistTracks", ("count", artist.TrackCount.ToString("N0", Localization.Culture))),
            FormatRank(artist.PlayCount, artist.ListenSeconds), artist.Artwork, IsArtist: true)).ToList();

        TopArtistsList.ItemsSource = rows;
        TopArtistsList.Visibility = rows.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private static Brush LevelBrush(double seconds, double maxSeconds)
    {
        var level = 0;

        if (seconds > 0 && maxSeconds > 0)
        {
            var ratio = seconds / maxSeconds;
            level = ratio switch
            {
                < 0.25 => 1,
                < 0.5 => 2,
                < 0.75 => 3,
                _ => 4,
            };
        }

        var accent = (Color)Application.Current.Resources["SystemAccentColor"];
        return new SolidColorBrush(level == 0 ? Color.FromArgb(28, 128, 128, 128)
            : Color.FromArgb((byte)(60 + level * 48), accent.R, accent.G, accent.B));
    }

    private static string DisplayDate(string date) => ListeningCalendar.TryParseDate(date, out var parsed)
        ? parsed.ToString("d", Localization.Culture) : date;

    private static string FormatRank(int playCount, double seconds) => Localization.Format("stats.rank",
        ("count", playCount.ToString("N0", Localization.Culture)), ("duration", ListeningDurationFormatter.Format(seconds)));
}

/// <summary>Row model for the listening rankings (reflection-bound).</summary>
public sealed record StatsRowItem(string Rank, string Title, string Subtitle, string TimesText, string Artwork, bool IsArtist = false)
{
    public CornerRadius ArtworkCornerRadius => new(IsArtist ? 22 : 6);
    public string ArtworkGlyph => IsArtist ? "\uE77B" : "\uE8D6";
}
