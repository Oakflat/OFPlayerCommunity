using System.Collections.Specialized;
using System.ComponentModel;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.Storage.Pickers;
using Windows.System;
using OFPlayer_WinUI.Models;
using OFPlayer_WinUI.ViewModels;
using OFPlayer_WinUI.Services;

namespace OFPlayer_WinUI.Views;

public sealed partial class LibraryPageView
{
    // ---- list interaction ----

    private ScrollViewer? artistAlbumsScroller;
    private long artistAlbumsScrollableToken;
    private bool artistAlbumButtonsQueued;
    private void OnGroupsCollectionChanged(object? sender, NotifyCollectionChangedEventArgs args)
    {
        QueueApply();
        if (args.Action == NotifyCollectionChangedAction.Reset && artistAlbumsScroller is { HorizontalOffset: > 0 } viewer)
            viewer.ChangeView(0, null, null, true);
        if (viewModel?.IsArtistDetail == true && !artistAlbumButtonsQueued)
        {
            artistAlbumButtonsQueued = DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                artistAlbumButtonsQueued = false;
                UpdateArtistAlbumButtons();
            });
        }
    }
    private void DetachArtistAlbumsScroller()
    {
        if (artistAlbumsScroller is null) return;
        artistAlbumsScroller.ViewChanged -= ArtistAlbumsViewChanged;
        if (artistAlbumsScrollableToken != 0)
        {
            artistAlbumsScroller.UnregisterPropertyChangedCallback(ScrollViewer.ScrollableWidthProperty, artistAlbumsScrollableToken);
            artistAlbumsScrollableToken = 0;
        }
        artistAlbumsScroller = null;
    }
    private void ArtistAlbumsLoaded(object sender, RoutedEventArgs args)
    {
        var scroller = FindTrackNavigationScrollViewer(ArtistAlbumsList);
        if (artistAlbumsScroller != scroller)
        {
            DetachArtistAlbumsScroller();
            artistAlbumsScroller = scroller;
            if (scroller is not null)
            {
                scroller.ViewChanged += ArtistAlbumsViewChanged;
                artistAlbumsScrollableToken = scroller.RegisterPropertyChangedCallback(
                    ScrollViewer.ScrollableWidthProperty, (_, _) => UpdateArtistAlbumButtons());
            }
        }
        UpdateArtistAlbumButtons();
    }
    private void ArtistAlbumsUnloaded(object sender, RoutedEventArgs args) => DetachArtistAlbumsScroller();
    private void ArtistAlbumsSizeChanged(object sender, SizeChangedEventArgs args) => UpdateArtistAlbumButtons();
    private void ArtistAlbumsViewChanged(object? sender, ScrollViewerViewChangedEventArgs args) => UpdateArtistAlbumButtons();
    private void UpdateArtistAlbumButtons()
    {
        var viewer = artistAlbumsScroller;
        ArtistAlbumsPrevButton.Visibility = ArtistAlbumsNextButton.Visibility = viewer?.ScrollableWidth > 1 ? Visibility.Visible : Visibility.Collapsed;
        ArtistAlbumsPrevButton.IsEnabled = viewer?.HorizontalOffset > 1;
        ArtistAlbumsNextButton.IsEnabled = viewer is not null && viewer.HorizontalOffset < viewer.ScrollableWidth - 1;
    }
    private void MoveArtistAlbums(int direction)
    {
        if (artistAlbumsScroller is { } viewer)
            viewer.ChangeView(Math.Clamp(viewer.HorizontalOffset + direction * Math.Max(232, viewer.ViewportWidth * .75), 0, viewer.ScrollableWidth), null, null, false);
    }
    private void ArtistAlbumsPrevious(object sender, RoutedEventArgs args) => MoveArtistAlbums(-1);
    private void ArtistAlbumsNext(object sender, RoutedEventArgs args) => MoveArtistAlbums(1);
    private void RowMetadataTapped(object sender, TappedRoutedEventArgs args) => args.Handled = true;
    private void RowArtistClicked(object sender, RoutedEventArgs args)
    {
        if (sender is FrameworkElement { DataContext: TrackQueryRow row } anchor && viewModel is { IsRemoteMode: false } model && row.LibraryId.Length > 0)
            CatalogLinks.OpenArtists(anchor, row.Artists, model);
    }
    private async void RowAlbumClicked(object sender, RoutedEventArgs args)
    {
        if (sender is FrameworkElement { DataContext: TrackQueryRow row } && viewModel is { IsRemoteMode: false } model && row.LibraryId.Length > 0)
            await model.NavigateToAlbumAsync(row.Album);
    }

    private void GroupArtworkLoaded(object sender, RoutedEventArgs args)
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("LibraryPageView.xaml.GroupArtworkLoaded");
        if (sender is Image image) QueueGroupArtwork(image, image.DataContext as GroupEntry);
    }

    private void GroupArtworkChanged(FrameworkElement sender, DataContextChangedEventArgs args)
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("LibraryPageView.xaml.GroupArtworkChanged");
        if (sender is Image image) QueueGroupArtwork(image, args.NewValue as GroupEntry);
    }

    private sealed class ArtworkBinding
    {
        public string? TrackId;
        public string? GroupKey;
        public bool GroupPending;
        public bool GroupResolvedEmpty;
    }
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<Image, ArtworkBinding> artworkBindings = new();

    private void ResetArtworkIfTrackChanged(Image image, string? trackId)
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("LibraryPageView.xaml.ResetArtworkIfTrackChanged");
        var binding = artworkBindings.GetOrCreateValue(image);
        if (binding.TrackId == trackId) return;
        binding.TrackId = trackId;
        // Loaded can fire again during transitions. Only recycled content needs clearing.
        _ = ArtworkLoader.ApplyAsync(image, null);
    }

    private static void SetMonogramVisible(Image image, bool visible)
    {
        if (image.Parent is not Grid grid || grid.Children.FirstOrDefault() is not TextBlock monogram) return;
        if (visible && grid.Children.OfType<Image>().Any(img => img.Visibility == Visibility.Visible && img.Source is not null))
            visible = false;
        monogram.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
    }

    private async Task ApplyKnownArtworkWithFallbackAsync(Image image, object expectedContext, string artwork)
    {
        SetMonogramVisible(image, false);
        await ArtworkLoader.ApplyAsync(image, artwork);
        if (ReferenceEquals(image.DataContext, expectedContext))
            SetMonogramVisible(image, image.Source is null);
    }

    private void QueueGroupArtwork(Image image, GroupEntry? entry)
    {
        var binding = artworkBindings.GetOrCreateValue(image);
        var groupKey = entry is null ? null : $"{entry.Kind}|{entry.Key}|{entry.SampleArtwork}|{entry.SampleTrackId}";
        var same = binding.GroupKey == groupKey;
        if (same && (groupKey is null || image.Source is not null || binding.GroupPending || binding.GroupResolvedEmpty))
        {
            if (image.Source is not null) SetMonogramVisible(image, false);
            return;
        }

        if (!same)
        {
            binding.GroupKey = groupKey;
            binding.GroupPending = false;
            binding.GroupResolvedEmpty = false;
            binding.TrackId = entry?.SampleTrackId;
        }

        if (entry is null)
        {
            _ = ArtworkLoader.ApplyAsync(image, null);
            SetMonogramVisible(image, true);
            return;
        }

        if (!string.IsNullOrWhiteSpace(entry.SampleArtwork))
        {
            if (ArtworkLoader.TryApplyCached(image, entry.SampleArtwork))
            {
                SetMonogramVisible(image, false);
                return;
            }
            _ = ApplyKnownArtworkWithFallbackAsync(image, entry, entry.SampleArtwork);
            return;
        }

        if (!same) _ = ArtworkLoader.ApplyAsync(image, null);
        SetMonogramVisible(image, true);
        binding.GroupPending = true;
        if (!DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, async () =>
        {
            if (!ReferenceEquals(image.DataContext, entry))
            {
                if (binding.GroupKey == groupKey) binding.GroupPending = false;
                return;
            }
            await ApplyGroupArtworkAsync(image, entry, binding, groupKey);
        }))
        {
            binding.GroupPending = false;
        }
    }

    private async Task ApplyGroupArtworkAsync(Image image, GroupEntry entry, ArtworkBinding binding, string? groupKey)
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("LibraryPageView.xaml.ApplyGroupArtworkAsync");
        try
        {
            var model = viewModel ?? MainViewModel.Active;
            if (!string.IsNullOrWhiteSpace(entry.SampleArtwork))
            {
                await ApplyKnownArtworkWithFallbackAsync(image, entry, entry.SampleArtwork);
                return;
            }
            if (entry.SampleTrackId is not string trackId || model is null)
            {
                if (binding.GroupKey == groupKey) binding.GroupResolvedEmpty = true;
                SetMonogramVisible(image, true);
                return;
            }
            var artwork = await model.LoadRowArtworkAsync(trackId);
            if (!ReferenceEquals(image.DataContext, entry)) return;
            if (string.IsNullOrWhiteSpace(artwork))
            {
                if (binding.GroupKey == groupKey) binding.GroupResolvedEmpty = true;
                SetMonogramVisible(image, true);
                return;
            }
            await ApplyKnownArtworkWithFallbackAsync(image, entry, artwork);
        }
        finally
        {
            if (binding.GroupKey == groupKey) binding.GroupPending = false;
        }
    }

    private void TrackArtworkLoaded(object sender, RoutedEventArgs args)
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("LibraryPageView.xaml.TrackArtworkLoaded");
        if (sender is Image image) QueueRowArtwork(image, image.DataContext);
    }

    private void TrackArtworkChanged(FrameworkElement sender, DataContextChangedEventArgs args)
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("LibraryPageView.xaml.TrackArtworkChanged");
        if (sender is Image image) QueueRowArtwork(image, args.NewValue);
    }

    private void QueueRowArtwork(Image image, object? row)
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("LibraryPageView.xaml.QueueRowArtwork");
        if (row is TrackQueryRow track && !string.IsNullOrWhiteSpace(track.ArtworkPath))
        {
            var binding = artworkBindings.GetOrCreateValue(image);
            binding.TrackId = track.Id;
            if (ArtworkLoader.TryApplyCached(image, track.ArtworkPath))
            {
                SetMonogramVisible(image, false);
                return;
            }
            _ = ApplyKnownArtworkWithFallbackAsync(image, row, track.ArtworkPath);
            return;
        }
        // A recycled image can still display the previous track's bitmap while
        // the low-priority lookup is waiting. Clear and cancel it immediately.
        ResetArtworkIfTrackChanged(image, (row as TrackQueryRow)?.Id);
        SetMonogramVisible(image, image.Source is null);
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, async () =>
        {
            if (!ReferenceEquals(image.DataContext, row)) return;
            await ApplyRowArtworkAsync(image);
        });
    }

    private async Task ApplyRowArtworkAsync(Image image)
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("LibraryPageView.xaml.ApplyRowArtworkAsync");
        if (image.DataContext is not TrackQueryRow row) return;
        var model = viewModel ?? MainViewModel.Active;
        var artwork = !string.IsNullOrWhiteSpace(row.ArtworkPath) ? row.ArtworkPath
            : model is null ? null : await model.LoadRowArtworkAsync(row.Id);
        if (ReferenceEquals(image.DataContext, row))
        {
            if (string.IsNullOrWhiteSpace(artwork))
            {
                await ArtworkLoader.ApplyAsync(image, null);
                SetMonogramVisible(image, true);
            }
            else
            {
                await ApplyKnownArtworkWithFallbackAsync(image, row, artwork);
            }
        }
    }

    private void OnTrackContainerChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("LibraryPageView.xaml.OnTrackContainerChanging");
        if (args.Phase != 0 || viewModel is null || viewModel.IsGroupListVisible)
        {
            return;
        }

        if (!args.InRecycleQueue && args.Item is TrackQueryRow { ShowAlbumTrackNumber: true } row)
            viewModel.EnsureAlbumTrackNumber(row);

        if (!trackNavigationJumping && args.ItemIndex >= viewModel.Tracks.Count - 24 && viewModel.HasMore && !viewModel.IsLoadingPage)
        {
            _ = viewModel.LoadMoreAsync();
        }
    }

    private int pendingDrillDirection;
    private int groupMotionRevision;

    private async void OpenGroup(object sender, ItemClickEventArgs args)
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.BeginOperation("LibraryPageView.xaml.OpenGroup");
        if (viewModel is not null && args.ClickedItem is GroupEntry entry)
        {
            await NavigateGroupAsync(() => viewModel.OpenGroupAsync(entry), 1);
        }
    }

    private async void BackToGroups(object sender, RoutedEventArgs args)
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.BeginOperation("LibraryPageView.xaml.BackToGroups");
        await NavigateBackToGroupsAsync();
    }

    internal Task NavigateBackToGroupsAsync() => viewModel is { } model
        ? NavigateGroupAsync(model.BackToGroupsAsync, -1) : Task.CompletedTask;

    private async Task NavigateGroupAsync(Func<Task> navigate, int direction)
    {
        var revision = ++groupMotionRevision;
        pendingDrillDirection = direction;
        try { await navigate(); }
        finally
        {
            if (revision == groupMotionRevision) pendingDrillDirection = 0;
        }
    }

    private void SyncSearchFromModel()
    {
        if (viewModel is { } model && Search.Text != model.SearchText)
            Search.Text = model.SearchText;
    }

    private void SearchChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.BeginOperation("LibraryPageView.xaml.SearchChanged");
        if (viewModel is not null && args.Reason == AutoSuggestionBoxTextChangeReason.UserInput)
        {
            viewModel.SetSearchText(sender.Text);
        }
    }

    private void SortChanged(object sender, SelectionChangedEventArgs args)
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.BeginOperation("LibraryPageView.xaml.SortChanged");
        if (viewModel is not null && SortSelector.SelectedItem is ComboBoxItem item && item.Tag is string option)
        {
            viewModel.SetSortOption(option);
        }
    }

    private async void ArtistSortChanged(object sender, SelectionChangedEventArgs args)
    {
        if (viewModel is not null && ArtistSortSelector.SelectedItem is ComboBoxItem { Tag: string option })
            await viewModel.SetArtistSortOptionAsync(option);
    }

    private void FormatChanged(object sender, SelectionChangedEventArgs args)
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.BeginOperation("LibraryPageView.xaml.FormatChanged");
        if (viewModel is not null && FormatSelector.SelectedItem is ComboBoxItem item && item.Tag is string format)
        {
            viewModel.SetTypeFilter(format);
        }
    }

    /// <summary>Ctrl+F: moves the keyboard to this page's search box, when the page has one to offer.</summary>
    internal bool TryFocusSearch() =>
        Visibility == Visibility.Visible && Search.Visibility == Visibility.Visible && Search.IsEnabled
        && Search.Focus(FocusState.Keyboard);
}
