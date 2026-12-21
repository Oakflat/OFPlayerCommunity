using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace OFPlayer_WinUI.Views;

/// <summary>
/// Shared OFPlayer Community edition nameplate for the title bar and About header.
/// Shows a hairline-separated DEV tag automatically in debug/development builds.
/// </summary>
public sealed partial class CommunityBadgeView : UserControl
{
    public CommunityBadgeView()
    {
        InitializeComponent();
#if DEBUG || OFPLAYER_DEV
        ShowDevTag = true;
#endif
        ApplyVisualScale();
    }

    public static readonly DependencyProperty IsLargeProperty = DependencyProperty.Register(
        nameof(IsLarge), typeof(bool), typeof(CommunityBadgeView),
        new PropertyMetadata(false, OnPropertyChanged));

    public static readonly DependencyProperty ShowDevTagProperty = DependencyProperty.Register(
        nameof(ShowDevTag), typeof(bool), typeof(CommunityBadgeView),
        new PropertyMetadata(false, OnPropertyChanged));

    public bool IsLarge
    {
        get => (bool)GetValue(IsLargeProperty);
        set => SetValue(IsLargeProperty, value);
    }

    public bool ShowDevTag
    {
        get => (bool)GetValue(ShowDevTagProperty);
        set => SetValue(ShowDevTagProperty, value);
    }

    private static void OnPropertyChanged(DependencyObject sender, DependencyPropertyChangedEventArgs args) =>
        ((CommunityBadgeView)sender).ApplyVisualScale();

    private void ApplyVisualScale()
    {
        if (IsLarge)
        {
            PlaqueBorder.Height = 26;
            PlaqueBorder.CornerRadius = new CornerRadius(7);
            PlaqueBorder.Padding = new Thickness(9, 0, 10, 0);
            PlaqueStack.Spacing = 6;
            MarkBox.Width = 12;
            MarkBox.Height = 12;
            EditionText.FontSize = 12.5;
            EditionText.CharacterSpacing = 28;
            DevDivider.Height = 12;
            DevLabel.FontSize = 10.5;
        }
        else
        {
            PlaqueBorder.Height = 22;
            PlaqueBorder.CornerRadius = new CornerRadius(6);
            PlaqueBorder.Padding = new Thickness(7, 0, 8, 0);
            PlaqueStack.Spacing = 5;
            MarkBox.Width = 10;
            MarkBox.Height = 10;
            EditionText.FontSize = 11;
            EditionText.CharacterSpacing = 24;
            DevDivider.Height = 10;
            DevLabel.FontSize = 9.5;
        }

        DevSegment.Visibility = ShowDevTag ? Visibility.Visible : Visibility.Collapsed;
    }
}
