using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace OFPlayer_WinUI.Views;

/// <summary>A Settings topic's icon in its tile, drawn from the Settings icon export.</summary>
public sealed partial class SettingsIconTile : UserControl
{
    public SettingsIconTile() => InitializeComponent();

    public static readonly DependencyProperty IconProperty = DependencyProperty.Register(
        nameof(Icon), typeof(string), typeof(SettingsIconTile), new PropertyMetadata(string.Empty, OnIconChanged));

    /// <summary>The icon's name in the export without its prefix: <c>Theme</c> draws <c>SettingsIcon.Theme</c>.</summary>
    public string Icon
    {
        get => (string)GetValue(IconProperty);
        set => SetValue(IconProperty, value);
    }

    private static void OnIconChanged(DependencyObject sender, DependencyPropertyChangedEventArgs args)
    {
        var tile = (SettingsIconTile)sender;
        tile.Glyph.Content = string.IsNullOrEmpty(tile.Icon)
            ? null
            : MusicIconGeometryLoader.CreatePathIcon("SettingsIcon." + tile.Icon);
    }
}
