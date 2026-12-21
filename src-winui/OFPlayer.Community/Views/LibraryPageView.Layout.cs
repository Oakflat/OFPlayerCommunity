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
    // ---- toolbar layout ----

    // The default ComboBox template shows the selection inside its Padding beside a
    // fixed 32px chevron column. Fixed selector widths clipped "自定义顺序" and
    // "全部格式" (worse with Windows text scaling), so each selector's minimum width
    // follows its longest option and stays put between selections.
    private const double ComboBoxChevronColumnWidth = 32;
    private const double LayoutRoundingSlack = 2;

    // Below this much room beside the selectors the search box stops being usable,
    // so the selector group wraps under it instead.
    private const double SearchBoxMinUsefulWidth = 160;
    private bool toolbarStacked;
    private double artistSortNaturalMinWidth;

    private static double MeasureTextWidth(string text, Microsoft.UI.Xaml.Media.FontFamily fontFamily, double fontSize)
    {
        var probe = new TextBlock { Text = text, FontFamily = fontFamily, FontSize = fontSize };
        probe.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
        return probe.DesiredSize.Width;
    }

    private static void FitSelectorToOptions(ComboBox selector)
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("LibraryPageView.xaml.FitSelectorToOptions");
        var widest = MeasureTextWidth(selector.PlaceholderText ?? string.Empty, selector.FontFamily, selector.FontSize);
        foreach (var item in selector.Items.OfType<ComboBoxItem>())
        {
            widest = Math.Max(widest, MeasureTextWidth(item.Content as string ?? string.Empty, selector.FontFamily, selector.FontSize));
        }

        selector.MinWidth = Math.Ceiling(widest + selector.Padding.Left + selector.Padding.Right
            + ComboBoxChevronColumnWidth + LayoutRoundingSlack);
    }

    private void ImportButtonSizeChanged(object sender, SizeChangedEventArgs args) => SyncArtistSortWidth();

    private void SyncArtistSortWidth()
    {
        var target = ImportButton.ActualWidth > 0
            ? Math.Max(artistSortNaturalMinWidth, ImportButton.ActualWidth)
            : artistSortNaturalMinWidth;
        if (target > 0 && Math.Abs(ArtistSortSelector.MinWidth - target) >= 0.5)
        {
            ArtistSortSelector.MinWidth = target;
        }
    }

    private void LibraryToolbarSizeChanged(object sender, SizeChangedEventArgs args)
    {
        if (args.NewSize.Width != args.PreviousSize.Width) ApplyToolbarLayout();
    }

    private void ToolbarActionsSizeChanged(object sender, SizeChangedEventArgs args) => ApplyToolbarLayout();

    private void ApplyToolbarLayout()
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("LibraryPageView.xaml.ApplyToolbarLayout");
        var actions = AlbumYearPanel.Visibility == Visibility.Visible ? AlbumYearPanel : ToolbarActions;
        var actionsVisible = actions.Visibility == Visibility.Visible;
        var width = LibraryToolbar.ActualWidth;
        // Only the row placement changes here, never the toolbar's width, so the
        // resulting SizeChanged cannot flip the decision back.
        var actionWidth = actions == AlbumYearPanel
            ? AlbumYearSelector.MinWidth + AlbumSortSelector.MinWidth + 56
            : actions.DesiredSize.Width;
        var stacked = actionsVisible && width > 0 &&
            width < actionWidth + LibraryToolbar.ColumnSpacing + SearchBoxMinUsefulWidth;
        var spacing = actions == AlbumYearPanel && !stacked && AlbumYearStatusText.Visibility == Visibility.Collapsed &&
            ImportPanel.Visibility == Visibility.Collapsed ? 0 : 10;
        if (LibraryToolbar.RowSpacing != spacing) LibraryToolbar.RowSpacing = spacing;
        var searchSpan = !actionsVisible || stacked ? 2 : 1;
        if (Grid.GetColumnSpan(SearchHost) != searchSpan)
        {
            Grid.SetColumnSpan(SearchHost, searchSpan);
        }

        if (width <= 0 || stacked == toolbarStacked) return;
        toolbarStacked = stacked;
        if (stacked) LibraryToolbar.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        else LibraryToolbar.RowDefinitions.RemoveAt(LibraryToolbar.RowDefinitions.Count - 1);
        Grid.SetRow(ToolbarActions, stacked ? 1 : 0);
        Grid.SetColumn(ToolbarActions, stacked ? 0 : 1);
        Grid.SetColumnSpan(ToolbarActions, stacked ? 2 : 1);
        Grid.SetRow(AlbumYearPanel, stacked ? 1 : 0);
        Grid.SetColumn(AlbumYearPanel, stacked ? 0 : 1);
        Grid.SetColumnSpan(AlbumYearPanel, stacked ? 2 : 1);
        Grid.SetRow(AlbumYearStatusText, stacked ? 2 : 1);
        Grid.SetRow(ImportPanel, stacked ? 3 : 2);
    }

    // ---- track columns ----

    // The viewport owns the responsive state. Never change a row's column widths
    // in its own SizeChanged callback: that invalidates the layout being arranged
    // while NavigationView is animating, and repeats for every realized row.
    private readonly record struct TrackColumnLayout(int Mode, double NumberWidth, bool ShowFormat);
    private static readonly TrackColumnLayout UnappliedTrackColumns = new(-1, 0, false);
    private readonly Dictionary<Grid, TrackColumnLayout> trackColumnLayouts = new();
    private bool columnLayoutQueued;
    private int trackNumberDigits;
    private double trackNumberColumnWidth = 24;
    private bool showFormatColumn;

    private void ApplyFormatColumnPreference()
    {
        var show = viewModel?.ShowTrackFormatColumn == true;
        if (showFormatColumn == show) return;
        showFormatColumn = show;
        if (!show) ColumnFormat.Visibility = Visibility.Collapsed;
        QueueTrackColumnLayout();
    }

    // Row numbers are positions in the whole collection (five digits in a
    // 10,000-track library); the "#" column widens to fit them instead of clipping.
    private static double TrackNumberColumnWidth(int digits)
    {
        var fontFamily = Application.Current.Resources.TryGetValue("ContentControlThemeFontFamily", out var resource)
            && resource is Microsoft.UI.Xaml.Media.FontFamily family
                ? family
                : Microsoft.UI.Xaml.Media.FontFamily.XamlAutoFontFamily;
        return Math.Max(24, Math.Ceiling(MeasureTextWidth(new string('0', digits), fontFamily, 11) + LayoutRoundingSlack));
    }

    private void TrackColumnsLoaded(object sender, RoutedEventArgs args)
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("LibraryPageView.xaml.TrackColumnsLoaded");
        if (sender is not Grid grid) return;
        trackColumnLayouts[grid] = UnappliedTrackColumns;
        QueueTrackColumnLayout();
        ResizeTrackNavigationRail();
    }

    // Rows narrow when multi-select check boxes appear. Only queue the shared pass
    // here; it realigns the header with the rows.
    private void TrackRowSizeChanged(object sender, SizeChangedEventArgs args)
    {
        if (Math.Abs(args.NewSize.Width - args.PreviousSize.Width) >= 1) QueueTrackColumnLayout();
    }

    private void TrackColumnsUnloaded(object sender, RoutedEventArgs args)
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("LibraryPageView.xaml.TrackColumnsUnloaded");
        if (sender is Grid grid) trackColumnLayouts.Remove(grid);
    }

    private void TrackViewportSizeChanged(object sender, SizeChangedEventArgs args)
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("LibraryPageView.xaml.TrackViewportSizeChanged");
        OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Sample("ui.catalog.viewportWidth", args.NewSize.Width);
        QueueTrackColumnLayout();
    }

    private void QueueTrackColumnLayout()
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("LibraryPageView.xaml.QueueTrackColumnLayout");
        if (columnLayoutQueued) return;
        columnLayoutQueued = DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            using var perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("layout.catalog.columnsApply");
            columnLayoutQueued = false;
            OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Sample("layout.catalog.realizedRows", trackColumnLayouts.Count);
            // Use the parent constraint, not a child's content-driven desired size.
            var width = Math.Max(0, TrackViewport.ActualWidth - 36);
            var mode = width >= 700 ? 2 : width >= 580 ? 1 : 0;
            var layout = new TrackColumnLayout(mode, trackNumberColumnWidth, showFormatColumn && mode >= 1);
            foreach (var grid in trackColumnLayouts.Keys.ToArray())
            {
                if (trackColumnLayouts[grid] == layout) continue;
                trackColumnLayouts[grid] = layout;
                grid.ColumnDefinitions[0].Width = new GridLength(layout.NumberWidth);
                grid.ColumnDefinitions[3].Width = mode == 2
                    ? new GridLength(0.65, GridUnitType.Star) : new GridLength(0);
                grid.ColumnDefinitions[5].Width = new GridLength(layout.ShowFormat ? 56 : 0);
                foreach (var child in grid.Children.OfType<FrameworkElement>())
                {
                    if (Grid.GetColumn(child) == 3) child.Visibility = mode == 2 ? Visibility.Visible : Visibility.Collapsed;
                    if (Grid.GetColumn(child) == 5) child.Visibility = layout.ShowFormat ? Visibility.Visible : Visibility.Collapsed;
                }
            }
            AlignTrackListHeader();
        });
    }

    /// <summary>
    /// Multi-select check boxes shift row content inside the item chrome while the
    /// header stays put. The header follows a realized row's layout slot (not its
    /// rendered position, so item transitions are ignored) to stay over its columns.
    /// </summary>
    private void AlignTrackListHeader()
    {
        var first = Math.Max(0, (Tracks.ItemsPanelRoot as ItemsStackPanel)?.FirstVisibleIndex ?? 0);
        var row = (Tracks.ContainerFromIndex(first) as ListViewItem)?.ContentTemplateRoot as FrameworkElement;
        var inset = row is null ? 0 : Math.Max(0, Microsoft.UI.Xaml.Controls.Primitives.LayoutInformation.GetLayoutSlot(row).X);
        var margin = TrackListHeader.Margin;
        if (Math.Abs(margin.Left - inset) >= 0.5)
            TrackListHeader.Margin = new Thickness(inset, margin.Top, margin.Right, margin.Bottom);
    }
}
