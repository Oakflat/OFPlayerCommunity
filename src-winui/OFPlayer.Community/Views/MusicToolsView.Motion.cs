using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;

namespace OFPlayer_WinUI.Views;

public sealed partial class MusicToolsView
{
    private FrameworkElement? activeToolMotionPanel;
    private bool toolMotionQueued;

    internal void AttachSectionMotion()
    {
        activeToolMotionPanel = inWorkbench ? WorkbenchPanel : GalleryPanel;
        GalleryPanel.RegisterPropertyChangedCallback(VisibilityProperty, (_, _) => QueueToolPanelMotion());
        WorkbenchPanel.RegisterPropertyChangedCallback(VisibilityProperty, (_, _) => QueueToolPanelMotion());
    }

    internal void PlayPageEntrance()
    {
        var panel = inWorkbench ? WorkbenchPanel : GalleryPanel;
        if (panel.Visibility == Visibility.Visible)
            RegionMotion.Reveal(panel, new(Y: 16, Scale: .99f, Opacity: .2f), 265, 36);
    }

    private void QueueToolPanelMotion()
    {
        if (toolMotionQueued) return;
        toolMotionQueued = DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, ApplyToolPanelMotion);
    }

    private void ApplyToolPanelMotion()
    {
        toolMotionQueued = false;
        var incoming = inWorkbench ? WorkbenchPanel : GalleryPanel;
        var outgoing = activeToolMotionPanel;
        activeToolMotionPanel = incoming;
        if (ReferenceEquals(outgoing, incoming)) return;

        if (!IsLoaded || !IsHitTestVisible || Visibility != Visibility.Visible || !Motion.Enabled)
        {
            if (outgoing is not null) PageTransition.Collapse(outgoing);
            SectionAnimation.Reset(incoming);
            incoming.IsHitTestVisible = true;
            return;
        }

        RegionMotion.SwapSubPanel(outgoing, incoming,
            inWorkbench ? SubPanelMotion.AccordionUnfold : SubPanelMotion.AccordionFold, inWorkbench ? 1 : -1);
    }
}
