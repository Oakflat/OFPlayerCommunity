using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using OFPlayer.WinUI.Core.Scraper;
using OFPlayer_WinUI.Models;
using OFPlayer_WinUI.Services;
using OFPlayer_WinUI.ViewModels;
using Windows.Storage.Pickers;

namespace OFPlayer_WinUI.Views;

public sealed partial class ArtistProfileBannerView : UserControl
{
    private MainViewModel? model;
    private string? artistKey;
    private string artistName = "";
    private string? sampleTrackId;
    private ArtistProfile? displayed;
    private IReadOnlyDictionary<string, ScraperProviderDescriptor> sources =
        new Dictionary<string, ScraperProviderDescriptor>();
    private bool expanded;
    private bool busy;

    public ArtistProfileBannerView() => InitializeComponent();

    internal void ShowArtist(MainViewModel owner, string key, string name, TrackQueryRow? sample)
    {
        if (artistKey != key || model != owner)
        {
            artistKey = key;
            model = owner;
            sampleTrackId = null;
            displayed = null;
            expanded = false;
            ActionError.IsOpen = false;
            ActionError.Visibility = Visibility.Collapsed;
            _ = ArtworkLoader.ApplyAsync(SampleImage, null);
        }
        artistName = name;
        Monogram.Text = string.IsNullOrWhiteSpace(name) ? "♪" : StringInfo.GetNextTextElement(name);
        ApplyProfile(owner.CachedArtistProfile(key));
        if (sample is not null && sampleTrackId != sample.Id)
        {
            sampleTrackId = sample.Id;
            _ = ShowSampleAsync(owner, key, sample);
        }
    }

    internal void SetSources(IReadOnlyDictionary<string, ScraperProviderDescriptor> providers)
    {
        sources = providers;
        ApplySource();
    }

    internal void ApplyStrings()
    {
        var text = Localization.GetScraper;
        ScrapeButtonLabel.Text = text("pick");
        LocalPhotoButtonLabel.Text = text("localPhoto");
        ResetButtonLabel.Text = text("reset");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(ScrapeButton, ScrapeButtonLabel.Text);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(LocalPhotoButton, LocalPhotoButtonLabel.Text);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(ResetButton, ResetButtonLabel.Text);
        ActionError.Message = text("operationFailed");
        ApplyBiography();
        ApplySource();
    }

    internal void ApplyProfile(ArtistProfile? profile)
    {
        if (!string.Equals(displayed?.Bio, profile?.Bio, StringComparison.Ordinal)) expanded = false;
        displayed = profile;
        var hasAvatar = !string.IsNullOrWhiteSpace(profile?.AvatarPath);
        AvatarImage.Visibility = hasAvatar ? Visibility.Visible : Visibility.Collapsed;
        _ = ArtworkLoader.ApplyAsync(AvatarImage, profile?.AvatarPath);
        var banner = profile?.BannerPath;
        BannerStrip.Visibility = string.IsNullOrWhiteSpace(banner) ? Visibility.Collapsed : Visibility.Visible;
        _ = ArtworkLoader.ApplyAsync(BannerImage, banner);

        TagChips.Children.Clear();
        var tags = profile is null ? Array.Empty<string>()
            : profile.Genres.Prepend(profile.Country).Where(tag => !string.IsNullOrWhiteSpace(tag))
                .Distinct(StringComparer.OrdinalIgnoreCase).Take(6).ToArray();
        foreach (var tag in tags)
        {
            var chipText = WindowTheme.Brush(new TextBlock { Text = tag, FontSize = 11 },
                "Foreground", "TextFillColorSecondaryBrush");
            var chip = WindowTheme.Brush(new Border
            {
                Padding = new Thickness(8, 2, 8, 3),
                CornerRadius = new CornerRadius(10),
                Child = chipText,
            }, "Background", "ControlFillColorSecondaryBrush");
            TagChips.Children.Add(chip);
        }
        TagChips.Visibility = tags.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        BioText.Text = profile?.Bio ?? "";
        ApplyBiography();
        ApplySource();
        UpdateActions();
    }

    private async Task ShowSampleAsync(MainViewModel owner, string key, TrackQueryRow sample)
    {
        var path = !string.IsNullOrWhiteSpace(sample.ArtworkPath)
            ? sample.ArtworkPath : await owner.LoadRowArtworkAsync(sample.Id);
        if (model == owner && artistKey == key && sample.Id == sampleTrackId)
            await ArtworkLoader.ApplyAsync(SampleImage, path);
    }

    private void ApplySource()
    {
        var providers = displayed?.Attributions.Values.Select(item => item.Provider) ?? [];
        if (displayed?.SourceProvider is { } provider) providers = providers.Prepend(provider);
        var names = providers.Distinct(StringComparer.Ordinal).Select(id => ScraperCandidateOption.ProviderName(id, sources));
        var label = string.Join(" · ", names);
        SourceText.Text = label.Length == 0 ? "" : Localization.FormatScraper("source", label);
        SourceText.Visibility = label.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ApplyBiography()
    {
        BioScroll.Visibility = string.IsNullOrWhiteSpace(BioText.Text) ? Visibility.Collapsed : Visibility.Visible;
        BioText.MaxLines = expanded ? 0 : 3;
        BioText.TextTrimming = expanded ? TextTrimming.None : TextTrimming.CharacterEllipsis;
        BioScroll.VerticalScrollBarVisibility = expanded ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled;
        BioToggle.Content = Localization.GetScraper(expanded ? "less" : "more");
        UpdateBioToggle();
    }

    private void OnBioTrimmed(TextBlock sender, IsTextTrimmedChangedEventArgs args) => UpdateBioToggle();

    private void UpdateBioToggle()
    {
        if (BioToggle is not null)
            BioToggle.Visibility = BioScroll.Visibility == Visibility.Visible && (expanded || BioText.IsTextTrimmed)
                ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ToggleBiography(object sender, RoutedEventArgs args)
    {
        expanded = !expanded;
        ApplyBiography();
        if (!expanded) BioScroll.ChangeView(null, 0, null, true);
    }

    private void UpdateActions()
    {
        var enabled = !busy && model?.IsConnected == true && artistKey is not null && CatalogNames.IsKnown(artistName);
        ScrapeButton.IsEnabled = LocalPhotoButton.IsEnabled = ResetButton.IsEnabled = enabled;
        ResetButton.Visibility = displayed is null ? Visibility.Collapsed : Visibility.Visible;
        ActionProgress.IsActive = busy;
        ActionProgress.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void OpenScraper(object sender, RoutedEventArgs args)
    {
        if (model is not { } owner || artistKey is not { } key || XamlRoot is not { } root) return;
        await RunAsync(key, () => MetadataScraperDialog.ShowArtistAsync(root, owner, key, artistName));
    }

    private async void PickPhoto(object sender, RoutedEventArgs args)
    {
        if (model is not { } owner || artistKey is not { } key) return;
        var name = artistName;
        await RunAsync(key, async () =>
        {
            var picker = new FileOpenPicker { SuggestedStartLocation = PickerLocationId.PicturesLibrary, ViewMode = PickerViewMode.Thumbnail };
            foreach (var suffix in new[] { ".jpg", ".jpeg", ".png", ".webp" }) picker.FileTypeFilter.Add(suffix);
            var handle = PickerHost.MainWindowHandle;
            if (handle != IntPtr.Zero) WinRT.Interop.InitializeWithWindow.Initialize(picker, handle);
            var file = await picker.PickSingleFileAsync();
            if (file is not null && model == owner && artistKey == key)
                await owner.ApplyArtistProfileAsync(key, name, localAvatarPath: file.Path);
        });
    }

    private async void ResetProfile(object sender, RoutedEventArgs args)
    {
        if (model is { } owner && artistKey is { } key)
            await RunAsync(key, () => owner.ClearArtistProfileAsync(key));
    }

    private async Task RunAsync(string key, Func<Task> action)
    {
        if (busy) return;
        busy = true;
        ActionError.IsOpen = false;
        ActionError.Visibility = Visibility.Collapsed;
        UpdateActions();
        try { await action(); }
        catch (Exception)
        {
            if (artistKey == key)
            {
                ActionError.Visibility = Visibility.Visible;
                ActionError.IsOpen = true;
            }
        }
        finally
        {
            busy = false;
            UpdateActions();
        }
    }
}
