using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using OFPlayer.WinUI.Core.Scraper;
using OFPlayer_WinUI.Services;

namespace OFPlayer_WinUI.Views;

internal sealed class ScraperProviderSettingsRow
{
    private readonly TextBlock capabilityText = new() { TextWrapping = TextWrapping.Wrap, FontSize = 12 };
    private readonly TextBlock keyBadge = new() { FontSize = 12 };
    private readonly TextBlock clientIdBadge = new() { FontSize = 12 };
    private readonly TextBlock secretBadge = new() { FontSize = 12 };
    private readonly ToggleSwitch enabled = new() { MinWidth = 0, VerticalAlignment = VerticalAlignment.Center };
    private readonly Button up = new() { Width = 30, Height = 30, Padding = new Thickness(0), Content = new FontIcon { Glyph = "\uE70E", FontSize = 11 } };
    private readonly Button down = new() { Width = 30, Height = 30, Padding = new Thickness(0), Content = new FontIcon { Glyph = "\uE70D", FontSize = 11 } };
    private readonly Button save = new() { IsEnabled = false };
    private readonly Button clear = new();
    private readonly TextBox clientId = new() { MaxLength = 2048 };
    private readonly PasswordBox key = new() { MaxLength = 2048 };
    private readonly Func<object, Task> savePatch;
    private PublicProviderConfig? current;
    private bool busy;
    private bool updating;

    internal ScraperProviderDescriptor Descriptor { get; }
    internal Border View { get; }
    private bool UsesClientCredentials => Descriptor.KeyFields.Contains("clientSecret");

    internal ScraperProviderSettingsRow(ScraperProviderDescriptor descriptor, Func<object, Task> savePatch,
        Func<string, int, Task> move)
    {
        Descriptor = descriptor;
        this.savePatch = savePatch;

        var body = new StackPanel { Spacing = 8 };
        var heading = new Grid { ColumnSpacing = 8 };
        heading.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        heading.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var name = new TextBlock
        {
            Text = descriptor.DisplayName,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap,
        };
        var labels = new StackPanel { Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        labels.Children.Add(name);
        labels.Children.Add(WindowTheme.Brush(capabilityText, "Foreground", "TextFillColorSecondaryBrush"));
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        actions.Children.Add(enabled);
        actions.Children.Add(up);
        actions.Children.Add(down);
        Grid.SetColumn(actions, 1);
        heading.Children.Add(labels);
        heading.Children.Add(actions);
        body.Children.Add(heading);

        if (descriptor.RequiresKey)
        {
            var fields = new Grid { ColumnSpacing = 8, RowSpacing = 4 };
            fields.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            fields.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            fields.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            if (UsesClientCredentials)
            {
                fields.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                AddCredentialField(fields, clientIdBadge, clientId, 0);
                AddCredentialField(fields, secretBadge, key, 1);
                clientId.TextChanged += (_, _) => ApplySaveState();
            }
            else AddCredentialField(fields, keyBadge, key, 0);
            body.Children.Add(fields);
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            buttons.Children.Add(save);
            buttons.Children.Add(clear);
            body.Children.Add(buttons);
            key.PasswordRevealMode = PasswordRevealMode.Hidden;
            key.PasswordChanged += (_, _) => ApplySaveState();
            save.Click += SaveClicked;
            clear.Click += ClearClicked;
        }

        var frame = new Border
        {
            Padding = new Thickness(14, 12, 14, 12),
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            Child = body,
        };
        WindowTheme.Brush(frame, "BorderBrush", "CardStrokeColorDefaultBrush");
        View = WindowTheme.Brush(frame, "Background", "CardBackgroundFillColorSecondaryBrush");
        up.Click += async (_, _) => await move(descriptor.Id, -1);
        down.Click += async (_, _) => await move(descriptor.Id, 1);
        enabled.Toggled += async (_, _) =>
        {
            if (!updating && !busy && current is { } saved && saved.Enabled != enabled.IsOn)
                await savePatch(new { descriptor.Id, enabled = enabled.IsOn });
        };
        ApplyStrings();
    }

    private static void AddCredentialField(Grid row, TextBlock status, Control input, int column)
    {
        var badge = WindowTheme.Brush(new Border
        {
            Child = status,
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(7, 3, 7, 3),
            HorizontalAlignment = HorizontalAlignment.Left,
        }, "Background", "ControlFillColorSecondaryBrush");
        Grid.SetColumn(badge, column);
        Grid.SetColumn(input, column);
        Grid.SetRow(input, 1);
        row.Children.Add(badge);
        row.Children.Add(input);
    }

    internal void ApplyStrings()
    {
        var text = Localization.GetScraper;
        var capabilities = Descriptor.Capabilities.Select(capability => capability switch
        {
            "artistAvatar" or "artistBio" or "artistBanner" => "artist",
            "albumCover" => "cover",
            "albumMetadata" or "trackMetadata" => "metadata",
            "lyrics" => "lyrics",
            _ => null,
        }).OfType<string>().Distinct().Select(text).ToList();
        capabilities.Add(text(Descriptor.RequiresKey ? "apiKey" : "free"));
        capabilityText.Text = string.Join(" · ", capabilities);
        enabled.OnContent = text("on");
        enabled.OffContent = text("off");
        AutomationProperties.SetName(enabled, Descriptor.DisplayName);
        var upLabel = Localization.FormatScraper("priorityUp", Descriptor.DisplayName);
        var downLabel = Localization.FormatScraper("priorityDown", Descriptor.DisplayName);
        AutomationProperties.SetName(up, upLabel);
        AutomationProperties.SetName(down, downLabel);
        ToolTipService.SetToolTip(up, upLabel);
        ToolTipService.SetToolTip(down, downLabel);
        save.Content = text("saveKey");
        clear.Content = text("clear");
        key.PlaceholderText = text(UsesClientCredentials ? "clientSecret" : "apiKey");
        clientId.PlaceholderText = text("clientId");
        AutomationProperties.SetName(key, key.PlaceholderText);
        AutomationProperties.SetName(clientId, clientId.PlaceholderText);
        ApplyBadges();
    }

    internal void Apply(PublicProviderConfig config, bool isBusy, bool canMoveUp, bool canMoveDown)
    {
        updating = true;
        current = config;
        busy = isBusy;
        enabled.IsOn = config.Enabled;
        enabled.IsEnabled = key.IsEnabled = clientId.IsEnabled = !busy;
        up.IsEnabled = canMoveUp && !busy;
        down.IsEnabled = canMoveDown && !busy;
        clear.IsEnabled = !busy && (config.HasApiKey || config.HasClientId || config.HasClientSecret);
        ApplySaveState();
        ApplyBadges();
        updating = false;
    }

    private void ApplyBadges()
    {
        keyBadge.Text = Badge("apiKey", current?.HasApiKey == true);
        clientIdBadge.Text = Badge("clientId", current?.HasClientId == true);
        secretBadge.Text = Badge("clientSecret", current?.HasClientSecret == true);
    }

    private static string Badge(string field, bool configured) => Localization.FormatScraper("credentialState",
        Localization.GetScraper(field), Localization.GetScraper(configured ? "configured" : "notSet"));

    private void ApplySaveState() => save.IsEnabled = !busy &&
        (key.Password.Length > 0 || UsesClientCredentials && !string.IsNullOrWhiteSpace(clientId.Text));

    private async void SaveClicked(object sender, RoutedEventArgs args)
    {
        var patch = new Dictionary<string, object> { ["id"] = Descriptor.Id };
        if (key.Password.Length > 0) patch[UsesClientCredentials ? "clientSecret" : "apiKey"] = key.Password;
        if (UsesClientCredentials && !string.IsNullOrWhiteSpace(clientId.Text)) patch["clientId"] = clientId.Text.Trim();
        if (patch.Count == 1) return;
        ClearInputs();
        await savePatch(patch);
    }

    private async void ClearClicked(object sender, RoutedEventArgs args)
    {
        ClearInputs();
        await savePatch(UsesClientCredentials
            ? new { Descriptor.Id, clearClientId = true, clearClientSecret = true }
            : (object)new { Descriptor.Id, clearApiKey = true });
    }

    internal void ClearInputs()
    {
        key.Password = string.Empty;
        clientId.Text = string.Empty;
    }
}
