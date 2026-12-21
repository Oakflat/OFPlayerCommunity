using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using OFPlayer.WinUI.Core.Navigation;
using OFPlayer_WinUI.ViewModels;

namespace OFPlayer_WinUI.Views;

public sealed partial class LibraryPageView
{
    private readonly ScrollPositionMemory scrollMemory = new();
    private ScrollViewer? tracksScroll;
    private ScrollViewer? groupsScroll;
    private string? scrollScope;
    private bool scrollRestorePending;
    private CancellationTokenSource? scrollRestore;
    private long scrollVisibilityToken;

    private void InitializeScrollMemory()
    {
        scrollVisibilityToken = RegisterPropertyChangedCallback(VisibilityProperty, (_, _) =>
        {
            if (Visibility == Visibility.Visible) QueueApply();
            else ChangeScrollScope(null);
        });
        Tracks.Loaded += ScrollListLoaded;
        GroupsList.Loaded += ScrollListLoaded;
    }

    private void DisposeScrollMemory()
    {
        ChangeScrollScope(null);
        UnregisterPropertyChangedCallback(VisibilityProperty, scrollVisibilityToken);
        Tracks.Loaded -= ScrollListLoaded;
        GroupsList.Loaded -= ScrollListLoaded;
        if (tracksScroll is not null) tracksScroll.ViewChanged -= RememberView;
        if (groupsScroll is not null) groupsScroll.ViewChanged -= RememberView;
        tracksScroll = groupsScroll = null;
    }

    private void ScrollListLoaded(object sender, RoutedEventArgs args) => QueueApply();

    private string? CurrentScrollScope(MainViewModel model)
    {
        if (Visibility != Visibility.Visible || model.IsRemoteMode ||
            (model.IsLyricsVisible && !model.IsGroupListVisible)) return null;
        var location = model.CaptureCatalogLocation();
        return string.Join("|", new[]
        {
            location.Library, location.Collection ?? "", location.Kind ?? "", location.Key ?? "",
            location.Search, location.Filter, location.Sort, model.IsGroupListVisible ? "groups" : "tracks",
        }.Select(part => $"{part.Length}:{part}"));
    }

    private void ChangeScrollScope(string? next)
    {
        if (scrollScope == next) return;
        scrollRestore?.Cancel();
        scrollScope = next;
        scrollRestorePending = next is not null;
    }

    private void RefreshScrollMemory(MainViewModel model)
    {
        if (!IsLoaded) return;
        var next = CurrentScrollScope(model);
        ChangeScrollScope(next);
        if (next is null) return;

        var list = model.IsGroupListVisible ? (ListViewBase)GroupsList : Tracks;
        ref var viewer = ref (model.IsGroupListVisible ? ref groupsScroll : ref tracksScroll);
        if (viewer is null)
        {
            list.ApplyTemplate();
            viewer = FindTrackNavigationScrollViewer(list);
            if (viewer is not null) viewer.ViewChanged += RememberView;
        }

        if (trackNavigationJumping)
        {
            scrollRestore?.Cancel();
            scrollRestorePending = false;
            return;
        }
        if (!scrollRestorePending || scrollRestore is not null || model.IsLoadingPage || viewer is null || list.Items.Count == 0)
            return;

        if (!scrollMemory.TryGet(next, out var saved) || (saved.VerticalOffset <= 0.5 && saved.FirstVisibleTrack <= 0))
        {
            if (viewer.VerticalOffset > 0.5) viewer.ChangeView(null, 0, null, true);
            scrollRestorePending = false;
            return;
        }

        var restore = scrollRestore = new CancellationTokenSource();
        var target = viewer;
        if (!DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () => _ = RestoreScrollAsync(model, next, list, target, restore)))
        {
            scrollRestore = null;
            restore.Dispose();
        }
    }

    private void RememberView(object? sender, ScrollViewerViewChangedEventArgs args)
    {
        if (!args.IsIntermediate && ReferenceEquals(sender, groupsScroll)) QueueArtistGridProfiles();
        if (trackNavigationJumping && scrollRestorePending)
        {
            scrollRestore?.Cancel();
            scrollRestorePending = false;
        }
        if (args.IsIntermediate || scrollRestorePending || viewModel is not { IsLoadingPage: false } model ||
            scrollScope is not { } scope || scope != CurrentScrollScope(model)) return;
        var viewer = model.IsGroupListVisible ? groupsScroll : tracksScroll;
        if (viewer is null || !ReferenceEquals(sender, viewer)) return;
        var position = new ScrollPositionMemory.Position(viewer.VerticalOffset);
        if (!model.IsGroupListVisible && Tracks.ItemsPanelRoot is ItemsStackPanel { FirstVisibleIndex: >= 0 } panel &&
            Tracks.ContainerFromIndex(panel.FirstVisibleIndex) is FrameworkElement { IsLoaded: true } row)
        {
            try
            {
                position = new(viewer.VerticalOffset, model.TrackWindowOffset,
                    model.TrackWindowOffset + panel.FirstVisibleIndex, TrackTop(row, viewer));
            }
            catch (ArgumentException) { }
        }
        scrollMemory.Save(scope, position);
    }

    private static double TrackTop(FrameworkElement row, ScrollViewer viewer) =>
        row.TransformToVisual(viewer).TransformPoint(new Windows.Foundation.Point(0, 0)).Y;

    private async Task RestoreScrollAsync(MainViewModel model, string scope, ListViewBase list, ScrollViewer viewer,
        CancellationTokenSource restore)
    {
        bool IsCurrent() => !restore.IsCancellationRequested && IsLoaded && !trackNavigationJumping &&
            ReferenceEquals(model, viewModel) && scope == CurrentScrollScope(model);
        try
        {
            if (trackNavigationJumping && scrollScope == scope) scrollRestorePending = false;
            if (!IsCurrent() || model.IsLoadingPage) return;
            list.UpdateLayout();
            scrollMemory.TryGet(scope, out var saved);
            var offset = saved.VerticalOffset;
            if (ReferenceEquals(list, Tracks) && saved.FirstVisibleTrack > 0 && saved.FirstVisibleTrack < model.TotalCount &&
                (saved.WindowOffset != model.TrackWindowOffset || saved.FirstVisibleTrack >= model.TrackWindowOffset + Tracks.Items.Count ||
                    offset > viewer.ScrollableHeight))
            {
                var row = await model.NavigateToTrackIndexAsync(saved.FirstVisibleTrack, restore.Token);
                if (!IsCurrent()) return;
                if (row is not null)
                {
                    if (model.HasMore && model.TrackWindowOffset + model.Tracks.Count - saved.FirstVisibleTrack < 24)
                    {
                        await model.LoadMoreAsync();
                        if (!IsCurrent()) return;
                    }
                    trackNavigationPreviousSuppressedUntil = DateTimeOffset.UtcNow.AddMilliseconds(600);
                    Tracks.ScrollIntoView(row, ScrollIntoViewAlignment.Leading);
                    Tracks.UpdateLayout();
                    offset = Tracks.ContainerFromItem(row) is FrameworkElement container
                        ? viewer.VerticalOffset + TrackTop(container, viewer) - saved.TrackTop
                        : viewer.VerticalOffset;
                }
            }
            if (!IsCurrent()) return;
            viewer.ChangeView(null, Math.Clamp(offset, 0, viewer.ScrollableHeight), null, true);
            scrollRestorePending = false;
        }
        catch (Exception error)
        {
            if (IsCurrent())
            {
                scrollRestorePending = false;
                Services.PreviewLog.Write($"catalog scroll restore failed: {error.GetType().Name}");
            }
        }
        finally
        {
            scrollRestore = null;
            restore.Dispose();
            if (scrollScope != scope && scrollRestorePending) QueueApply();
        }
    }
}
