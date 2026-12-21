using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using OFPlayer_WinUI.Models;
using OFPlayer_WinUI.ViewModels;

namespace OFPlayer_WinUI.Views;

internal static class CatalogLinks
{
    internal static void OpenArtists(FrameworkElement anchor, IReadOnlyList<string> names, MainViewModel model)
    {
        var artists = names.Where(CatalogNames.IsKnown).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (artists.Length == 1) { _ = model.NavigateToArtistAsync(artists[0]); return; }
        if (artists.Length == 0) return;
        var flyout = new MenuFlyout();
        foreach (var name in artists)
        {
            var item = new MenuFlyoutItem { Text = name };
            item.Click += async (_, _) => await model.NavigateToArtistAsync(name);
            flyout.Items.Add(item);
        }
        flyout.ShowAt(anchor);
    }

    internal static FrameworkElement Link(string label, Func<Task> navigate, bool enabled = true)
    {
        if (!enabled) return new TextBlock { Text = label, FontSize = 12, TextWrapping = TextWrapping.Wrap };
        var link = new HyperlinkButton { Content = label, Padding = new Thickness(0), MinHeight = 0, FontSize = 12,
            HorizontalAlignment = HorizontalAlignment.Left, IsEnabled = enabled };
        link.Click += async (_, _) => await navigate();
        link.Tapped += (_, args) => args.Handled = true;
        return link;
    }
}
