using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using OFPlayer.WinUI.Core.Immersive;
using OFPlayer_WinUI.Services;
using OFPlayer_WinUI.ViewModels;
using Windows.UI;

namespace OFPlayer_WinUI.Views.Immersive;

/// <summary>
/// Recycled virtualized row factory, cover binding, match highlight spans, and O(1) hover/selection
/// state transitions for <see cref="ImmersiveUpNextPanel"/>.
/// </summary>
public sealed partial class ImmersiveUpNextPanel
{
    private Border CreateRowTemplate()
    {
        var textFont = (FontFamily)Resources["UpNextTextFont"];
        var glyphFont = (FontFamily)Resources["UpNextGlyphFont"];

        var grid = new Grid { ColumnSpacing = 4 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var mainArea = new Grid { Padding = new Thickness(6, 7, 4, 7), ColumnSpacing = 10, Background = transparentBrush };
        mainArea.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        mainArea.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var coverCell = new Border { Width = 32, Height = 32, CornerRadius = new CornerRadius(6) };
        var coverGrid = new Grid();
        coverGrid.Children.Add(new FontIcon
        {
            FontFamily = glyphFont,
            FontSize = 13,
            Glyph = "\uE8D6",
            Foreground = coverGlyphBrush,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            IsTextScaleFactorEnabled = false,
        });
        var coverImg = new Image { Width = 32, Height = 32, Stretch = Stretch.UniformToFill };
        coverGrid.Children.Add(coverImg);

        var eqOverlay = new Grid { Background = coverOverlayBg, Visibility = Visibility.Collapsed };
        var barsPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 2,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 0, 8),
        };
        var eqBars = new Border[3];
        for (var b = 0; b < 3; b++)
        {
            eqBars[b] = new Border { Width = 3, Height = 8, CornerRadius = new CornerRadius(1.5), Background = playOverlayFg, VerticalAlignment = VerticalAlignment.Bottom };
            barsPanel.Children.Add(eqBars[b]);
        }
        eqOverlay.Children.Add(barsPanel);
        coverGrid.Children.Add(eqOverlay);

        var playOverlay = new Grid { Background = coverOverlayBg, Opacity = 0 };
        playOverlay.Children.Add(new FontIcon
        {
            FontFamily = glyphFont,
            FontSize = 12,
            Glyph = "\uE768",
            Foreground = playOverlayFg,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            IsTextScaleFactorEnabled = false,
        });
        coverGrid.Children.Add(playOverlay);
        coverCell.Child = coverGrid;
        Grid.SetColumn(coverCell, 0);
        mainArea.Children.Add(coverCell);

        var textStack = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
        var titleBlock = new TextBlock
        {
            FontFamily = textFont,
            FontSize = 13.5,
            FontWeight = FontWeights.Medium,
            Foreground = titleBrush,
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = TextWrapping.NoWrap,
            IsTextScaleFactorEnabled = false,
        };
        var metaBlock = new TextBlock
        {
            FontFamily = textFont,
            FontSize = 12,
            Foreground = metaBrush,
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = TextWrapping.NoWrap,
            IsTextScaleFactorEnabled = false,
        };
        textStack.Children.Add(titleBlock);
        textStack.Children.Add(metaBlock);
        Grid.SetColumn(textStack, 1);
        mainArea.Children.Add(textStack);
        Grid.SetColumn(mainArea, 0);
        grid.Children.Add(mainArea);

        var rightHost = new Grid { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
        var queueNextBtn = new Button
        {
            Width = 28,
            Height = 28,
            CornerRadius = new CornerRadius(14),
            Style = (Style)Resources["UpNextIconButtonStyle"],
            Visibility = Visibility.Collapsed,
            Content = new FontIcon { FontFamily = glyphFont, FontSize = 12, Glyph = "\uE8B1", IsTextScaleFactorEnabled = false },
        };
        AutomationProperties.SetName(queueNextBtn, Localization.Get("queue.next"));
        ToolTipService.SetToolTip(queueNextBtn, Localization.Get("upNext.playNextTip"));
        rightHost.Children.Add(queueNextBtn);

        var durationBlock = new TextBlock
        {
            MinWidth = 32,
            TextAlignment = TextAlignment.Right,
            FontFamily = textFont,
            FontSize = 12,
            Foreground = metaBrush,
            IsTextScaleFactorEnabled = false,
        };
        Typography.SetNumeralAlignment(durationBlock, FontNumeralAlignment.Tabular);
        rightHost.Children.Add(durationBlock);
        Grid.SetColumn(rightHost, 1);
        grid.Children.Add(rightHost);

        var border = new Border
        {
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            BorderBrush = transparentBrush,
            Background = transparentBrush,
            Child = grid,
        };

        var slot = new RowSlot
        {
            Root = border,
            CoverCell = coverCell,
            CoverImage = coverImg,
            EqOverlay = eqOverlay,
            EqBars = eqBars,
            PlayOverlay = playOverlay,
            TitleBlock = titleBlock,
            MetaBlock = metaBlock,
            QueueNextButton = queueNextBtn,
            DurationBlock = durationBlock,
        };
        border.Tag = slot;

        mainArea.PointerPressed += (_, e) =>
        {
            if (slot.Track is null || !e.GetCurrentPoint(mainArea).Properties.IsLeftButtonPressed) return;
            e.Handled = true;
            PlayRequested?.Invoke(slot.Track);
        };
        queueNextBtn.Click += (_, _) => { if (slot.Track is { } t) QueueNextRequested?.Invoke(t); };
        border.PointerEntered += (_, _) =>
        {
            if (slot.Index < 0) return;
            slot.Hovered = true;
            RowHovered?.Invoke(slot.Index);
            ApplyRowVisualState(slot, selectedIndex == slot.Index);
        };
        border.PointerExited += (_, _) =>
        {
            slot.Hovered = false;
            ApplyRowVisualState(slot, selectedIndex == slot.Index);
        };

        return border;
    }

    private void OnRowPrepared(ItemsRepeater sender, ItemsRepeaterElementPreparedEventArgs args)
    {
        if (args.Element is not Border { Tag: RowSlot slot }) return;
        if (args.Index < 0 || args.Index >= boundRows.Count) return;
        realizedSlots.Add(slot);
        BindRowSlot(slot, boundRows[args.Index], args.Index);
    }

    private void OnRowClearing(ItemsRepeater sender, ItemsRepeaterElementClearingEventArgs args)
    {
        if (args.Element is not Border { Tag: RowSlot slot }) return;
        realizedSlots.Remove(slot);
        slot.Index = -1;
        slot.Track = null;
        slot.Hovered = false;
        slot.CoverGeneration++;
        slot.BoundCoverTrackId = null;
        _ = ArtworkLoader.ApplyAsync(slot.CoverImage, null);
    }

    private void BindRowSlot(RowSlot slot, UpNextTrack track, int index)
    {
        slot.Index = index;
        slot.Track = track;
        var isCurrent = string.Equals(track.Id, activeTrackId, StringComparison.Ordinal);
        var isBusy = string.Equals(track.Id, pendingTrackId, StringComparison.Ordinal);
        slot.IsCurrent = isCurrent;
        slot.CanEditRow = canEdit && !isCurrent;
        slot.Root.Opacity = isBusy ? 0.6 : 1.0;

        slot.EqOverlay.Visibility = isCurrent ? Visibility.Visible : Visibility.Collapsed;
        slot.PlayOverlay.Visibility = isCurrent ? Visibility.Collapsed : Visibility.Visible;
        if (isCurrent)
        {
            double[] heights = playing ? [10, 14, 8] : [7, 10, 6];
            for (var i = 0; i < 3; i++) slot.EqBars[i].Height = heights[i];
        }

        slot.TitleBlock.Foreground = isCurrent ? accentBrush : titleBrush;
        var titleKey = $"{track.Title}\0{boundHighlightQuery}\0{(isCurrent ? '1' : '0')}";
        if (!string.Equals(slot.LastTitleKey, titleKey, StringComparison.Ordinal))
        {
            slot.LastTitleKey = titleKey;
            PopulateHighlightedInlines(slot.TitleBlock, track.Title, boundHighlightQuery, isCurrent ? accentBrush : matchBrush);
        }

        var meta = string.Join(" · ", new[] { track.Artist, track.Album }.Where(static s => !string.IsNullOrWhiteSpace(s)));
        slot.MetaBlock.Visibility = meta.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (meta.Length > 0)
        {
            var metaKey = $"{meta}\0{boundHighlightQuery}";
            if (!string.Equals(slot.LastMetaKey, metaKey, StringComparison.Ordinal))
            {
                slot.LastMetaKey = metaKey;
                PopulateHighlightedInlines(slot.MetaBlock, meta, boundHighlightQuery, matchBrush);
            }
        }

        var durationText = ImmersiveUpNextSearch.FormatDuration(track.DurationSeconds);
        slot.HasDuration = durationText.Length > 0;
        slot.DurationBlock.Text = durationText;

        if (!string.Equals(slot.BoundCoverTrackId, track.Id, StringComparison.Ordinal))
        {
            slot.BoundCoverTrackId = track.Id;
            slot.CoverCell.Background = new SolidColorBrush(HslPlaceholderColor(ImmersiveUpNextSearch.PlaceholderHue(track.Id)));
            _ = ArtworkLoader.ApplyAsync(slot.CoverImage, null);
            var gen = ++slot.CoverGeneration;
            if (boundViewModel is { } vm) _ = LoadCoverAsync(slot, track.Id, gen, vm);
        }

        ApplyRowVisualState(slot, selectedIndex == index);
    }

    private static async Task LoadCoverAsync(RowSlot slot, string trackId, int generation, MainViewModel viewModel)
    {
        try
        {
            var artwork = await viewModel.LoadRowArtworkAsync(trackId);
            if (slot.CoverGeneration != generation) return;
            if (string.IsNullOrWhiteSpace(artwork))
            {
                _ = ArtworkLoader.ApplyAsync(slot.CoverImage, null);
                return;
            }
            if (ArtworkLoader.TryApplyCached(slot.CoverImage, artwork)) return;
            await ArtworkLoader.ApplyAsync(slot.CoverImage, artwork);
        }
        catch { }
    }

    private static void PopulateHighlightedInlines(TextBlock target, string text, string query, Brush hitBrush)
    {
        target.Inlines.Clear();
        if (string.IsNullOrEmpty(query))
        {
            target.Inlines.Add(new Run { Text = text });
            return;
        }
        foreach (var part in ImmersiveUpNextSearch.HighlightParts(text, query))
        {
            var run = new Run { Text = part.Text };
            if (part.Hit)
            {
                run.FontWeight = FontWeights.SemiBold;
                run.Foreground = hitBrush;
            }
            target.Inlines.Add(run);
        }
    }

    private void ApplyRowVisualState(RowSlot row, bool selected)
    {
        var highlighted = selected || row.Hovered;
        row.Root.Background = selected ? rowSelectedBg : row.Hovered ? rowHoverBg : transparentBrush;
        row.Root.BorderBrush = selected ? rowSelectedBorder : transparentBrush;
        if (!row.IsCurrent) row.PlayOverlay.Opacity = highlighted ? 1 : 0;
        var showQueueBtn = row.CanEditRow && highlighted;
        row.QueueNextButton.Visibility = showQueueBtn ? Visibility.Visible : Visibility.Collapsed;
        row.DurationBlock.Visibility = !showQueueBtn && row.HasDuration ? Visibility.Visible : Visibility.Collapsed;
    }

    private static Color HslPlaceholderColor(int hue)
    {
        double h = ((hue % 360) + 360) % 360;
        const double s = 0.28, l = 0.24;
        var c = (1 - Math.Abs(2 * l - 1)) * s;
        var x = c * (1 - Math.Abs((h / 60.0) % 2 - 1));
        var m = l - c / 2;
        var (r, g, b) = h switch
        {
            < 60 => (c, x, 0.0),
            < 120 => (x, c, 0.0),
            < 180 => (0.0, c, x),
            < 240 => (0.0, x, c),
            < 300 => (x, 0.0, c),
            _ => (c, 0.0, x),
        };
        return Color.FromArgb(255, (byte)Math.Round((r + m) * 255), (byte)Math.Round((g + m) * 255), (byte)Math.Round((b + m) * 255));
    }
}
