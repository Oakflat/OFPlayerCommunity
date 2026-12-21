using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace OFPlayer_WinUI.Views;

public sealed partial class SettingsPageView
{
    private int lastMotionPivotIndex;
    private int pivotMotionRevision;

    internal void AttachSectionMotion()
    {
        if (Content is Panel root) root.Background = null;
        lastMotionPivotIndex = SettingsPivot.SelectedIndex;
        SettingsPivot.SelectionChanged += SettingsPivotMotionSelectionChanged;
    }

    private void SettingsPivotMotionSelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        var index = SettingsPivot.SelectedIndex;
        var direction = Math.Sign(index - lastMotionPivotIndex);
        lastMotionPivotIndex = index;
        var revision = ++pivotMotionRevision;
        if (direction == 0 || index < 0 || !Motion.Enabled || Visibility != Visibility.Visible) return;

        DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            if (revision != pivotMotionRevision || !IsLoaded || !IsHitTestVisible ||
                Visibility != Visibility.Visible || !Motion.Enabled) return;

            if (SettingsPivot.SelectedItem is not PivotItem { Content: ScrollViewer { Content: Grid body } }) return;
            if (body.Children.OfType<StackPanel>().FirstOrDefault() is { } cards)
                RegionMotion.CascadeStackChildren(cards, direction);
        });
    }

    private double lastSidePad = double.NaN;
    private bool lastNarrow;

    private void RootSizeChanged(object sender, SizeChangedEventArgs args)
    {
        if (args.NewSize.Width <= 0) return;
        ApplyResponsiveLayout(args.NewSize.Width);
    }

    private void ApplyResponsiveLayout(double width)
    {
        const double maxStageWidth = 760;
        const double pivotHeaderInset = 12;
        var narrow = width < 560;
        var minPad = narrow ? 16.0 : 24.0;
        var stageWidth = Math.Min(maxStageWidth, Math.Max(0, width - minPad * 2));
        var sidePad = Math.Max(minPad, Math.Floor((width - stageWidth) / 2.0));
        if (!double.IsNaN(lastSidePad) && Math.Abs(sidePad - lastSidePad) < 1.0 && narrow == lastNarrow) return;
        lastSidePad = sidePad;
        lastNarrow = narrow;

        HeaderBar.Margin = new Thickness(sidePad, narrow ? 16 : 20, sidePad, 8);
        var headerSpacer = Math.Max(0, sidePad - pivotHeaderInset);
        PivotHeaderLead.Width = headerSpacer;
        PivotHeaderTrail.Width = headerSpacer;

        var bodyMargin = new Thickness(sidePad, 12, sidePad, 24);
        AppearanceBody.Margin = bodyMargin;
        PlaybackBody.Margin = bodyMargin;
        LibraryBody.Margin = bodyMargin;
        AboutBody.Margin = bodyMargin;
    }
}
