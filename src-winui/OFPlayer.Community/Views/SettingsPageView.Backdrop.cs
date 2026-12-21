using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using OFPlayer_WinUI.Services;
using OFPlayer.WinUI.Core.Appearance;

namespace OFPlayer_WinUI.Views;

/// <summary>
/// Community Edition content background card: supports Plain, Deep Acrylic, and Cover artwork wash.
/// Commercial custom image backdrops and plan previews are excluded.
/// </summary>
public sealed partial class SettingsPageView
{
    private static readonly string[] CommunityBackdropKinds =
    [
        ContentBackdrop.Plain,
        ContentBackdrop.DeepAcrylic,
        ContentBackdrop.Cover,
    ];

    private TextBlock? trackFormatTitle;
    private TextBlock? trackFormatHint;
    private ToggleSwitch? trackFormatSwitch;

    private ContentBackdrop ChosenBackdrop
    {
        get
        {
            var saved = viewModel?.ContentBackdrop ?? ContentBackdrop.Default;
            return saved.Kind == ContentBackdrop.Image ? saved with { Kind = ContentBackdrop.Cover } : saved;
        }
    }

    private void ApplyBackdropStrings()
    {
        ApplyTrackFormatStrings();
        ApplyScraperSettingsStrings();
        var text = Localization.Get;
        BackdropTitle.Text = text("settings.appearance.backdrop");
        BackdropHint.Text = text("settings.appearance.backdrop.hint");
        BackdropKindLabel.Text = text("settings.appearance.backdrop.kind");
        BackdropStrengthLabel.Text = text("settings.appearance.backdrop.strength");
        BackdropBarLabel.Text = text("settings.appearance.backdrop.bar");
        BackdropBarHint.Text = text("settings.appearance.backdrop.bar.hint");
        AutomationProperties.SetName(BackdropKindSelector, BackdropKindLabel.Text);
        AutomationProperties.SetName(BackdropStrengthSlider, BackdropStrengthLabel.Text);
        AutomationProperties.SetName(BackdropBarSlider, BackdropBarLabel.Text);

        if (BackdropKindSelector.Items.Count == 0)
        {
            foreach (var kind in CommunityBackdropKinds)
                BackdropKindSelector.Items.Add(new ComboBoxItem { Tag = kind });
        }
        foreach (var item in BackdropKindSelector.Items.OfType<ComboBoxItem>())
        {
            var kind = (string)item.Tag;
            var key = $"settings.appearance.backdrop.kind.{kind}";
            var name = Localization.TryGetCommunity(key, out var translated) ? translated : text(key);
            item.Content = name;
            AutomationProperties.SetName(item, name);
        }
        BackdropKindSelector.SelectedIndex = -1;
    }

    private void ApplyTrackFormatStrings()
    {
        if (trackFormatSwitch is null &&
            AppearanceTab.Content is ScrollViewer { Content: Grid grid } &&
            grid.Children.OfType<StackPanel>().FirstOrDefault() is { } cards)
        {
            var title = new TextBlock { Style = (Style)Resources["SettingsCardTitle"] };
            var hint = new TextBlock { Style = (Style)Resources["SettingsNote"] };
            var labels = new StackPanel { Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
            labels.Children.Add(title);
            labels.Children.Add(hint);
            var toggle = new ToggleSwitch { MinWidth = 0, VerticalAlignment = VerticalAlignment.Center };
            var row = new Grid { ColumnSpacing = 16 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Grid.SetColumn(toggle, 1);
            row.Children.Add(labels);
            row.Children.Add(toggle);
            var card = new SettingsCard { Icon = "AudioMetadata", Body = row };
            var index = cards.Children.IndexOf(BackdropCard);
            cards.Children.Insert(index >= 0 ? index + 1 : cards.Children.Count, card);
            trackFormatTitle = title;
            trackFormatHint = hint;
            trackFormatSwitch = toggle;
            toggle.Toggled += TrackFormatToggled;
        }
        if (trackFormatSwitch is { } toggleSwitch && trackFormatTitle is { } titleBlock && trackFormatHint is { } hintBlock)
        {
            var label = Localization.GetCommunity("settings.appearance.trackFormat");
            var note = Localization.GetCommunity("settings.appearance.trackFormat.hint");
            titleBlock.Text = label;
            hintBlock.Text = note;
            AutomationProperties.SetName(toggleSwitch, label);
            AutomationProperties.SetHelpText(toggleSwitch, note);
            toggleSwitch.OnContent = Localization.GetCommunity("settings.appearance.trackFormat.on");
            toggleSwitch.OffContent = Localization.GetCommunity("settings.appearance.trackFormat.off");
        }
    }

    private async void TrackFormatToggled(object sender, RoutedEventArgs args)
    {
        if (!updating && viewModel is { } model && sender is ToggleSwitch toggle)
            await model.SetShowTrackFormatColumnAsync(toggle.IsOn);
    }

    private void ApplyBackdrop()
    {
        ApplyScraperSettings();
        if (viewModel is null || BackdropKindSelector.Items.Count == 0) return;
        var text = Localization.Get;
        if (trackFormatSwitch is not null)
        {
            trackFormatSwitch.IsOn = viewModel.ShowTrackFormatColumn;
            trackFormatSwitch.IsEnabled = viewModel.IsConnected;
        }
        var chosen = ChosenBackdrop;
        var kindIndex = Array.IndexOf(CommunityBackdropKinds, chosen.Kind);
        BackdropKindSelector.SelectedIndex = kindIndex >= 0 ? kindIndex : 0;

        BackdropKindHint.Text = chosen.Kind switch
        {
            ContentBackdrop.Cover => text("settings.appearance.backdrop.kind.cover.hint"),
            ContentBackdrop.DeepAcrylic => Localization.GetCommunity("settings.appearance.backdrop.kind.deep-acrylic.hint"),
            _ => string.Empty,
        };
        BackdropKindHint.Visibility = BackdropKindHint.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        BackdropStrengthRow.Visibility = chosen.Kind == ContentBackdrop.Plain ? Visibility.Collapsed : Visibility.Visible;
        BackdropStrengthSlider.Value = chosen.Strength;
        BackdropStrengthValue.Text = $"{chosen.Strength}%";
        BackdropBarSlider.Value = chosen.BarClarity;
        BackdropBarValue.Text = $"{chosen.BarClarity}%";
    }

    private void ApplyBackdropOnly()
    {
        if (updating) return;
        updating = true;
        try { ApplyBackdrop(); }
        finally { updating = false; }
    }

    private async void BackdropKindChanged(object sender, SelectionChangedEventArgs args)
    {
        if (updating || viewModel is null || BackdropKindSelector.SelectedItem is not ComboBoxItem { Tag: string kind }) return;
        var chosen = ChosenBackdrop;
        if (kind == chosen.Kind) return;
        await viewModel.ChooseContentBackdropAsync(chosen with { Kind = kind });
    }

    private void BackdropStrengthChanged(object sender, RangeBaseValueChangedEventArgs args)
    {
        var strength = (int)Math.Round(args.NewValue);
        if (BackdropStrengthValue is not null) BackdropStrengthValue.Text = $"{strength}%";
        if (updating || viewModel is null) return;
        _ = viewModel.ChooseContentBackdropAsync(ChosenBackdrop with { Strength = strength });
    }

    private void BackdropBarChanged(object sender, RangeBaseValueChangedEventArgs args)
    {
        var clarity = (int)Math.Round(args.NewValue);
        if (BackdropBarValue is not null) BackdropBarValue.Text = $"{clarity}%";
        if (updating || viewModel is null) return;
        _ = viewModel.ChooseContentBackdropAsync(ChosenBackdrop with { BarClarity = clarity });
    }
}
