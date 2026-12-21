using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Markup;

namespace OFPlayer_WinUI.Views;

/// <summary>
/// A Settings card with its topic's icon. What the card holds is written inside it in XAML and
/// keeps its names in the page that declares it.
/// </summary>
[ContentProperty(Name = nameof(Body))]
public sealed partial class SettingsCard : UserControl
{
    public SettingsCard() => InitializeComponent();

    public static readonly DependencyProperty IconProperty = DependencyProperty.Register(
        nameof(Icon), typeof(string), typeof(SettingsCard), new PropertyMetadata(string.Empty, OnIconChanged));

    public static readonly DependencyProperty BodyProperty = DependencyProperty.Register(
        nameof(Body), typeof(UIElement), typeof(SettingsCard), new PropertyMetadata(null, OnBodyChanged));

    public static readonly DependencyProperty FramedProperty = DependencyProperty.Register(
        nameof(Framed), typeof(bool), typeof(SettingsCard), new PropertyMetadata(true, OnFramedChanged));

    /// <summary>The topic's icon, named as <see cref="SettingsIconTile.Icon"/> names it.</summary>
    public string Icon
    {
        get => (string)GetValue(IconProperty);
        set => SetValue(IconProperty, value);
    }

    public UIElement? Body
    {
        get => (UIElement?)GetValue(BodyProperty);
        set => SetValue(BodyProperty, value);
    }

    /// <summary>False drops the card's own padding, fill and outline.</summary>
    public bool Framed
    {
        get => (bool)GetValue(FramedProperty);
        set => SetValue(FramedProperty, value);
    }

    private static void OnIconChanged(DependencyObject sender, DependencyPropertyChangedEventArgs args) =>
        ((SettingsCard)sender).Tile.Icon = (string)args.NewValue;

    private static void OnBodyChanged(DependencyObject sender, DependencyPropertyChangedEventArgs args) =>
        ((SettingsCard)sender).BodyHost.Content = args.NewValue;

    private static void OnFramedChanged(DependencyObject sender, DependencyPropertyChangedEventArgs args)
    {
        var card = (SettingsCard)sender;
        if ((bool)args.NewValue)
        {
            card.Frame.ClearValue(Border.PaddingProperty);
            card.Frame.ClearValue(Border.BorderThicknessProperty);
            card.Frame.ClearValue(Border.BackgroundProperty);
            return;
        }

        card.Frame.Padding = new Thickness(0);
        card.Frame.BorderThickness = new Thickness(0);
        card.Frame.Background = null;
    }
}
