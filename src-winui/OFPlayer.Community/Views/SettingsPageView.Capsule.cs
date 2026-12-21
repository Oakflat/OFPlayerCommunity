using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using OFPlayer_WinUI.Services;
using OFPlayer.WinUI.Core.Playback;

namespace OFPlayer_WinUI.Views;

/// <summary>
/// The lyric capsule card. Every change goes to the view model at once, which pushes it
/// to the capsule.
/// </summary>
public sealed partial class SettingsPageView
{
    private (TextBlock Title, TextBlock Hint, ToggleSwitch Toggle)? capsuleLockControls;

    // Swatches match the native capsule palette in CapsuleTheme.
    private static readonly Dictionary<string, Windows.UI.Color> CapsuleAccentSwatches = new()
    {
        ["blue"] = Windows.UI.Color.FromArgb(255, 0x2a, 0x8b, 0xfd),
        ["coral"] = Windows.UI.Color.FromArgb(255, 0xff, 0x6f, 0x61),
        ["teal"] = Windows.UI.Color.FromArgb(255, 0x2e, 0xc4, 0xa6),
        ["amber"] = Windows.UI.Color.FromArgb(255, 0xf2, 0xb0, 0x3d),
        ["lavender"] = Windows.UI.Color.FromArgb(255, 0x9a, 0x86, 0xff),
    };

    private (ComboBox Selector, TextBlock Label, string Field, string[] Options)[] CapsuleSelectors =>
    [
        (CapsuleThemeSelector, CapsuleThemeLabel, "theme", CapsuleAppearance.Themes),
        (CapsuleAccentSelector, CapsuleAccentLabel, "accent", CapsuleAppearance.Accents),
        (CapsuleFontSizeSelector, CapsuleFontSizeLabel, "fontSize", CapsuleAppearance.FontSizes),
        (CapsuleSecondLineSelector, CapsuleSecondLineLabel, "secondLine", CapsuleAppearance.SecondLines),
        (CapsuleAlignSelector, CapsuleAlignLabel, "align", CapsuleAppearance.Aligns),
        (CapsuleWaveSelector, CapsuleWaveLabel, "wave", CapsuleAppearance.Waves),
        (CapsuleWidthSelector, CapsuleWidthLabel, "width", CapsuleAppearance.Widths),
        (CapsuleControlsSelector, CapsuleControlsLabel, "controls", CapsuleAppearance.ControlModes),
        (CapsulePausedSelector, CapsulePausedLabel, "whenPaused", CapsuleAppearance.PausedModes),
    ];

    /// <summary>Opens the appearance tab with the capsule card in view (the capsule's gear button).</summary>
    public void ShowCapsuleSettings()
    {
        SelectTab("appearance");
        CapsuleCard.IsExpanded = true;
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low,
            () => CapsuleCard.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = true, VerticalAlignmentRatio = 0 }));
    }

    /// <summary>Strings for the card; also resets its selectors so they re-read their text.</summary>
    private void ApplyCapsuleStrings()
    {
        var text = Localization.Get;
        var (lockTitle, lockHint, lockToggle) = capsuleLockControls ??= InsertCapsuleLockRow();
        lockTitle.Text = Localization.GetCommunity("settings.appearance.capsule.locked");
        lockHint.Text = Localization.GetCommunity("settings.appearance.capsule.locked.hint");
        lockToggle.OnContent = text("settings.general.on");
        lockToggle.OffContent = text("settings.general.off");
        AutomationProperties.SetName(lockToggle, lockTitle.Text);
        AutomationProperties.SetHelpText(lockToggle, lockHint.Text);
        CapsuleTitle.Text = text("settings.appearance.capsule");
        CapsuleHint.Text = text("settings.appearance.capsule.hint");
        CapsuleAccentHint.Text = text("settings.appearance.capsule.accent.hint");
        CapsuleOpacityLabel.Text = text("settings.appearance.capsule.opacity");
        CapsuleSpinLabel.Text = text("settings.appearance.capsule.spin");
        CapsuleSpinHint.Text = text("settings.appearance.capsule.spin.hint");
        CapsuleSpinToggle.OnContent = text("settings.general.on");
        CapsuleSpinToggle.OffContent = text("settings.general.off");
        CapsuleSecondLineHint.Text = text("settings.appearance.capsule.secondLine.hint");
        CapsuleWaveHint.Text = text("settings.appearance.capsule.wave.hint");
        CapsuleWidthHint.Text = text("settings.appearance.capsule.width.hint");
        CapsuleResetLabel.Text = text("settings.appearance.capsule.reset");
        CapsuleResetHint.Text = text("settings.appearance.capsule.reset.hint");
        CapsuleResetButton.Content = text("settings.appearance.capsule.reset.action");
        AutomationProperties.SetName(CapsuleOpacitySlider, CapsuleOpacityLabel.Text);
        AutomationProperties.SetName(CapsuleSpinToggle, CapsuleSpinLabel.Text);
        AutomationProperties.SetName(CapsuleResetButton, CapsuleResetLabel.Text);

        foreach (var (selector, label, field, options) in CapsuleSelectors)
        {
            label.Text = text($"settings.appearance.capsule.{field}");
            AutomationProperties.SetName(selector, label.Text);
            if (selector.Items.Count == 0)
            {
                foreach (var option in options) selector.Items.Add(new ComboBoxItem { Tag = option });
            }
            foreach (var item in selector.Items.OfType<ComboBoxItem>())
            {
                var option = (string)item.Tag;
                var key = $"settings.appearance.capsule.{field}.{option}";
                var name = Localization.TryGetCommunity(key, out var value) ? value : text(key);
                item.Content = field == "accent" ? CapsuleAccentContent(option, name) : name;
                AutomationProperties.SetName(item, name);
            }
            selector.SelectedIndex = -1;
        }
    }

    private (TextBlock Title, TextBlock Hint, ToggleSwitch Toggle) InsertCapsuleLockRow()
    {
        var panel = (StackPanel)CapsuleCard.Content;
        var resetRow = panel.Children.OfType<Grid>().First(row => row.Children.Contains(CapsuleResetButton));
        var title = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var hint = new TextBlock { Style = (Style)Resources["SettingsNote"] };
        var labels = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        labels.Children.Add(title);
        labels.Children.Add(hint);

        var toggle = new ToggleSwitch { VerticalAlignment = VerticalAlignment.Center, MinWidth = 0 };
        toggle.Toggled += (_, _) =>
        {
            if (!updating && viewModel is { } model)
                _ = model.SetCapsuleAppearanceAsync(model.CapsuleAppearance with { Locked = toggle.IsOn });
        };

        var row = new Grid { ColumnSpacing = 16 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.Children.Add(labels);
        Grid.SetColumn(toggle, 1);
        row.Children.Add(toggle);
        panel.Children.Insert(panel.Children.IndexOf(resetRow), row);
        return (title, hint, toggle);
    }

    private static StackPanel CapsuleAccentContent(string accent, string name)
    {
        // "Follow cover" has no single colour; a warm-to-cool blend stands for it.
        Brush fill = CapsuleAccentSwatches.TryGetValue(accent, out var colour)
            ? new SolidColorBrush(colour)
            : new LinearGradientBrush(new GradientStopCollection
            {
                new GradientStop { Color = Windows.UI.Color.FromArgb(255, 0xff, 0x8f, 0x73), Offset = 0 },
                new GradientStop { Color = Windows.UI.Color.FromArgb(255, 0x9a, 0x86, 0xff), Offset = 0.55 },
                new GradientStop { Color = Windows.UI.Color.FromArgb(255, 0x4c, 0xc9, 0xe0), Offset = 1 },
            }, 45);
        var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        panel.Children.Add(new Ellipse { Width = 14, Height = 14, Fill = fill, VerticalAlignment = VerticalAlignment.Center });
        panel.Children.Add(new TextBlock { Text = name, VerticalAlignment = VerticalAlignment.Center });
        return panel;
    }

    /// <summary>Shows the view model's appearance; callers hold <c>updating</c>.</summary>
    private void ApplyCapsuleAppearance()
    {
        if (viewModel is null) return;
        var appearance = viewModel.CapsuleAppearance;
        foreach (var (selector, _, field, options) in CapsuleSelectors)
        {
            selector.SelectedIndex = Array.IndexOf(options, CapsuleField(appearance, field));
        }
        CapsuleOpacitySlider.Value = appearance.Opacity;
        CapsuleOpacityValue.Text = $"{appearance.Opacity}%";
        CapsuleSpinToggle.IsOn = appearance.Spin;
        if (capsuleLockControls is { } controls) controls.Toggle.IsOn = appearance.Locked;
    }

    /// <summary>A change from the view model alone; the rest of the page stays as it is.</summary>
    private void ApplyCapsuleAppearanceOnly()
    {
        if (updating) return;
        updating = true;
        try { ApplyCapsuleAppearance(); }
        finally { updating = false; }
    }

    private static string CapsuleField(CapsuleAppearance appearance, string field) => field switch
    {
        "theme" => appearance.Theme,
        "accent" => appearance.Accent,
        "fontSize" => appearance.FontSize,
        "secondLine" => appearance.SecondLine,
        "align" => appearance.Align,
        "wave" => appearance.Wave,
        "width" => appearance.Width,
        "controls" => appearance.Controls,
        "whenPaused" => appearance.WhenPaused,
        _ => string.Empty,
    };

    private static CapsuleAppearance WithCapsuleField(CapsuleAppearance appearance, string field, string value) => field switch
    {
        "theme" => appearance with { Theme = value },
        "accent" => appearance with { Accent = value },
        "fontSize" => appearance with { FontSize = value },
        "secondLine" => appearance with { SecondLine = value },
        "align" => appearance with { Align = value },
        "wave" => appearance with { Wave = value },
        "width" => appearance with { Width = value },
        "controls" => appearance with { Controls = value },
        "whenPaused" => appearance with { WhenPaused = value },
        _ => appearance,
    };

    private void CapsuleOptionChanged(object sender, SelectionChangedEventArgs args)
    {
        if (updating || viewModel is null || sender is not ComboBox { SelectedItem: ComboBoxItem { Tag: string value } } selector) return;
        var field = CapsuleSelectors.FirstOrDefault(entry => ReferenceEquals(entry.Selector, selector)).Field;
        if (field is null) return;
        _ = viewModel.SetCapsuleAppearanceAsync(WithCapsuleField(viewModel.CapsuleAppearance, field, value));
    }

    private void CapsuleOpacityChanged(object sender, RangeBaseValueChangedEventArgs args)
    {
        var opacity = CapsuleAppearance.ClampOpacity(args.NewValue);
        // The slider can report its first value while the page is still being built.
        if (CapsuleOpacityValue is not null) CapsuleOpacityValue.Text = $"{opacity}%";
        if (updating || viewModel is null) return;
        _ = viewModel.SetCapsuleAppearanceAsync(viewModel.CapsuleAppearance with { Opacity = opacity });
    }

    private void CapsuleSpinToggled(object sender, RoutedEventArgs args)
    {
        if (updating || viewModel is null) return;
        _ = viewModel.SetCapsuleAppearanceAsync(viewModel.CapsuleAppearance with { Spin = CapsuleSpinToggle.IsOn });
    }

    private void CapsuleResetPositionClicked(object sender, RoutedEventArgs args) => CapsuleWindow.ResetPosition();
}
