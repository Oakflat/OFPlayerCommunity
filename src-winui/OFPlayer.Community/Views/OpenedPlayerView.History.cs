using System.Collections.ObjectModel;
using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Imaging;
using OFPlayer_WinUI.Services;
using Windows.Storage;
using Windows.Storage.FileProperties;
using Windows.Storage.Pickers;

namespace OFPlayer_WinUI.Views;

internal sealed record OpenedHistoryRow(
    OpenedFile File,
    string DisplayTitle,
    string Path,
    string ExtensionBadge,
    string MetaLine,
    string ProgressSummary,
    double ProgressRatio,
    string Glyph,
    string RemoveLabel,
    string NowPlayingLabel,
    bool IsCurrent)
{
    public Visibility ExtensionVisibility => string.IsNullOrEmpty(ExtensionBadge) ? Visibility.Collapsed : Visibility.Visible;
    public Visibility ProgressVisibility => ProgressRatio > 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility CurrentBadgeVisibility => IsCurrent ? Visibility.Visible : Visibility.Collapsed;
    public string AccessibleName => string.IsNullOrEmpty(ProgressSummary) ? DisplayTitle : $"{DisplayTitle}, {ProgressSummary}";
}

public sealed partial class OpenedPlayerView
{
    private readonly ObservableCollection<OpenedHistoryRow> historyRows = [];
    private readonly ObservableCollection<OpenedHistoryRow> drawerRows = [];
    private OpenedFile? continueEntry;
    private int continueThumbnailRevision;

    private void Refresh()
    {
        if (!initialized || Files is null) return;
        try
        {
            history ??= new OpenedFileHistory();
            historyDirty = false;
            var total = history.Count;
            var hasHistory = total > 0;

            var emptyChanged = (EmptyView.Visibility == Visibility.Visible) != !hasHistory;
            if (emptyChanged)
            {
                if (hasHistory)
                {
                    EmptyView.Visibility = Visibility.Collapsed;
                    Motion.Show(HistoryView, offsetY: 6, durationMs: Motion.FastMs);
                }
                else
                {
                    HistoryView.Visibility = Visibility.Collapsed;
                    EmptyView.Visibility = Visibility.Visible;
                    RegionMotion.Reveal(EmptyView, new(Y: 8, Opacity: 0), Motion.NormalMs);
                }
            }
            else
            {
                EmptyView.Visibility = hasHistory ? Visibility.Collapsed : Visibility.Visible;
                HistoryView.Visibility = hasHistory ? Visibility.Visible : Visibility.Collapsed;
            }

            OpenButton.Visibility = hasHistory ? Visibility.Visible : Visibility.Collapsed;
            CountLabel.Visibility = hasHistory ? Visibility.Visible : Visibility.Collapsed;
            var countText = Localization.Format("opened.count", ("count", total.ToString(Localization.Culture)));
            if (CountLabel.Text != countText) CountLabel.Text = countText;
            ClearButton.IsEnabled = hasHistory;

            UpdateContinueCard(history.Latest());
            RefreshHistoryListOnly();
            if (DrawerHost.Visibility == Visibility.Visible) RefreshDrawerList();
        }
        catch (Exception ex) { ShowActiveNotice(ex.Message, InfoBarSeverity.Error); }
    }

    private void RefreshHistoryListOnly()
    {
        if (history is null) return;
        var next = history.Search(SearchBox.Text, mediaFilter).Select(CreateRow).ToArray();
        SyncRows(historyRows, next);
        NoMatchText.Visibility = history.Count > 0 && next.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void RefreshDrawerList()
    {
        if (history is null) return;
        var next = history.Search(DrawerSearchBox.Text).Select(CreateRow).ToArray();
        SyncRows(drawerRows, next);
        DrawerEmptyText.Visibility = next.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private static void SyncRows(ObservableCollection<OpenedHistoryRow> target, IReadOnlyList<OpenedHistoryRow> next)
    {
        var min = Math.Min(target.Count, next.Count);
        for (var i = 0; i < min; i++)
        {
            if (target[i] != next[i]) target[i] = next[i];
        }
        while (target.Count > next.Count) target.RemoveAt(target.Count - 1);
        for (var i = target.Count; i < next.Count; i++) target.Add(next[i]);
    }

    private OpenedHistoryRow CreateRow(OpenedFile item)
    {
        var isCurrent = current is not null && item.Path.Equals(current.Path, StringComparison.OrdinalIgnoreCase);
        var when = FormatRelativeDate(item.Opened);
        var meta = string.IsNullOrEmpty(item.FolderName) ? when : $"{item.FolderName} · {when}";
        return new OpenedHistoryRow(
            item,
            item.DisplayTitle,
            item.Path,
            item.ExtensionBadge,
            meta,
            item.ProgressSummary,
            item.ProgressRatio,
            item.MediaGlyph,
            item.RemoveLabel,
            Localization.Get("opened.nowPlaying"),
            isCurrent);
    }

    private static string FormatRelativeDate(DateTimeOffset opened)
    {
        var local = opened.ToLocalTime();
        var today = DateTimeOffset.Now.Date;
        if (local.Date == today) return Localization.Get("opened.today") + " " + local.ToString("HH:mm");
        if (local.Date == today.AddDays(-1)) return Localization.Get("opened.yesterday");
        return local.Year == today.Year ? local.ToString("M/d") : local.ToString("yyyy/M/d");
    }

    private void UpdateContinueCard(OpenedFile? latest)
    {
        var samePath = latest is not null && continueEntry is not null &&
                       latest.Path.Equals(continueEntry.Path, StringComparison.OrdinalIgnoreCase);
        continueEntry = latest;
        ContinueCard.Visibility = latest is not null ? Visibility.Visible : Visibility.Collapsed;
        if (latest is null) return;

        ContinueMediaIcon.Glyph = latest.MediaGlyph;
        if (ContinueTitle.Text != latest.DisplayTitle) ContinueTitle.Text = latest.DisplayTitle;
        if (ContinueFormatText.Text != latest.ExtensionBadge) ContinueFormatText.Text = latest.ExtensionBadge;
        ContinueFormatChip.Visibility = string.IsNullOrEmpty(latest.ExtensionBadge) ? Visibility.Collapsed : Visibility.Visible;

        UpdateContinueProgressInPlace(latest);

        if (!samePath)
        {
            ContinueCoverImage.Source = null;
            ContinueCoverImage.Visibility = Visibility.Collapsed;
            ContinueMediaIcon.Visibility = Visibility.Visible;
            _ = LoadContinueThumbnailAsync(latest, ++continueThumbnailRevision);
        }
    }

    private void UpdateContinueProgressInPlace(OpenedFile item)
    {
        if (continueEntry is null || !continueEntry.Path.Equals(item.Path, StringComparison.OrdinalIgnoreCase)) return;
        continueEntry = item;
        var metaParts = new[] { item.FolderName, item.ProgressSummary }
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .ToArray();
        var metaText = metaParts.Length > 0 ? string.Join(" · ", metaParts) : FormatRelativeDate(item.Opened);
        if (ContinueMeta.Text != metaText) ContinueMeta.Text = metaText;
        ContinueProgress.Value = item.ProgressRatio;
        ContinueProgress.Visibility = item.ProgressRatio > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private async Task LoadContinueThumbnailAsync(OpenedFile item, int revision)
    {
        try
        {
            if (!File.Exists(item.Path)) return;
            var file = await StorageFile.GetFileFromPathAsync(item.Path);
            using var thumb = await file.GetThumbnailAsync(
                ThumbnailMode.SingleItem, 192, ThumbnailOptions.UseCurrentScale);
            if (revision != continueThumbnailRevision || thumb is null || thumb.Type != ThumbnailType.Image) return;

            var bitmap = new BitmapImage();
            await bitmap.SetSourceAsync(thumb);
            if (revision != continueThumbnailRevision) return;

            ContinueCoverImage.Source = bitmap;
            ContinueCoverImage.Visibility = Visibility.Visible;
            ContinueMediaIcon.Visibility = Visibility.Collapsed;
            Motion.FadeIn(ContinueCoverImage, Motion.NormalMs);
        }
        catch { }
    }

    private async void ContinueLatest(object sender, RoutedEventArgs args)
    {
        if (continueEntry is null) return;
        if (current is not null && continueEntry.Path.Equals(current.Path, StringComparison.OrdinalIgnoreCase))
        {
            OpenStage(this, new RoutedEventArgs());
            return;
        }
        await OpenAsync(continueEntry.Path);
    }

    private void FilterChanged(object sender, RoutedEventArgs args)
    {
        if (!initialized) return;
        var next = ReferenceEquals(sender, FilterAudio) ? "audio"
            : ReferenceEquals(sender, FilterVideo) ? "video"
            : "all";
        if (next == mediaFilter) return;
        mediaFilter = next;
        if (IsLoaded) RefreshHistoryListOnly();
    }

    private void SearchChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (initialized && IsLoaded) RefreshHistoryListOnly();
    }

    private void DrawerSearchChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (initialized) RefreshDrawerList();
    }

    private async void Resume(object sender, ItemClickEventArgs args)
    {
        if (args.ClickedItem is not OpenedHistoryRow row) return;
        if (current is not null && row.File.Path.Equals(current.Path, StringComparison.OrdinalIgnoreCase))
        {
            OpenStage(this, new RoutedEventArgs());
            return;
        }
        await OpenAsync(row.File.Path);
    }

    private async void DrawerItemClicked(object sender, ItemClickEventArgs args)
    {
        if (args.ClickedItem is not OpenedHistoryRow row) return;
        HideDrawer();
        if (current is not null && row.File.Path.Equals(current.Path, StringComparison.OrdinalIgnoreCase)) return;
        await OpenAsync(row.File.Path);
    }

    private void ToggleDrawer(object sender, RoutedEventArgs args)
    {
        if (DrawerHost.Visibility == Visibility.Visible) HideDrawer();
        else ShowDrawer();
    }

    private void ShowDrawer()
    {
        RefreshDrawerList();
        chromeHideTimer.Stop();
        ShowChrome(keepVisible: true);
        OpenedPlayerMotion.ShowDrawer(DrawerHost, DrawerBackdrop, HistoryDrawer);
        UpdateVideoGlassLayout();
    }

    private void CloseDrawer(object sender, RoutedEventArgs args) => HideDrawer();

    private void DrawerBackdropTapped(object sender, TappedRoutedEventArgs args) => HideDrawer();

    private void HideDrawer(bool immediate = false)
    {
        if (DrawerHost.Visibility != Visibility.Visible) return;
        if (immediate)
        {
            DrawerHost.Visibility = Visibility.Collapsed;
            ScheduleChromeHide();
            return;
        }
        OpenedPlayerMotion.HideDrawer(DrawerHost, DrawerBackdrop, HistoryDrawer, ScheduleChromeHide);
    }

    private void HistoryRowRightTapped(object sender, RightTappedRoutedEventArgs args)
    {
        if (sender is not FrameworkElement { DataContext: OpenedHistoryRow row } element) return;
        args.Handled = true;

        var menu = new MenuFlyout();
        var playItem = new MenuFlyoutItem { Text = Localization.Get("opened.play"), Icon = new FontIcon { Glyph = "\uE768" } };
        playItem.Click += async (_, _) => await OpenAsync(row.File.Path);
        menu.Items.Add(playItem);

        if (row.File.Position > 0)
        {
            var restartItem = new MenuFlyoutItem { Text = Localization.Get("opened.playFromStart"), Icon = new FontIcon { Glyph = "\uE72C" } };
            restartItem.Click += async (_, _) => await OpenInternalAsync(row.File.Path, fromStart: true);
            menu.Items.Add(restartItem);
        }

        menu.Items.Add(new MenuFlyoutSeparator());

        var revealItem = new MenuFlyoutItem { Text = Localization.Get("opened.revealFile"), Icon = new FontIcon { Glyph = "\uE8DA" } };
        revealItem.Click += (_, _) => RevealInExplorer(row.File.Path);
        menu.Items.Add(revealItem);

        var removeItem = new MenuFlyoutItem { Text = Localization.Get("common.remove"), Icon = new FontIcon { Glyph = "\uE74D" } };
        removeItem.Click += (_, _) => RemoveEntry(row.File.Path);
        menu.Items.Add(removeItem);

        menu.ShowAt(element, args.GetPosition(element));
    }

    private void RevealInExplorer(string path)
    {
        try
        {
            if (File.Exists(path))
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
            else
                ShowMissingFileNotice(path);
        }
        catch (Exception ex) { ShowActiveNotice(ex.Message, InfoBarSeverity.Error); }
    }

    private async void RelocateMissingFile(object sender, RoutedEventArgs args)
    {
        var oldPath = missingFilePath;
        try
        {
            var picker = new FileOpenPicker();
            foreach (var ext in OpenedFiles.Extensions) picker.FileTypeFilter.Add(ext);
            WinRT.Interop.InitializeWithWindow.Initialize(picker, PickerHost.MainWindowHandle);
            if (await picker.PickSingleFileAsync() is not { } file) return;

            history ??= new OpenedFileHistory();
            if (!string.IsNullOrEmpty(oldPath))
            {
                var prior = history.Find(oldPath);
                var replacement = new OpenedFile(file.Path, prior?.Position ?? 0, prior?.Duration ?? 0, DateTimeOffset.UtcNow);
                history.ReplacePath(oldPath, replacement);
            }
            DismissHomeNoticeInternal();
            await OpenAsync(file.Path);
        }
        catch (Exception ex) { ShowHomeNotice(ex.Message, InfoBarSeverity.Error); }
    }

    private void Remove(object sender, RoutedEventArgs args)
    {
        if (sender is not Button { Tag: OpenedFile item }) return;
        RemoveEntry(item.Path);
    }

    private void RemoveEntry(string path)
    {
        if (path.Equals(current?.Path, StringComparison.OrdinalIgnoreCase)) rememberCurrent = false;
        try { history?.Remove(path); Refresh(); }
        catch (Exception ex) { ShowActiveNotice(ex.Message, InfoBarSeverity.Error); }
    }

    private async void ClearHistory(object sender, RoutedEventArgs args)
    {
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = Localization.Get("opened.clear"),
            Content = Localization.Get("opened.clearConfirmBody"),
            PrimaryButtonText = Localization.Get("opened.clear"),
            CloseButtonText = Localization.Get("common.cancel"),
            DefaultButton = ContentDialogButton.Close,
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        rememberCurrent = false;
        try { history?.Clear(); Refresh(); }
        catch (Exception ex) { ShowActiveNotice(ex.Message, InfoBarSeverity.Error); }
    }
}
