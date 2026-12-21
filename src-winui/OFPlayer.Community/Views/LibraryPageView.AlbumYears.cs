using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using OFPlayer.WinUI.Core.Catalog;
using OFPlayer_WinUI.Services;

namespace OFPlayer_WinUI.Views;

public sealed partial class LibraryPageView
{
    private bool suppressAlbumYearSelection;
    private bool suppressAlbumSortSelection;
    private IReadOnlyList<AlbumYearOption>? displayedAlbumYearOptions;
    private string? displayedAlbumYearLanguage;

    private void ApplyAlbumYearStrings()
    {
        AlbumYearSelector.PlaceholderText = Localization.Get("library.albumYears.label");
        var note = Localization.Get("library.albumYears.note");
        ToolTipService.SetToolTip(AlbumYearSelector, note);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(AlbumYearSelector, AlbumYearSelector.PlaceholderText);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetHelpText(AlbumYearSelector, note);
        displayedAlbumYearLanguage = null;
        ApplyAlbumSortStrings();
    }

    private void ApplyAlbumSortStrings()
    {
        AlbumSortLabel.Text = Localization.Get("library.albumSort.label");
        SetTip(AlbumSortButton, AlbumSortLabel.Text);
        AlbumSortSelector.PlaceholderText = AlbumSortLabel.Text;
        SetTip(AlbumSortSelector, AlbumSortLabel.Text);
        AlbumSortDefaultSaveLabel.Text = Localization.Get("library.albumSort.default.save");
        AlbumSortDefaultRetryButton.Content = Localization.Get("common.retry");
        SetTip(AlbumSortDefaultSaveButton, Localization.Get("library.albumSort.default.help"));
        SetTip(AlbumSortDefaultRetryButton, Localization.Get("library.albumSort.default.retry"));
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(AlbumSortDefaultSaveButton, AlbumSortDefaultSaveLabel.Text);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetHelpText(AlbumSortDefaultSaveButton, Localization.Get("library.albumSort.default.help"));
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(AlbumSortDefaultRetryButton, Localization.Get("library.albumSort.default.retry"));
        suppressAlbumSortSelection = true;
        try
        {
            // Reselect after translating: ComboBox caches its selected text.
            AlbumSortSelector.SelectedItem = null;
            foreach (var item in AlbumSortSelector.Items.OfType<ComboBoxItem>())
                item.Content = Localization.Get("library.albumSort." + (item.Tag as string));
            FitSelectorToOptions(AlbumSortSelector);
        }
        finally { suppressAlbumSortSelection = false; }
        ApplyAlbumSort();
    }

    private void ApplyAlbumSort()
    {
        var vm = viewModel;
        var available = vm?.AlbumSortAvailable == true;
        suppressAlbumSortSelection = true;
        try
        {
            AlbumSortSelector.IsEnabled = available;
            // Loading/error/legacy/remote cards do not have this ordering. Keep
            // the latent preference in the VM, not a misleading selected label.
            AlbumSortSelector.SelectedItem = available ? AlbumSortSelector.Items.OfType<ComboBoxItem>()
                .FirstOrDefault(item => item.Tag is string option && option == vm!.AlbumSortOption) : null;
        }
        finally { suppressAlbumSortSelection = false; }
        AlbumSortSummary.Text = AlbumSortSelector.SelectedItem is ComboBoxItem choice
            ? choice.Content?.ToString() : AlbumSortLabel.Text;
        AlbumSortDefaultSaveButton.IsEnabled = vm?.CanSaveAlbumSortDefault == true;
        AlbumSortDefaultRetryButton.IsEnabled = vm?.CanRefreshAlbumSortDefault == true;
        AlbumSortDefaultRetryButton.Visibility = vm is not null &&
            (!vm.AlbumSortDefaultLoaded || vm.AlbumSortDefaultUnconfirmed) ? Visibility.Visible : Visibility.Collapsed;
        AlbumSortDefaultStatusText.Text = vm?.AlbumSortDefaultBusy == true
            ? Localization.Get("library.albumSort.default.saving")
            : vm?.AlbumSortDefaultUnconfirmed == true
                ? Localization.Get("library.albumSort.default.unconfirmed")
                : vm?.AlbumSortDefaultLoaded != true
                    ? Localization.Get("library.albumSort.default.unavailable")
                    : !vm.AlbumSortDefaultWritable
                        ? Localization.Get("library.albumSort.default.unsupported")
                        : vm.AlbumSortDefaultConfigured
                            ? Localization.Format("library.albumSort.default.configured",
                                ("order", Localization.Get("library.albumSort." + vm.AlbumSortDefaultOption)))
                            : Localization.Get("library.albumSort.default.notConfigured");
    }

    private void ApplyAlbumYears()
    {
        var vm = viewModel;
        var visible = vm is { IsAlbumYearView: true, IsLyricsVisible: false, IsMultiSelect: false };
        AlbumYearPanel.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        if (!visible) AlbumYearStatusText.Visibility = Visibility.Collapsed;
        ApplyAlbumSort(); // Clear/disable even when the local panel is hidden.
        if (!visible || vm is null) return;
        var available = vm.AlbumYearFilterAvailable;
        AlbumYearSelector.IsEnabled = available;
        var options = vm.AlbumYearOptions;
        var language = Localization.Resolved + ":" + Localization.Culture.Name;
        suppressAlbumYearSelection = true;
        try
        {
            if (!ReferenceEquals(displayedAlbumYearOptions, options) || displayedAlbumYearLanguage != language)
            {
                AlbumYearSelector.Items.Clear();
                foreach (var option in options)
                {
                    var key = option.Year is null ? "library.albumYears.all"
                        : option.Year == 0 ? "library.albumYears.unknown" : "library.albumYears.year";
                    AlbumYearSelector.Items.Add(new ComboBoxItem
                    {
                        Tag = option,
                        Content = Localization.Format(key,
                            ("year", option.Year?.ToString("0", Localization.Culture) ?? string.Empty),
                            ("count", option.AlbumCount.ToString("N0", Localization.Culture))),
                    });
                }
                displayedAlbumYearOptions = options;
                displayedAlbumYearLanguage = language;
                FitSelectorToOptions(AlbumYearSelector);
            }
            AlbumYearSelector.SelectedItem = available ? AlbumYearSelector.Items.OfType<ComboBoxItem>()
                .FirstOrDefault(item => item.Tag is AlbumYearOption option && option.Year == vm.SelectedAlbumYear) : null;
        }
        finally { suppressAlbumYearSelection = false; }

        if (available)
        {
            CountLabel.Text = Localization.Format("library.albumYears.count",
                ("shown", vm.TotalCount.ToString("N0", Localization.Culture)),
                ("total", vm.AlbumYearTotalCount.ToString("N0", Localization.Culture)));
            AlbumYearStatusText.Text = vm.TotalCount == 0 && vm.SelectedAlbumYear is not null
                ? Localization.Get("library.albumYears.noMatches") : string.Empty;
        }
        else
        {
            AlbumYearStatusText.Text = vm.AlbumYearFilterState switch
            {
                "loading" => Localization.Get("library.albumYears.loading"),
                "unavailable" => Localization.Get("library.albumYears.unavailable"),
                "error" => Localization.Get("library.albumYears.error"),
                _ => Localization.Get("library.empty.notReady"),
            };
        }
        AlbumYearStatusText.Visibility = AlbumYearStatusText.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void AlbumYearSelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        if (suppressAlbumYearSelection || viewModel?.AlbumYearFilterAvailable != true) return;
        if (AlbumYearSelector.SelectedItem is ComboBoxItem { Tag: AlbumYearOption option })
            viewModel.SetAlbumYearFilter(option.Year);
    }

    private void AlbumSortSelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        if (suppressAlbumSortSelection || viewModel?.AlbumSortAvailable != true) return;
        if (AlbumSortSelector.SelectedItem is ComboBoxItem { Tag: string option })
            viewModel.SetAlbumSortOption(option);
    }

    private async void SaveAlbumSortDefault(object sender, RoutedEventArgs args)
    {
        if (viewModel?.CanSaveAlbumSortDefault != true) return;
        await viewModel.SaveAlbumSortDefaultAsync();
    }

    private async void RetryAlbumSortDefault(object sender, RoutedEventArgs args)
    {
        if (viewModel?.CanRefreshAlbumSortDefault != true) return;
        await viewModel.RefreshAlbumSortDefaultAsync();
    }
}
