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
    // ---- lyrics ----

    private static bool CanSearchOnlineLyrics(MainViewModel model) =>
        model.CanEditPlaybackLyrics && model.CanNavigateLocalMetadata &&
        model.CanScrapeLocalTrack(model.CurrentTrackDetail);

    private async void SearchOnlineLyrics(object sender, RoutedEventArgs args)
    {
        if (viewModel is { CurrentTrackDetail: { } track } model && CanSearchOnlineLyrics(model) && XamlRoot is { } root)
            await MetadataScraperDialog.ShowLyricsAsync(root, model, track);
    }

    private async void ToggleLyrics(object sender, RoutedEventArgs args)
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.BeginOperation("LibraryPageView.xaml.ToggleLyrics");
        if (viewModel is not null)
        {
            await viewModel.ToggleLyricsAsync();
        }
    }

    private async void BindLyrics(object sender, RoutedEventArgs args)
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.BeginOperation("LibraryPageView.xaml.BindLyrics");
        if (viewModel?.CanEditPlaybackLyrics != true)
        {
            return;
        }

        var path = await PickLyricsFileAsync();

        if (path is not null)
        {
            await viewModel.BindLyricsAsync(path);
        }
    }

    private async void ClearLyrics(object sender, RoutedEventArgs args)
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.BeginOperation("LibraryPageView.xaml.ClearLyrics");
        if (viewModel is not null)
        {
            await viewModel.ClearLyricsAsync();
        }
    }

    private async void ReparseLyrics(object sender, RoutedEventArgs args)
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.BeginOperation("LibraryPageView.xaml.ReparseLyrics");
        if (viewModel is not null)
        {
            await viewModel.ReparseLyricsAsync();
        }
    }

    private async void LyricsLineClicked(object sender, ItemClickEventArgs args)
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.BeginOperation("LibraryPageView.xaml.LyricsLineClicked");
        if (viewModel is not null && args.ClickedItem is LyricLineRow row)
        {
            await viewModel.SeekToLyricLineAsync(row);
        }
    }

    private static string FormatLyricsOffset(int ms) =>
        (ms / 1000d).ToString("+0.0;-0.0;0.0", Localization.Culture) + Localization.GetCommunity("lyrics.offset.seconds");

    private void ApplyLyricsOffsetStrip()
    {
        if (viewModel is not { } model) return;
        LyricsOffsetStrip.Visibility = model.HasLyricsLines && model.CanEditPlaybackLyrics
            ? Visibility.Visible : Visibility.Collapsed;
        if (LyricsOffsetStrip.Visibility == Visibility.Collapsed) return;
        foreach (var button in new[] { LyricsOffsetBackLarge, LyricsOffsetBackSmall, LyricsOffsetForwardSmall, LyricsOffsetForwardLarge })
            button.Content = FormatLyricsOffset(int.Parse((string)button.Tag, System.Globalization.CultureInfo.InvariantCulture));
        LyricsOffsetValue.Content = FormatLyricsOffset(model.LyricsOffsetMs);
        SetTip(LyricsOffsetValue, Localization.GetCommunity("lyrics.offset.reset"));
        LyricsOffsetApply.Content = Localization.GetCommunity("lyrics.offset.done");
        LyricsOffsetWrite.Content = Localization.GetCommunity("lyrics.offset.write");
        LyricsOffsetStrip.IsHitTestVisible = !model.IsLyricsOffsetBusy;
        LyricsOffsetBackLarge.IsEnabled = LyricsOffsetBackSmall.IsEnabled = LyricsOffsetValue.IsEnabled =
            LyricsOffsetForwardSmall.IsEnabled = LyricsOffsetForwardLarge.IsEnabled = !model.IsLyricsOffsetBusy;
        LyricsOffsetApply.IsEnabled = model.IsLyricsOffsetDirty && !model.IsLyricsOffsetBusy;
        LyricsOffsetWrite.IsEnabled = model.CanWriteLyricsOffsetToFile;
    }

    private void AdjustLyricsOffset(object sender, RoutedEventArgs args)
    {
        if (sender is Button { Tag: string delta } && int.TryParse(delta, out var ms))
            viewModel?.AdjustLyricsOffset(ms);
    }

    private void ResetLyricsOffset(object sender, RoutedEventArgs args) => viewModel?.ResetLyricsOffset();

    private async void ApplyLyricsOffset(object sender, RoutedEventArgs args)
    {
        if (viewModel is { } model) await model.ApplyLyricsOffsetAsync();
    }

    private async void WriteLyricsOffset(object sender, RoutedEventArgs args)
    {
        if (viewModel is { } model) await model.WriteLyricsOffsetToFileAsync();
    }

    private FrameTimeline? lyricFollow;
    private ScrollViewer? lyricsScrollViewer;
    private LyricLineRow? lyricFollowTarget;
    private double lyricScrollStart;
    private sealed record LyricEmphasis(double Size, double Opacity, double SecondaryOpacity)
    {
        public static LyricEmphasis Of(LyricLineRow row) => new(row.TextSize, row.TextOpacity, row.TranslationOpacity);

        public static LyricEmphasis Read(StackPanel panel) => new(((TextBlock)panel.Children[1]).FontSize,
            panel.Children[1].Opacity, panel.Children[2].Opacity);

        public static LyricEmphasis Lerp(LyricEmphasis from, LyricEmphasis to, double t) => new(
            from.Size + (to.Size - from.Size) * t,
            from.Opacity + (to.Opacity - from.Opacity) * t,
            from.SecondaryOpacity + (to.SecondaryOpacity - from.SecondaryOpacity) * t);

        public void ApplyTo(StackPanel panel)
        {
            ((TextBlock)panel.Children[1]).FontSize = Size;
            panel.Children[1].Opacity = Opacity;
            panel.Children[2].Opacity = SecondaryOpacity;
            panel.Children[3].Opacity = SecondaryOpacity;
        }
    }

    private readonly List<(StackPanel Panel, LyricEmphasis From, LyricEmphasis To)> lyricTweens = new();

    private static StackPanel? LyricPanel(DependencyObject? container) =>
        (container as ListViewItem)?.ContentTemplateRoot is StackPanel { Children.Count: 4 } panel ? panel : null;

    private void OnLyricContainerChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (LyricPanel(args.ItemContainer) is not StackPanel panel || args.Item is not LyricLineRow row) return;
        lyricTweens.RemoveAll(tween => ReferenceEquals(tween.Panel, panel));
        LyricEmphasis.Of(row).ApplyTo(panel);
    }

    private bool centerNextLyric;

    private void CenterLyricsOnEntry()
    {
        centerNextLyric = true;
        var primary = viewModel?.LyricsLines.FirstOrDefault(line => line.IsActive && !line.IsBackground);
        if (primary is not null) OnActiveLyricsChanged(primary);
    }

    /// <summary>
    /// The emphasized line grows while the list glides to keep it centred. The scroll
    /// target is re-measured every frame against the live layout, so the move ends
    /// exactly on the final position instead of correcting at the end.
    /// </summary>
    private void OnActiveLyricsChanged(LyricLineRow? primary)
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("LibraryPageView.xaml.OnActiveLyricsChanged");
        lyricTweens.Clear();
        if (LyricsList.ItemsPanelRoot is Panel panelRoot)
        {
            foreach (var container in panelRoot.Children)
            {
                if (LyricPanel(container) is not StackPanel panel ||
                    LyricsList.ItemFromContainer(container) is not LyricLineRow row) continue;
                var from = LyricEmphasis.Read(panel);
                var to = LyricEmphasis.Of(row);
                if (from != to) lyricTweens.Add((panel, from, to));
            }
        }

        var visible = IsLoaded && LyricsPanel.Visibility == Visibility.Visible;
        lyricsScrollViewer ??= FindTrackNavigationScrollViewer(LyricsList);
        lyricFollowTarget = visible ? primary : null;
        if (primary is not null && visible && (centerNextLyric || LyricsList.ContainerFromItem(primary) is null))
        {
            centerNextLyric = false;
            lyricFollow?.Stop();
            LyricsList.ScrollIntoView(primary, ScrollIntoViewAlignment.Leading);
            LyricsList.UpdateLayout();
            lyricsScrollViewer ??= FindTrackNavigationScrollViewer(LyricsList);
            ApplyLyricFollow(1);
            if (LyricsList.ContainerFromItem(primary) is null)
                DispatcherQueue.TryEnqueue(() => { if (lyricFollowTarget == primary) ApplyLyricFollow(1); });
            return;
        }

        lyricScrollStart = lyricsScrollViewer?.VerticalOffset ?? 0;
        lyricFollow ??= new FrameTimeline(0, ApplyLyricFollow);
        lyricFollow.SetValue(0);
        if (visible) lyricFollow.AnimateTo(1, 420, Motion.Decelerate);
        else lyricFollow.Jump(1);
    }

    private void ApplyLyricFollow(double progress)
    {
        // Emphasis settles in the first part of the move so the final centring is stable.
        var emphasisProgress = Math.Min(1, progress / 0.6);
        foreach (var (panel, from, to) in lyricTweens)
            LyricEmphasis.Lerp(from, to, emphasisProgress).ApplyTo(panel);
        if (progress >= 1) lyricTweens.Clear();

        if (lyricFollowTarget is null || lyricsScrollViewer is not ScrollViewer viewer ||
            LyricsList.ContainerFromItem(lyricFollowTarget) is not FrameworkElement container) return;
        var top = container.TransformToVisual(viewer).TransformPoint(new Windows.Foundation.Point(0, 0)).Y
            + viewer.VerticalOffset;
        var target = Math.Clamp(top - (viewer.ViewportHeight - container.ActualHeight) / 2, 0, viewer.ScrollableHeight);
        viewer.ChangeView(null, lyricScrollStart + (target - lyricScrollStart) * progress, null, true);
    }
}
