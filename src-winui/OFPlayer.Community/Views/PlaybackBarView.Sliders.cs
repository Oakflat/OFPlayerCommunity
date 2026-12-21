using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Input;

namespace OFPlayer_WinUI.Views;

public sealed partial class PlaybackBarView
{
    private bool SeekControlReady => viewModel is { CanPlay: true };

    private void SeekChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs args)
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("PlaybackBarView.xaml.SeekChanged");
        if (updatingControls || viewModel is null || !SeekControlReady || viewModel.Playback.ActiveTrackId is not string trackId) return;
        seekInteraction.Change(trackId, args.NewValue);
        if (seekInteraction.PreviewSeconds is null) { ApplyProgress(); return; }
        seekPreviewChanges++;
        UpdatePositionText();
        QueueSeekDispatch();
    }

    private void SeekPointerPressed(object sender, PointerRoutedEventArgs args)
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("PlaybackBarView.xaml.SeekPointerPressed");
        if (viewModel is null || !SeekControlReady || viewModel.Playback.ActiveTrackId is not string trackId) return;
        seekInteraction.BeginPointer(trackId, SeekSlider.Value);
        seekPreviewChanges = 0;
        OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Mark("playback.seek.pointer.begin");
    }

    private void SeekPointerCaptureLost(object sender, PointerRoutedEventArgs args)
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("PlaybackBarView.xaml.SeekPointerCaptureLost");
        if (!seekInteraction.PointerActive) return;
        seekInteraction.EndPointer(viewModel?.Playback.ActiveTrackId);
        OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Mark("playback.seek.pointer.end",
            new { previewChanges = seekPreviewChanges, seconds = seekInteraction.PreviewSeconds });
        QueueSeekDispatch();
    }

    private void SeekPointerCanceled(object sender, PointerRoutedEventArgs args)
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("PlaybackBarView.xaml.SeekPointerCanceled");
        seekInteraction.Cancel();
        ApplyProgress();
    }

    private void SeekKeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key != Windows.System.VirtualKey.Escape || !seekInteraction.CancelPendingInput()) return;
        args.Handled = true;
        ApplyProgress();
    }

    private void QueueSeekDispatch()
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("PlaybackBarView.xaml.QueueSeekDispatch");
        if (seekDispatchQueued || seekInteraction.PointerActive) return;
        seekDispatchQueued = DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            seekDispatchQueued = false;
            _ = CommitSeekAsync();
        });
    }

    private async Task CommitSeekAsync()
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("PlaybackBarView.xaml.CommitSeekAsync");
        if (!IsLoaded || viewModel is null || !SeekControlReady) { seekInteraction.Cancel(); return; }
        seekInteraction.ObserveTrack(viewModel.Playback.ActiveTrackId);
        var request = seekInteraction.TakePending();
        if (request is null) return;
        using var operation = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.BeginOperation("playback.seek.commit");
        OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Mark("playback.seek.commit", new { request.Id, request.Seconds });
        try
        {
            await viewModel.SeekAsync(request.Seconds);
        }
        finally
        {
            if (!DispatcherQueue.TryEnqueue(() =>
            {
                seekInteraction.Complete(request);
                if (!IsLoaded) return;
                ApplyProgress();
                QueueSeekDispatch();
            })) seekInteraction.Complete(request);
        }
    }

    private async void VolumeChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs args)
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("PlaybackBarView.xaml.VolumeChanged");
        if (updatingControls || viewModel?.IsConnected != true) return;
        await QueueVolumeAsync(args.NewValue / 100.0);
    }

    private async Task QueueVolumeAsync(double volume)
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("PlaybackBarView.xaml.QueueVolumeAsync");
        pendingVolume = volume;
        if (sendingVolume) return;
        sendingVolume = true;
        try
        {
            while (pendingVolume is double next && viewModel?.IsConnected == true)
            {
                pendingVolume = null;
                await viewModel.SetVolumePersistedAsync(next);
            }
        }
        finally
        {
            pendingVolume = null;
            sendingVolume = false;
        }
    }

    private void VolumePointerPressed(object sender, PointerRoutedEventArgs args) => isAdjustingVolume = true;

    private async void VolumePointerCaptureLost(object sender, PointerRoutedEventArgs args)
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("PlaybackBarView.xaml.VolumePointerCaptureLost");
        if (!isAdjustingVolume) return;
        isAdjustingVolume = false;
        if (viewModel is not null) await QueueVolumeAsync(VolumeSlider.Value / 100.0);
    }
}

/// <summary>Shows the seek thumb's value as a clock rather than raw seconds.</summary>
internal sealed partial class PlaybackClockConverter : Microsoft.UI.Xaml.Data.IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language) =>
        PlaybackBarView.FormatTime(value is double seconds ? seconds : 0);

    public object ConvertBack(object value, Type targetType, object parameter, string language) =>
        throw new NotSupportedException();
}
