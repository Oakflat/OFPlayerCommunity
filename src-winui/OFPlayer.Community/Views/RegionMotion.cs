using System.Runtime.CompilerServices;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace OFPlayer_WinUI.Views;

internal enum SubPanelMotion { VerticalDeck, DrawerPush, DrawerPop, AccordionUnfold, AccordionFold }

internal static class RegionMotion
{
    private sealed class ListMotion
    {
        public Action? CancelPending;
    }

    private static readonly ConditionalWeakTable<ListViewBase, ListMotion> listMotions = new();

    public static void RollTitle(UIElement target, int direction, float distance = 15, double durationMs = 230) =>
        Reveal(target, new(Y: direction * distance, Opacity: 0), durationMs);

    public static void CascadeVisibleRows(ListViewBase list, int direction, int maxItems = 8, double staggerMs = 20) =>
        AnimateRealized(list, maxItems, items =>
        {
            for (var i = 0; i < items.Count; i++)
                Reveal(items[i], new(Y: 12 * direction, Opacity: 0.2f), 225, i * staggerMs);
        });

    public static void UnfoldVisibleTiles(ListViewBase grid, int maxItems = 12, double staggerMs = 28)
    {
        CancelListEntrance(grid);
        if (!Motion.Enabled || !grid.IsLoaded || grid.Visibility != Visibility.Visible) return;
        // Single-visual GPU reveal starts near opaque so Light theme never flashes a blank white pane.
        Reveal(grid, new(Y: 8, Opacity: 0.82f), 165);
    }

    public static void AnimateDrill(FrameworkElement viewport, bool drillIn) =>
        Reveal(viewport, new(Scale: drillIn ? 1.02f : .98f, Opacity: 0.78f), 190);

    public static void ConvergeSplitPanes(UIElement leftPane, UIElement rightPane)
    {
        Reveal(leftPane, new(X: -22, Opacity: 0), 265);
        Reveal(rightPane, new(X: 26, Opacity: 0), 280, 36);
    }

    public static void SwapSubPanel(FrameworkElement? outgoing, FrameworkElement incoming, SubPanelMotion kind, int direction)
    {
        if (!Motion.Enabled)
        {
            if (outgoing is not null && outgoing != incoming) PageTransition.Collapse(outgoing);
            SectionAnimation.Reset(incoming);
            incoming.IsHitTestVisible = true;
            incoming.Visibility = Visibility.Visible;
            return;
        }

        var accordion = kind is SubPanelMotion.AccordionUnfold or SubPanelMotion.AccordionFold;
        var (exit, enter) = kind switch
        {
            SubPanelMotion.DrawerPush => (new SectionPose(X: -22, Opacity: 0), new SectionPose(X: 48, Opacity: 0)),
            SubPanelMotion.DrawerPop => (new SectionPose(X: 34, Opacity: 0), new SectionPose(X: -22, Opacity: 0)),
            SubPanelMotion.AccordionUnfold => (new SectionPose(Y: -6, Opacity: 0), new SectionPose(Y: 8, Opacity: .55f)),
            SubPanelMotion.AccordionFold => (new SectionPose(Opacity: 0), new SectionPose(Y: 12, Opacity: 0)),
            _ => (new SectionPose(Y: -10 * direction, Scale: .98f, Opacity: 0),
                new SectionPose(Y: 16 * direction, Scale: .985f, Opacity: 0)),
        };

        if (outgoing is not null && outgoing != incoming)
        {
            outgoing.IsHitTestVisible = false;
            Canvas.SetZIndex(outgoing, kind == SubPanelMotion.AccordionFold ? 2 : 1);
            outgoing.Visibility = Visibility.Visible;
            SectionAnimation.Play(outgoing, null, exit, accordion ? 190 : 135,
                mask: kind == SubPanelMotion.AccordionFold ? SectionClip.Fold : SectionClip.None,
                completed: () => PageTransition.Collapse(outgoing));
        }

        incoming.Visibility = Visibility.Visible;
        incoming.IsHitTestVisible = true;
        Canvas.SetZIndex(incoming, kind == SubPanelMotion.AccordionFold ? 1 : 2);
        SectionAnimation.Play(incoming, enter, SectionPose.Rest, accordion ? 300 : 245,
            delayMs: kind == SubPanelMotion.AccordionFold ? 36 : 0,
            mask: kind == SubPanelMotion.AccordionUnfold ? SectionClip.Unfold : SectionClip.None);
    }

    public static void CascadeStackChildren(Panel panel, int direction, double staggerMs = 26, int maxItems = 6)
    {
        var spring = new System.Numerics.Vector4(.18f, .86f, .26f, 1.08f);
        var i = 0;
        foreach (var child in panel.Children.Where(child => child.Visibility == Visibility.Visible).Take(maxItems))
            Reveal(child, new(X: 28 * direction, Opacity: .15f), 285, i++ * staggerMs, spring);
    }

    public static void CascadeElementsHorizontal(IReadOnlyList<UIElement> items, int direction,
        double staggerMs = 16, int maxItems = 10)
    {
        for (var i = 0; i < Math.Min(items.Count, maxItems); i++)
            Reveal(items[i], new(X: 12 * direction, Opacity: .45f), 210, i * staggerMs);
    }

    public static void Reveal(UIElement target, SectionPose start, double durationMs, double delayMs = 0,
        System.Numerics.Vector4? curve = null) =>
        SectionAnimation.Play(target, start, SectionPose.Rest, durationMs, delayMs, curve: curve);

    public static void CancelListEntrance(ListViewBase list)
    {
        if (listMotions.TryGetValue(list, out var motion)) motion.CancelPending?.Invoke();
    }

    private static void AnimateRealized(ListViewBase list, int maxItems, Action<IReadOnlyList<UIElement>> animate)
    {
        var motion = listMotions.GetValue(list, owner =>
        {
            owner.ContainerContentChanging += (_, args) =>
            {
                if (args.InRecycleQueue) SectionAnimation.Reset(args.ItemContainer);
            };
            return new ListMotion();
        });
        motion.CancelPending?.Invoke();
        if (!Motion.Enabled || !list.IsLoaded || list.Items.Count == 0 || maxItems <= 0) return;

        // Allow a new ItemsSource or newly visible panel to realize its own containers.
        void Cancel()
        {
            motion.CancelPending = null;
            list.LayoutUpdated -= AfterLayout;
            list.Unloaded -= Unloaded;
        }

        void AfterLayout(object? sender, object args)
        {
            if (motion.CancelPending != Cancel) return;
            if (!Motion.Enabled || list.Visibility != Visibility.Visible)
            {
                Cancel();
                return;
            }

            var items = VisibleItems(list, maxItems);
            if (items.Count == 0 && list.Items.Count > 0) return;
            Cancel();
            if (items.Count > 0) animate(items);
        }

        void Unloaded(object sender, RoutedEventArgs args) => Cancel();

        motion.CancelPending = Cancel;
        list.LayoutUpdated += AfterLayout;
        list.Unloaded += Unloaded;
        list.DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () => AfterLayout(null, EventArgs.Empty));
    }

    private static List<UIElement> VisibleItems(ListViewBase list, int maxItems)
    {
        var result = new List<UIElement>(maxItems);
        var (first, last) = list.ItemsPanelRoot switch
        {
            ItemsStackPanel stack => (stack.FirstVisibleIndex, stack.LastVisibleIndex),
            ItemsWrapGrid wrap => (wrap.FirstVisibleIndex, wrap.LastVisibleIndex),
            _ => (-1, -1),
        };
        for (var i = first; i >= 0 && i <= last && result.Count < maxItems; i++)
        {
            if (list.ContainerFromIndex(i) is UIElement container) result.Add(container);
        }
        return result;
    }
}
