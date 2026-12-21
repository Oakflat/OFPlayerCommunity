using System.Collections.Specialized;
using System.ComponentModel;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.Storage.Pickers;
using Windows.System;
using Windows.UI.Core;
using OFPlayer.WinUI.Core.Catalog;
using OFPlayer_WinUI.Models;
using OFPlayer_WinUI.ViewModels;
using OFPlayer_WinUI.Services;

namespace OFPlayer_WinUI.Views;

public sealed partial class LibraryPageView
{
    private string? lastSelectionAnchorId;
    private string? previousSingleSelectedId;
    private string? currentSingleSelectedId;
    private bool hadSelectionInMultiSelect;
    private bool suppressAutoExit;

    private void MultiSelectToggled(object sender, RoutedEventArgs args)
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.BeginOperation("LibraryPageView.xaml.MultiSelectToggled");
        if (viewModel is null)
        {
            return;
        }

        if (viewModel.IsMultiSelect) EndSelection();
        else BeginSelection(viewModel);
    }

    private void BeginSelection(MainViewModel model)
    {
        if (model.IsMultiSelect) return;
        var wasSuppressed = suppressAutoExit;
        suppressAutoExit = true;
        hadSelectionInMultiSelect = false;
        try
        {
            model.ToggleMultiSelect();
            Tracks.SelectionMode = ListViewSelectionMode.Multiple;
            hadSelectionInMultiSelect = Tracks.SelectedItems.Count > 0;
        }
        finally { suppressAutoExit = wasSuppressed; }
        UpdateTrackSelection();
    }

    private void EndSelection()
    {
        if (viewModel?.IsMultiSelect != true) return;
        var wasSuppressed = suppressAutoExit;
        suppressAutoExit = true;
        try
        {
            if (Tracks.SelectedItems.Count > 0) Tracks.SelectedItems.Clear();
            viewModel.ToggleMultiSelect();
            Tracks.SelectionMode = ListViewSelectionMode.Single;
            hadSelectionInMultiSelect = false;
        }
        finally { suppressAutoExit = wasSuppressed; }
        UpdateTrackSelection();
    }

    private bool playingSelectionQueued;
    private string? lastSelectionPlaybackId;

    private void QueuePlayingSelection()
    {
        if (playingSelectionQueued) return;
        playingSelectionQueued = DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            playingSelectionQueued = false;
            if (!IsLoaded || viewModel is not { IsMultiSelect: false } model || model.IsGroupListVisible) return;
            var active = model.Playback.ActiveTrackId;
            var previous = lastSelectionPlaybackId;
            lastSelectionPlaybackId = active;
            var picked = Tracks.SelectedItem as TrackQueryRow;
            var row = PlaybackSelection.ResolveRow(picked, previous, active, model.Tracks, static item => item.Id);
            if (!ReferenceEquals(picked, row)) Tracks.SelectedItem = row;
        });
    }

    private void TrackSelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.BeginOperation("LibraryPageView.xaml.TrackSelectionChanged");
        UpdateTrackSelection();
    }

    private void UpdateTrackSelection()
    {
        if (suppressAutoExit) return;
        if (viewModel?.IsMultiSelect == true)
        {
            if (Tracks.SelectedItems.Count > 0) hadSelectionInMultiSelect = true;
            else if (hadSelectionInMultiSelect)
            {
                EndSelection();
                return;
            }
        }

        var selectedRows = SelectedRows();
        var row = selectedRows.FirstOrDefault();
        if (viewModel?.IsMultiSelect == false && row?.Id != currentSingleSelectedId)
        {
            previousSingleSelectedId = currentSingleSelectedId ?? previousSingleSelectedId;
            currentSingleSelectedId = row?.Id;
        }
        viewModel?.SetSelectedRows(selectedRows);
        _ = viewModel?.SetSelectedRowAsync(row?.Id == viewModel?.Playback.ActiveTrackId ? null : row);
        UpdateLocateButton();
    }

    private async void PlayTrack(object sender, ItemClickEventArgs args)
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.BeginOperation("LibraryPageView.xaml.PlayTrack");
        if (viewModel is not { } model || args.ClickedItem is not TrackQueryRow row) return;

        var controlDown = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control)
            .HasFlag(CoreVirtualKeyStates.Down);
        var shiftDown = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift)
            .HasFlag(CoreVirtualKeyStates.Down);
        var wasMultiSelect = model.IsMultiSelect;
        var anchorId = wasMultiSelect
            ? lastSelectionAnchorId ?? row.Id
            : lastSelectionAnchorId ?? previousSingleSelectedId ?? model.Playback.ActiveTrackId ?? row.Id;
        lastSelectionAnchorId = row.Id;

        if (wasMultiSelect ? shiftDown : controlDown || shiftDown)
        {
            QueueModifiedTrackSelection(model, row, !wasMultiSelect,
                wasMultiSelect || !controlDown ? anchorId : row.Id);
        }
        else if (!wasMultiSelect)
        {
            await model.PlayTrackAsync(row);
        }
    }

    private void QueueModifiedTrackSelection(MainViewModel model, TrackQueryRow clicked, bool enterSelection, string anchorId)
    {
        // ListView applies its own click selection after ItemClick. Apply the range
        // afterwards so that the native toggle cannot remove the clicked endpoint.
        suppressAutoExit = true;
        if (!DispatcherQueue.TryEnqueue(() =>
        {
            try
            {
                if (!IsLoaded || viewModel != model || !model.Tracks.Contains(clicked)) return;

                if (enterSelection && !model.IsMultiSelect)
                {
                    BeginSelection(model);
                    Tracks.SelectedItems.Clear();
                }
                if (!model.IsMultiSelect) return;

                var ids = TrackSelectionRange.ComputeRange(model.Tracks.Select(row => row.Id).ToArray(),
                    anchorId, clicked.Id).ToHashSet(StringComparer.Ordinal);
                var selected = Tracks.SelectedItems.OfType<TrackQueryRow>().ToHashSet();
                foreach (var row in model.Tracks)
                {
                    if (ids.Contains(row.Id) && !selected.Contains(row)) Tracks.SelectedItems.Add(row);
                }
            }
            finally
            {
                suppressAutoExit = false;
                if (IsLoaded && viewModel == model) UpdateTrackSelection();
            }
        })) suppressAutoExit = false;
    }

    private async void PlaySelection(object sender, RoutedEventArgs args)
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.BeginOperation("LibraryPageView.xaml.PlaySelection");
        if (viewModel is null)
        {
            return;
        }

        var rows = SelectedRows();

        if (rows.Count > 0)
        {
            await viewModel.PlayRowsAsync(rows);
        }
    }

    private async void PlayAll(object sender, RoutedEventArgs args)
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.BeginOperation("LibraryPageView.xaml.PlayAll");
        if (viewModel is not null)
        {
            await viewModel.PlayAllAsync();
        }
    }

    private async void LoadMore(object sender, RoutedEventArgs args)
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.BeginOperation("LibraryPageView.xaml.LoadMore");
        if (viewModel is not null)
        {
            await viewModel.LoadMoreAsync();
        }
    }

    private void TracksKeyDown(object sender, KeyRoutedEventArgs args)
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("LibraryPageView.xaml.TracksKeyDown");
        if (viewModel is null)
        {
            return;
        }

        var controlState = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control);
        var controlDown = controlState.HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);

        if (controlDown && args.Key == VirtualKey.A)
        {
            BeginSelection(viewModel);
            Tracks.SelectAll();
            args.Handled = true;
            return;
        }

        if (args.Key == VirtualKey.Escape && viewModel.IsMultiSelect)
        {
            EndSelection();
            args.Handled = true;
        }
    }

    // ---- alignment: playlist drag reorder persistence ----

    private MainViewModel.TrackReorderContext? trackReorderContext;

    private void TracksDragStarting(object sender, DragItemsStartingEventArgs args)
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.BeginOperation("LibraryPageView.xaml.TracksDragStarting");
        trackReorderContext = viewModel?.BeginTrackReorder();
        args.Cancel = trackReorderContext is null;
        if (!args.Cancel) args.Data.RequestedOperation = Windows.ApplicationModel.DataTransfer.DataPackageOperation.Move;
    }

    private void TracksDragCompleted(ListViewBase sender, DragItemsCompletedEventArgs args)
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.BeginOperation("LibraryPageView.xaml.TracksDragCompleted");
        var context = trackReorderContext;
        var moved = args.DropResult == Windows.ApplicationModel.DataTransfer.DataPackageOperation.Move;
        OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Mark("catalog.reorder.drop",
            new { result = args.DropResult.ToString() });
        // Let ListView finish its internal removal/insertion before taking the
        // final order. The source collection may update after this routed event.
        if (!DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, async () =>
        {
            if (trackReorderContext != context) return;
            trackReorderContext = null;
            if (viewModel is not null)
                await viewModel.CompleteTrackReorderAsync(context, moved, ConfirmOverwriteCustomOrderAsync);
        }))
        {
            trackReorderContext = null;
            viewModel?.CancelTrackReorder();
        }
    }

    private async Task<bool> ConfirmOverwriteCustomOrderAsync()
    {
        if (XamlRoot is not { } root) return false;
        var dialog = new ContentDialog
        {
            XamlRoot = root,
            Style = (Style)Application.Current.Resources["OFPlayerDialogStyle"],
            Title = Localization.GetCommunity("order.overwriteCustom.title"),
            Content = new TextBlock
            {
                Text = Localization.GetCommunity("order.overwriteCustom.body"),
                TextWrapping = TextWrapping.Wrap,
            },
            PrimaryButtonText = Localization.GetCommunity("order.overwriteCustom.confirm"),
            CloseButtonText = Localization.GetCommunity("order.overwriteCustom.cancel"),
            DefaultButton = ContentDialogButton.Close,
        };
        return await dialog.ShowAsync() == ContentDialogResult.Primary;
    }

    private void OnTracksCollectionChanged(object? sender, NotifyCollectionChangedEventArgs args)
    {
        QueuePlayingSelection();
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("LibraryPageView.xaml.OnTracksCollectionChanged");
        if (args.Action == NotifyCollectionChangedAction.Reset && viewModel is { } model)
        {
            realizedTrackScope = MotionScope(model);
            QueueApply();
        }
        UpdateLocateButton();
        // WinUI's built-in reorder may emit Remove+Add rather than Move.
        // Save only once at DragItemsCompleted; keep row numbers live in either case.
        if (trackReorderContext is not null)
        {
            OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Mark("catalog.reorder.collection",
                new { action = args.Action.ToString(), args.OldStartingIndex, args.NewStartingIndex });
            viewModel?.RenumberTracks();
        }
    }

    private void SelectAllTracks(object sender, RoutedEventArgs args)
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.BeginOperation("LibraryPageView.xaml.SelectAllTracks");
        if (viewModel is null)
        {
            return;
        }

        BeginSelection(viewModel);
        Tracks.SelectAll();
    }

    private void ClearSelection(object sender, RoutedEventArgs args)
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.BeginOperation("LibraryPageView.xaml.ClearSelection");
        EndSelection();
    }

    // ---- selection operations ----

    private async void PlaySelectionNext(object sender, RoutedEventArgs args)
    {
        if (viewModel is not null) await viewModel.PlayTracksNextAsync(OrderedSelectedIds());
    }

    private async void AppendSelectionToQueue(object sender, RoutedEventArgs args)
    {
        if (viewModel is not null) await viewModel.AppendTracksToQueueAsync(OrderedSelectedIds());
    }

    private async void RemoveSelectionFromQueue(object sender, RoutedEventArgs args)
    {
        if (viewModel is not null) await viewModel.RemoveTracksFromQueueAsync(OrderedSelectedIds());
    }

    private IReadOnlyList<string> OrderedSelectedIds() => viewModel?.Tracks
        .Where(row => Tracks.SelectedItems.Contains(row)).Select(row => row.Id).ToArray() ?? Array.Empty<string>();

    private IReadOnlyList<TrackQueryRow> SelectedRows() =>
        Tracks.SelectedItems.OfType<TrackQueryRow>().ToList();

    private async void ToggleFavoriteSelection(object sender, RoutedEventArgs args)
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.BeginOperation("LibraryPageView.xaml.ToggleFavoriteSelection");
        if (viewModel is null)
        {
            return;
        }

        var rows = SelectedRows();
        if (rows.Count == 0)
        {
            return;
        }

        await SetFavoriteAsync(rows, !rows.All(row => row.Favorite));
    }

    private void AddSelectionToPlaylist(object sender, RoutedEventArgs args)
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.BeginOperation("LibraryPageView.xaml.AddSelectionToPlaylist");
        var rows = SelectedRows();
        if (viewModel is null || rows.Count == 0)
        {
            return;
        }

        var flyout = new MenuFlyout { Placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.Bottom };
        AddPlaylistTargets(flyout.Items, rows.Select(row => row.Id).ToList());
        flyout.ShowAt(sender as FrameworkElement ?? SelectionBar);
    }

    private async void RemoveSelectionFromPlaylist(object sender, RoutedEventArgs args)
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.BeginOperation("LibraryPageView.xaml.RemoveSelectionFromPlaylist");
        await RemoveFromPlaylistAsync(SelectedRows().Select(row => row.Id).ToList());
    }

    private async void DeleteSelection(object sender, RoutedEventArgs args)
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.BeginOperation("LibraryPageView.xaml.DeleteSelection");
        await DeleteFromLibraryAsync(SelectedRows().Select(row => row.Id).ToList());
    }
}
