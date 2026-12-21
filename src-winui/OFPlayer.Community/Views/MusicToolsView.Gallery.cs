using System.Numerics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using OFPlayer.WinUI.Core.MusicTools;
using OFPlayer.WinUI.Core.MusicTools.Doodles;
using OFPlayer_WinUI.Services;

namespace OFPlayer_WinUI.Views;

// The gallery: every tool as a card whose picture moves while it is pointed at or focused,
// category chips and the website's search, and four tools as stickers on a sheet of grid paper.
public sealed partial class MusicToolsView
{
    private sealed record Card(MusicToolInfo Tool, Button Button, Border Frame, DoodleStage Stage, TextBlock Title, TextBlock Description, FontIcon Arrow);
    private sealed record Sticker(MusicToolInfo Tool, Button Button, Grid Body, Border Shadow, DoodleStage Stage, TextBlock Name, double Tilt);

    private readonly List<Card> cards = [];
    private readonly List<Sticker> stickers = [];
    private readonly List<(MusicToolCategory? Category, ToggleButton Chip)> chips = [];
    private MusicToolCategory? categoryFilter;
    private string query = "";
    private int columns;

    private IEnumerable<DoodleStage> GalleryStages() =>
        cards.Select(card => card.Stage).Concat(stickers.Select(sticker => sticker.Stage)).Append(BoardPaper).Append(BoardLabelArt);

    private void BuildGallery()
    {
        BoardPaper.Scene = ToolDoodles.Paper;
        BoardLabelArt.Scene = ToolDoodles.Label("TOOLS");
        foreach (var info in MusicToolsCatalog.All)
        {
            var card = CreateCard(info);
            cards.Add(card);
            CardGrid.Children.Add(card.Button);
        }
        foreach (var category in new MusicToolCategory?[] { null }.Concat(MusicToolsCatalog.Categories.Select(item => (MusicToolCategory?)item)))
        {
            var chip = new ToggleButton { Style = StyleOf("ToolChip"), IsChecked = category is null };
            chip.Click += (_, _) => FilterCategory(category);
            chips.Add((category, chip));
            CategoryChips.Children.Add(chip);
        }
        (string Id, int Row, int Column, double Tilt, string Shade, HorizontalAlignment Horizontal, VerticalAlignment Vertical, Thickness Margin)[] slots =
        [
            ("lrc-offset", 0, 0, -4, "ToolWarmBrush", HorizontalAlignment.Left, VerticalAlignment.Top, new Thickness(4, 8, 0, 0)),
            ("audio-converter", 0, 1, 3, "ToolSkyBrush", HorizontalAlignment.Right, VerticalAlignment.Top, new Thickness(0, 0, 8, 0)),
            ("spectrum-viewer", 1, 0, 2, "ToolLimeBrush", HorizontalAlignment.Left, VerticalAlignment.Bottom, new Thickness(8, 0, 0, 4)),
            ("cue-splitter", 1, 1, -3, "ToolWarmBrush", HorizontalAlignment.Right, VerticalAlignment.Bottom, new Thickness(0, 0, 0, 16)),
        ];
        foreach (var slot in slots)
        {
            var sticker = CreateSticker(MusicToolsCatalog.Get(slot.Id), slot.Tilt, slot.Shade);
            sticker.Button.HorizontalAlignment = slot.Horizontal;
            sticker.Button.VerticalAlignment = slot.Vertical;
            sticker.Button.Margin = slot.Margin;
            Grid.SetRow(sticker.Button, slot.Row);
            Grid.SetColumn(sticker.Button, slot.Column);
            stickers.Add(sticker);
            BoardStickers.Children.Add(sticker.Button);
        }
    }

    private Card CreateCard(MusicToolInfo info)
    {
        var stage = new DoodleStage { Cell = 4, Scene = ToolDoodles.Glyph(info.Id) };
        var art = new Border
        {
            Height = 124, CornerRadius = new CornerRadius(15, 15, 0, 0), BorderThickness = new Thickness(0, 0, 0, 1),
            BorderBrush = Brush("ToolLineBrush"), Child = stage,
        };
        var title = new TextBlock { FontSize = 16, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap, Foreground = Brush("ToolInkBrush") };
        var arrow = new FontIcon { Glyph = "", FontSize = 14, Foreground = Brush("ToolInkBrush"), Opacity = 0, VerticalAlignment = VerticalAlignment.Center };
        var heading = new Grid { ColumnSpacing = 12 };
        heading.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        heading.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(arrow, 1);
        heading.Children.Add(title);
        heading.Children.Add(arrow);
        var description = new TextBlock { FontSize = 13, TextWrapping = TextWrapping.Wrap, MaxLines = 2, TextTrimming = TextTrimming.CharacterEllipsis, Foreground = Brush("ToolSubtleBrush") };
        var body = new StackPanel { Padding = new Thickness(20, 16, 20, 20), Spacing = 6 };
        body.Children.Add(heading);
        body.Children.Add(description);
        var layout = new Grid();
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        Grid.SetRow(body, 1);
        layout.Children.Add(art);
        layout.Children.Add(body);
        var frame = new Border
        {
            CornerRadius = new CornerRadius(16), BorderThickness = new Thickness(1), BorderBrush = Brush("ToolLineBrush"),
            Background = Brush("ToolSurfaceBrush"), Child = layout,
        };
        var button = new Button
        {
            Style = StyleOf("ToolBareButton"), Content = frame, HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch,
            CornerRadius = new CornerRadius(16), // the keyboard focus outline follows the card's corners
        };
        var card = new Card(info, button, frame, stage, title, description, arrow);
        var pointed = false;
        void Lift(bool on)
        {
            stage.Active = on;
            frame.BorderBrush = Brush(on ? "ToolSubtleBrush" : "ToolLineBrush");
            arrow.Opacity = on ? 1 : 0;
            // One step up, never eased: the website's card move, dropped like there without animation effects.
            button.Translation = on && Motion.Enabled ? new Vector3(0, -2, 0) : Vector3.Zero;
        }
        button.PointerEntered += (_, _) => { pointed = true; Lift(true); };
        button.PointerExited += (_, _) => { pointed = false; Lift(button.FocusState == FocusState.Keyboard); };
        button.PointerCanceled += (_, _) => { pointed = false; Lift(false); };
        button.GotFocus += (_, _) => { if (button.FocusState == FocusState.Keyboard) Lift(true); };
        button.LostFocus += (_, _) => Lift(pointed);
        button.Click += (_, _) => OpenTool(info.Id);
        return card;
    }

    private Sticker CreateSticker(MusicToolInfo info, double tilt, string shade)
    {
        var stage = new DoodleStage { Cell = 3, Plain = true, Width = 84, Height = 52, Scene = ToolDoodles.Glyph(info.Id) };
        var name = new TextBlock
        {
            FontSize = 13, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextAlignment = TextAlignment.Center,
            // A board column leaves about 150 DIP for a name: long German words fit whole, and anything longer breaks instead of being cut off.
            TextWrapping = TextWrapping.Wrap, MaxWidth = 140, Foreground = Brush("ToolInkBrush"),
        };
        var content = new StackPanel { Spacing = 8, HorizontalAlignment = HorizontalAlignment.Center };
        content.Children.Add(stage);
        content.Children.Add(name);
        var shadow = new Border { Background = Brush(shade), CornerRadius = new CornerRadius(14), Margin = new Thickness(5, 5, -5, -5) };
        var face = new Border
        {
            BorderBrush = Brush("ToolInkBrush"), BorderThickness = new Thickness(2), CornerRadius = new CornerRadius(14),
            Background = Brush("ToolPaperBrush"), Padding = new Thickness(12, 14, 12, 10), MinWidth = 132, Child = content,
        };
        var body = new Grid { RenderTransformOrigin = new Windows.Foundation.Point(0.5, 0.5), RenderTransform = new RotateTransform { Angle = tilt } };
        body.Children.Add(shadow);
        body.Children.Add(face);
        var button = new Button { Style = StyleOf("ToolBareButton"), Content = body, CornerRadius = new CornerRadius(14) };
        var sticker = new Sticker(info, button, body, shadow, stage, name, tilt);
        var pointed = false;
        void Lift(bool on)
        {
            stage.Active = on;
            var lift = on && Motion.Enabled;
            ((RotateTransform)body.RenderTransform).Angle = lift ? 0 : tilt;
            body.Translation = lift ? new Vector3(-3, -3, 0) : Vector3.Zero;
            // The deeper shadow stays as the hover cue when the sticker itself holds still.
            shadow.Margin = on ? new Thickness(8, 8, -8, -8) : new Thickness(5, 5, -5, -5);
            Canvas.SetZIndex(button, on ? 1 : 0);
        }
        button.PointerEntered += (_, _) => { pointed = true; Lift(true); };
        button.PointerExited += (_, _) => { pointed = false; Lift(button.FocusState == FocusState.Keyboard); };
        button.PointerCanceled += (_, _) => { pointed = false; Lift(false); };
        button.GotFocus += (_, _) => { if (button.FocusState == FocusState.Keyboard) Lift(true); };
        button.LostFocus += (_, _) => Lift(pointed);
        button.Click += (_, _) => OpenTool(info.Id);
        return sticker;
    }

    private (string Name, string Category, string Description) SearchText(MusicToolInfo info) =>
        (L($"tools.{info.Id}.name"), L($"tools.category.{MusicToolsCatalog.CategoryId(info.Category)}"), L($"tools.{info.Id}.description"));

    private void RefreshGalleryLanguage()
    {
        BrandTools.Text = " Tools";
        BrandBadge.Text = L("tools.badge");
        PageTitle.Text = L("tools.title");
        PageDescription.Text = L("tools.description");
        SearchBox.PlaceholderText = L("tools.searchPlaceholder");
        AutomationPropertiesName(SearchBox, L("tools.searchLabel"));
        HeroStats.Text = string.Join("  ·  ", F("tools.statTools", ("count", MusicToolsCatalog.All.Count.ToString("N0", Localization.Culture))),
            L("tools.statUploads"), L("tools.statOverwrite"));
        AutomationPropertiesName(Board, L("tools.boardLabel"));
        foreach (var (category, chip) in chips)
        {
            var count = category is null ? MusicToolsCatalog.All.Count : MusicToolsCatalog.All.Count(info => info.Category == category);
            var label = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            label.Children.Add(new TextBlock { Text = category is null ? L("tools.filterAll") : L($"tools.category.{MusicToolsCatalog.CategoryId(category.Value)}") });
            label.Children.Add(new TextBlock { Text = count.ToString("N0", Localization.Culture), Opacity = 0.55 });
            chip.Content = label;
        }
        foreach (var card in cards)
        {
            card.Title.Text = L($"tools.{card.Tool.Id}.name");
            card.Description.Text = L($"tools.{card.Tool.Id}.description");
            AutomationPropertiesName(card.Button, card.Title.Text);
        }
        foreach (var sticker in stickers)
        {
            sticker.Name.Text = L($"tools.{sticker.Tool.Id}.name");
            AutomationPropertiesName(sticker.Button, sticker.Name.Text);
        }
        EmptyBody.Text = L("tools.emptyBody");
        ClearSearchButton.Content = L("tools.clearSearch");
        GalleryNotice.Text = L("tools.localNotice");
        ThirdPartyButton.Content = L("tools.thirdParty");
        LayoutCards();
    }

    private void LayoutGallery(double width)
    {
        var content = Math.Max(0, width - PageBody.Padding.Left - PageBody.Padding.Right);
        var board = content >= 860;
        Board.Visibility = board ? Visibility.Visible : Visibility.Collapsed;
        BoardColumn.Width = new GridLength(board ? 400 : 0);
        Hero.ColumnSpacing = board ? 40 : 0;
        var fit = MusicToolsCatalog.GalleryColumns(content);
        if (fit == columns) return;
        columns = fit;
        LayoutCards();
    }

    private void LayoutCards()
    {
        if (columns == 0) columns = 1;
        var visible = MusicToolsCatalog.Search(query, SearchText)
            .Where(info => categoryFilter is null || info.Category == categoryFilter).ToList();
        CardGrid.ColumnDefinitions.Clear();
        for (var i = 0; i < columns; i++) CardGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        CardGrid.RowDefinitions.Clear();
        for (var i = 0; i < (visible.Count + columns - 1) / columns; i++) CardGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        foreach (var card in cards)
        {
            var index = visible.IndexOf(card.Tool);
            card.Button.Visibility = index < 0 ? Visibility.Collapsed : Visibility.Visible;
            if (index < 0) continue;
            Grid.SetRow(card.Button, index / columns);
            Grid.SetColumn(card.Button, index % columns);
        }
        var trimmed = query.Trim();
        EmptyState.Visibility = visible.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyTitle.Text = trimmed.Length > 0 ? F("tools.emptyTitle", ("query", trimmed)) : L("tools.emptyCategory");
        ResultCount.Text = trimmed.Length > 0 && visible.Count > 0
            ? F("tools.resultsCount", ("count", visible.Count.ToString("N0", Localization.Culture)), ("query", trimmed)) : "";
    }

    private void FilterCategory(MusicToolCategory? category)
    {
        categoryFilter = category;
        foreach (var (item, chip) in chips) chip.IsChecked = item == category;
        LayoutCards();
    }

    private void SearchChanged(object sender, TextChangedEventArgs args)
    {
        query = SearchBox.Text ?? "";
        LayoutCards();
    }

    // Enter opens the best match and Esc clears, as on the website.
    private void SearchKeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key == Windows.System.VirtualKey.Enter)
        {
            var first = cards.Where(card => card.Button.Visibility == Visibility.Visible)
                .OrderBy(card => Grid.GetRow(card.Button)).ThenBy(card => Grid.GetColumn(card.Button)).FirstOrDefault();
            if (first is null || query.Trim().Length == 0) return;
            args.Handled = true;
            OpenTool(first.Tool.Id);
        }
        else if (args.Key == Windows.System.VirtualKey.Escape && SearchBox.Text.Length > 0)
        {
            SearchBox.Text = "";
            args.Handled = true;
        }
    }

    private bool searchPointed;

    private void SearchPointerEntered(object sender, PointerRoutedEventArgs args) { searchPointed = true; PaintSearch(); }
    private void SearchPointerLeft(object sender, PointerRoutedEventArgs args) { searchPointed = false; PaintSearch(); }

    private void SearchFocus(object sender, RoutedEventArgs args) => PaintSearch();

    // The outline darkens under the pointer and turns ink while typing.
    private void PaintSearch() => SearchShell.BorderBrush = Brush(SearchBox.FocusState != FocusState.Unfocused ? "ToolInkBrush" : searchPointed ? "ToolSubtleBrush" : "ToolLineBrush");

    private void ClearSearchClick(object sender, RoutedEventArgs args)
    {
        SearchBox.Text = "";
        query = "";
        FilterCategory(null);
        SearchBox.Focus(FocusState.Programmatic);
    }
}
