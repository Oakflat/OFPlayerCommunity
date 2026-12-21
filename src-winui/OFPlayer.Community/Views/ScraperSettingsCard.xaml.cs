using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using OFPlayer.WinUI.Core;
using OFPlayer.WinUI.Core.Scraper;
using OFPlayer_WinUI.Services;
using OFPlayer_WinUI.ViewModels;

namespace OFPlayer_WinUI.Views;

public sealed partial class ScraperSettingsCard : UserControl
{
    private MainViewModel? model;
    private PublicScraperConfig? config;
    private readonly Dictionary<string, ScraperProviderSettingsRow> rows = new(StringComparer.Ordinal);
    private bool connected;
    private bool busy;
    private bool updating;
    private bool proxyEdited;
    private int attachmentRevision;
    private string? errorKey;
    private ScraperCacheResult? cleared;

    public ScraperSettingsCard()
    {
        InitializeComponent();
        Unloaded += (_, _) =>
        {
            foreach (var row in rows.Values) row.ClearInputs();
            ProxyUrl.Text = config?.Proxy.Url ?? "";
            proxyEdited = false;
        };
    }

    internal void Attach(MainViewModel? next)
    {
        var nextConnected = next?.IsConnected == true;
        if (model == next && connected == nextConnected) return;
        model = next;
        connected = nextConnected;
        attachmentRevision++;
        config = null;
        rows.Clear();
        ProviderRows.Children.Clear();
        cleared = null;
        ShowError(null);
        Card.IsEnabled = connected;
        ApplyConfig();
        if (connected && Card.IsExpanded) _ = LoadAsync();
    }

    internal void ApplyStrings()
    {
        updating = true;
        var text = Localization.GetScraper;
        CardTitle.Text = text("settings");
        CardHint.Text = text("settingsHint");
        EnabledLabel.Text = text("enabled");
        AutoFetchLabel.Text = text("autoFetch");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(EnabledSwitch, EnabledLabel.Text);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(AutoFetchSwitch, AutoFetchLabel.Text);
        EnabledSwitch.OnContent = AutoFetchSwitch.OnContent = text("on");
        EnabledSwitch.OffContent = AutoFetchSwitch.OffContent = text("off");
        LanguageLabel.Text = text("language");
        ProxyLabel.Text = text("proxy");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(LanguageBox, LanguageLabel.Text);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(ProxyBox, ProxyLabel.Text);
        ProxyUrl.Header = text("proxyUrl");
        ApplyProxy.Content = text("apply");
        ProviderLabel.Text = text("providers");
        ClearCacheButton.Content = text("clearCache");
        SetOptions(LanguageBox, [("auto", text("auto")), ("zh-CN", "简体中文"), ("en", "English"),
            ("ja", "日本語"), ("fr", "Français"), ("de", "Deutsch")]);
        SetOptions(ProxyBox, [("system", text("system")), ("direct", text("direct")), ("custom", text("custom"))]);
        foreach (var row in rows.Values) row.ApplyStrings();
        ShowError(errorKey);
        ShowCleared();
        updating = false;
        ApplyConfig();
    }

    private static void SetOptions(ComboBox box, (string Key, string Label)[] options)
    {
        var selected = Selection(box);
        box.Items.Clear();
        foreach (var (key, label) in options) box.Items.Add(new ComboBoxItem { Tag = key, Content = label });
        Select(box, selected);
    }

    private static string? Selection(ComboBox box) => (box.SelectedItem as ComboBoxItem)?.Tag as string;

    private static void Select(ComboBox box, string? key) =>
        box.SelectedItem = box.Items.OfType<ComboBoxItem>().FirstOrDefault(item => (string)item.Tag == key);

    private async void OnExpanding(Expander sender, ExpanderExpandingEventArgs args) => await LoadAsync();

    private async Task LoadAsync()
    {
        if (busy || model is not { IsConnected: true } owner || config is not null) return;
        var revision = attachmentRevision;
        await RunAsync(async () =>
        {
            var descriptors = await owner.ListScraperProvidersAsync();
            var result = await owner.GetScraperConfigAsync(refresh: true);
            if (revision != attachmentRevision) return;
            foreach (var descriptor in descriptors)
                rows.Add(descriptor.Id, new ScraperProviderSettingsRow(descriptor, SaveProviderAsync, MoveProviderAsync));
            config = result;
        }, "unavailable");
    }

    private void ApplyConfig()
    {
        updating = true;
        SettingsFields.IsHitTestVisible = config is not null && !busy;
        EnabledSwitch.IsEnabled = AutoFetchSwitch.IsEnabled = LanguageBox.IsEnabled = ProxyBox.IsEnabled =
            ProxyUrl.IsEnabled = ApplyProxy.IsEnabled = ClearCacheButton.IsEnabled = config is not null && !busy;
        BusyRing.IsActive = busy;
        BusyRing.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        if (config is { } current)
        {
            EnabledSwitch.IsOn = current.Enabled;
            AutoFetchSwitch.IsOn = current.AutoFetchArtistAvatars;
            Select(LanguageBox, current.PreferredLanguage);
            if (!proxyEdited)
            {
                Select(ProxyBox, current.Proxy.Mode);
                ProxyUrl.Text = current.Proxy.Url ?? "";
            }
            var ordered = OrderedProviders();
            var enabledCount = ordered.Count(provider => provider.Enabled);
            ProviderCount.Text = $"{enabledCount} / {ordered.Length}";
            var orderedRows = new List<Border>();
            for (var index = 0; index < ordered.Length; index++)
            {
                var provider = ordered[index];
                if (!rows.TryGetValue(provider.Id, out var row)) continue;
                row.Apply(provider, busy, index > 0, index + 1 < ordered.Length);
                orderedRows.Add(row.View);
            }
            if (!ProviderRows.Children.SequenceEqual(orderedRows))
            {
                ProviderRows.Children.Clear();
                foreach (var row in orderedRows) ProviderRows.Children.Add(row);
            }
        }
        UpdateProxyVisibility();
        updating = false;
    }

    private PublicProviderConfig[] OrderedProviders() => config?.Providers
        .OrderBy(provider => provider.Priority)
        .ThenBy(provider => rows.TryGetValue(provider.Id, out var row) ? row.Descriptor.DefaultPriority : ushort.MaxValue)
        .ToArray() ?? [];

    private async Task RunAsync(Func<Task> operation, string failureKey)
    {
        if (busy) return;
        busy = true;
        ShowError(null);
        ApplyConfig();
        try { await operation(); }
        catch (HostCommandException error) when (error.Message == "Invalid custom proxy URL")
        {
            ShowError("proxyError");
        }
        catch (Exception)
        {
            // Native and transport errors are never surfaced verbatim in credential settings.
            ShowError(failureKey);
        }
        finally
        {
            busy = false;
            ApplyConfig();
        }
        if (config is null && connected && Card.IsExpanded && errorKey is null) await LoadAsync();
    }

    private async Task SaveAsync(object patch, bool proxy = false)
    {
        if (updating || config is null || model is not { IsConnected: true } owner) return;
        var revision = attachmentRevision;
        await RunAsync(async () =>
        {
            var result = await owner.SaveScraperConfigAsync(patch);
            if (revision != attachmentRevision) return;
            config = result;
            if (proxy) proxyEdited = false;
        }, "saveFailed");
    }

    private async void EnabledChanged(object sender, RoutedEventArgs args)
    {
        if (config is not null && config.Enabled != EnabledSwitch.IsOn)
            await SaveAsync(new { enabled = EnabledSwitch.IsOn });
    }

    private async void AutoFetchChanged(object sender, RoutedEventArgs args)
    {
        if (config is not null && config.AutoFetchArtistAvatars != AutoFetchSwitch.IsOn)
            await SaveAsync(new { autoFetchArtistAvatars = AutoFetchSwitch.IsOn });
    }

    private async void LanguageChanged(object sender, SelectionChangedEventArgs args)
    {
        if (Selection(LanguageBox) is { } language && config?.PreferredLanguage != language)
            await SaveAsync(new { preferredLanguage = language });
    }

    private void ProxyChanged(object sender, SelectionChangedEventArgs args)
    {
        if (updating) return;
        proxyEdited = true;
        UpdateProxyVisibility();
    }

    private void ProxyUrlChanged(object sender, TextChangedEventArgs args)
    {
        if (!updating) proxyEdited = true;
    }

    private void UpdateProxyVisibility() =>
        ProxyUrl.Visibility = Selection(ProxyBox) == "custom" ? Visibility.Visible : Visibility.Collapsed;

    private async void ApplyProxyClicked(object sender, RoutedEventArgs args)
    {
        if (Selection(ProxyBox) is not { } mode) return;
        await SaveAsync(new { proxy = new { mode, url = mode == "custom" ? ProxyUrl.Text.Trim() : null } }, proxy: true);
    }

    private Task SaveProviderAsync(object patch) => SaveAsync(new { providers = new[] { patch } });

    private Task MoveProviderAsync(string id, int direction)
    {
        var ordered = OrderedProviders();
        var index = Array.FindIndex(ordered, provider => provider.Id == id);
        var next = index + direction;
        if (index < 0 || next < 0 || next >= ordered.Length) return Task.CompletedTask;
        (ordered[index], ordered[next]) = (ordered[next], ordered[index]);
        var providers = ordered.Select((provider, position) => new { provider.Id, priority = 10 * (position + 1) }).ToArray();
        return SaveAsync(new { providers });
    }

    private async void ClearCacheClicked(object sender, RoutedEventArgs args)
    {
        if (model is not { IsConnected: true } owner) return;
        var revision = attachmentRevision;
        await RunAsync(async () =>
        {
            var result = await owner.ClearScraperCacheAsync();
            if (revision != attachmentRevision) return;
            cleared = result;
            ShowCleared();
        }, "operationFailed");
    }

    private void ShowCleared()
    {
        CacheStatus.Text = cleared is { } result
            ? Localization.FormatScraper("cleared", result.ClearedEntries, result.ClearedArtistProfiles) : string.Empty;
        CacheStatus.Visibility = CacheStatus.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ShowError(string? key)
    {
        errorKey = key;
        SettingsError.Message = key is null ? "" : Localization.GetScraper(key);
        SettingsError.Visibility = key is not null ? Visibility.Visible : Visibility.Collapsed;
        SettingsError.IsOpen = key is not null;
    }
}
