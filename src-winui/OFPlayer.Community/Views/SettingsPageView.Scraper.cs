using Microsoft.UI.Xaml.Controls;

namespace OFPlayer_WinUI.Views;

public sealed partial class SettingsPageView
{
    private ScraperSettingsCard? scraperSettings;

    private void ApplyScraperSettingsStrings()
    {
        if (scraperSettings is null &&
            LibraryTab.Content is ScrollViewer { Content: Grid grid } &&
            grid.Children.OfType<StackPanel>().FirstOrDefault() is { } cards)
        {
            scraperSettings = new ScraperSettingsCard();
            cards.Children.Add(scraperSettings);
        }
        scraperSettings?.ApplyStrings();
    }

    private void ApplyScraperSettings() => scraperSettings?.Attach(viewModel);
}
