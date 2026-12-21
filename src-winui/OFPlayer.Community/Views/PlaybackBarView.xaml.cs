using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using OFPlayer_WinUI.Services;
using OFPlayer_WinUI.ViewModels;
using OFPlayer.WinUI.Core.Playback;

namespace OFPlayer_WinUI.Views;

/// <summary>
/// The persistent playback bar: what is playing, the transport, and the tools that
/// belong to the playing track (lyrics, queue, output, volume, details, immersive).
/// Page switching never swaps the playing item. On a narrow bar the lesser tools
/// move into the More menu instead of crowding or clipping the row.
/// </summary>
public sealed partial class PlaybackBarView : UserControl
{
    protected override Windows.Foundation.Size MeasureOverride(Windows.Foundation.Size availableSize)
    {
        using var perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("layout.playback.measure");
        return base.MeasureOverride(availableSize);
    }

    protected override Windows.Foundation.Size ArrangeOverride(Windows.Foundation.Size finalSize)
    {
        using var perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("layout.playback.arrange");
        return base.ArrangeOverride(finalSize);
    }

    private MainViewModel? viewModel;
    private bool updatingControls;
    private readonly PlaybackSeekInteraction seekInteraction = new();
    private bool seekDispatchQueued;
    private int seekPreviewChanges;
    private bool isAdjustingVolume;
    private bool sendingVolume;
    private double? pendingVolume;
    private bool applyQueued;
    private readonly SymbolIcon playIcon = new(Symbol.Play);
    private bool presentationActive = true;

    internal void SetChristmasAccent(bool active) =>
        ChristmasHairline.Visibility = active ? Visibility.Visible : Visibility.Collapsed;

    internal void SetPresentationActive(bool active)
    {
        presentationActive = active;
        if (active) Apply();
        else
        {
            seekInteraction.Cancel();
            CancelTrackTransition();
        }
    }
    private string cachedTrackLayout = "";
    private double cachedTrackDuration;
    private Microsoft.UI.Xaml.Shapes.Rectangle? seekTrackRect;
    private Microsoft.UI.Xaml.Controls.Primitives.Thumb? seekThumb;

    public event EventHandler? DetailsRequested;

    public event EventHandler? ImmersiveRequested;

    /// <summary>The shell navigates to the queue; the sidebar selection shows where it lives.</summary>
    public event EventHandler? QueueRequested;

    public PlaybackBarView()
    {
        InitializeComponent();
        PlayButton.Content = playIcon;
        // Slider/Thumb handles pointer events internally. Observe those events too.
        SeekSlider.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(SeekPointerPressed), true);
        SeekSlider.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler(SeekPointerCaptureLost), true);
        SeekSlider.AddHandler(UIElement.PointerCaptureLostEvent, new PointerEventHandler(SeekPointerCaptureLost), true);
        SeekSlider.AddHandler(UIElement.PointerCanceledEvent, new PointerEventHandler(SeekPointerCanceled), true);
        SeekSlider.AddHandler(UIElement.KeyDownEvent, new KeyEventHandler(SeekKeyDown), true);
        VolumeSlider.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(VolumePointerPressed), true);
        VolumeSlider.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler(VolumePointerCaptureLost), true);
        VolumeSlider.AddHandler(UIElement.PointerCaptureLostEvent, new PointerEventHandler(VolumePointerCaptureLost), true);
        VolumeSlider.AddHandler(UIElement.PointerCanceledEvent, new PointerEventHandler(VolumePointerCaptureLost), true);
        VolumeSlider.Unloaded += (_, _) => isAdjustingVolume = false;
        // The thumb's tooltip reads as a clock, the same as the position text it previews.
        SeekSlider.ThumbToolTipValueConverter = new PlaybackClockConverter();
        BufferStatusLine.OpacityTransition = new ScalarTransition { Duration = TimeSpan.FromMilliseconds(167) };
        ActualThemeChanged += (_, _) => { cachedTrackLayout = ""; seekTrackRect = null; seekThumb = null; ApplyCachedTrack(); };
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs args)
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("PlaybackBarView.xaml.OnLoaded");
        viewModel = MainViewModel.Active;

        if (viewModel is null)
        {
            return;
        }

        viewModel.PropertyChanged += OnViewModelPropertyChanged;
        Localization.LanguageChanged += Apply;
        Apply();
    }

    private void OnUnloaded(object sender, RoutedEventArgs args)
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("PlaybackBarView.xaml.OnUnloaded");
        seekInteraction.Cancel();
        CancelTrackTransition();
        Localization.LanguageChanged -= Apply;
        if (viewModel is not null)
        {
            viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        }
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (!presentationActive) return;
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("PlaybackBarView.xaml.OnViewModelPropertyChanged");
        switch (args.PropertyName)
        {
            case nameof(MainViewModel.Playback):
                ApplyProgress();
                break;
            case nameof(MainViewModel.IsPlaying):
            case nameof(MainViewModel.CanPlay):
            case nameof(MainViewModel.CanSkip):
            case nameof(MainViewModel.PlaybackLabel):
            case nameof(MainViewModel.PlayModeLabel):
            case nameof(MainViewModel.ShuffleLabel):
            case nameof(MainViewModel.RepeatModeLabel):
            case nameof(MainViewModel.RepeatPolicyStatus):
            case nameof(MainViewModel.OutputDeviceLabel):
            case nameof(MainViewModel.IsConnected):
            case nameof(MainViewModel.CurrentTrackDetail):
            case nameof(MainViewModel.PlaybackArtwork):
            case nameof(MainViewModel.PlaybackArtist):
            case nameof(MainViewModel.IsPlaybackBuffering):
            case nameof(MainViewModel.IsLyricsVisible):
                if (applyQueued) break;
                applyQueued = DispatcherQueue.TryEnqueue(() =>
                {
                    applyQueued = false;
                    if (IsLoaded) Apply();
                });
                break;
        }
    }

    private void Apply()
    {
        if (!presentationActive) return;
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("PlaybackBarView.xaml.Apply");
        if (viewModel is null)
        {
            return;
        }

        updatingControls = true;
        seekInteraction.ObserveTrack(viewModel.Playback.ActiveTrackId);
        SeekSlider.Maximum = Math.Max(1, viewModel.Playback.DurationSeconds);
        if (seekInteraction.PreviewSeconds is null)
            SeekSlider.Value = Math.Clamp(viewModel.Playback.PositionSeconds, 0, SeekSlider.Maximum);

        SeekSlider.IsEnabled = SeekControlReady;
        VolumeSlider.IsEnabled = viewModel.IsConnected;

        if (!isAdjustingVolume && !sendingVolume && pendingVolume is null && viewModel.IsConnected)
        {
            VolumeSlider.Value = Math.Clamp(viewModel.Playback.Volume * 100.0, 0, 100);
        }

        updatingControls = false;

        var text = Localization.Get;
        PlayButton.IsEnabled = viewModel.CanPlay;
        BufferingRing.IsActive = viewModel.IsPlaybackBuffering;
        ApplyCachedTrack();
        ApplyBufferStatus();
        ToolTipService.SetToolTip(BufferingRing, viewModel.IsPlaybackBuffering ? text("player.buffering") : null);
        var symbol = viewModel.IsPlaying ? Symbol.Pause : Symbol.Play;
        if (playIcon.Symbol != symbol) playIcon.Symbol = symbol;
        SetLabel(PlayButton, text(viewModel.IsPlaying ? "player.pause" : "player.play"));
        SetLabel(PreviousButton, text("player.previous"));
        SetLabel(NextButton, text("player.next"));
        SetLabel(LyricsButton, text(viewModel.IsLyricsVisible ? "player.lyrics.hide" : "player.lyrics"));
        SetLabel(QueueButton, text("player.queue"));
        SetLabel(VolumeButton, text("player.volume"));
        ToolTipService.SetToolTip(CurrentTrack, text("player.details"));
        SetLabel(ImmersiveButton, text("player.immersive"));
        SetLabel(BarMoreButton, text("common.more"));
        VolumeLabel.Text = text("player.volume");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(VolumeSlider, text("player.volume"));
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(SeekSlider, text("player.position"));
        LyricsButton.IsEnabled = viewModel.IsConnected;
        QueueButton.IsEnabled = viewModel.IsConnected;
        // Lyrics on, the icon takes the accent; off, the button's own colour like its neighbours.
        if (viewModel.IsLyricsVisible) WindowTheme.Brush(LyricsIcon, "Foreground", "AccentTextFillColorPrimaryBrush");
        else LyricsIcon.ClearValue(StyleProperty);
        PreviousButton.IsEnabled = viewModel.CanSkip;
        NextButton.IsEnabled = viewModel.CanSkip;
        ShuffleButton.IsEnabled = RepeatButton.IsEnabled = viewModel.IsConnected;
        RepeatIcon.Visibility = Visibility.Visible;
        PlayModeProgress.Visibility = Visibility.Collapsed;
        PlayModeProgress.IsActive = false;
        // E8EE RepeatAll, E8ED RepeatOne, F5E7 RepeatOff, E8B1 Shuffle.
        // Show the current mode, including a restored preference, rather than
        // leaving the button on the RepeatAll icon after every click.
        var modeGlyph = viewModel.RepeatMode switch
        {
            PlaybackOrder.RepeatOne => '\uE8ED',
            PlaybackOrder.RepeatNone => '\uF5E7',
            _ => '\uE8EE',
        };
        RepeatIcon.Glyph = modeGlyph.ToString();
        WindowTheme.Brush(ShuffleIcon, "Foreground", viewModel.ShuffleEnabled ? "AccentTextFillColorPrimaryBrush" : "TextFillColorSecondaryBrush");
        WindowTheme.Brush(RepeatIcon, "Foreground", viewModel.RepeatMode != PlaybackOrder.RepeatNone ? "AccentTextFillColorPrimaryBrush" : "TextFillColorSecondaryBrush");
        ShuffleIndicator.Visibility = viewModel.ShuffleEnabled ? Visibility.Visible : Visibility.Collapsed;
        LyricsIndicator.Visibility = viewModel.IsLyricsVisible ? Visibility.Visible : Visibility.Collapsed;
        SetLabel(ShuffleButton, viewModel.ShuffleLabel);
        SetLabel(RepeatButton, viewModel.RepeatModeLabel);
        DeviceButton.IsEnabled = viewModel.IsConnected;
        DeviceLabel.Text = viewModel.OutputDeviceLabel;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(DeviceButton,
            Localization.Format("player.output.named", ("device", viewModel.OutputDeviceLabel)));
        UpdatePositionText();
        _ = UpdateTrackPresentationAsync();
    }

    // ---- cache track and recovery line ----

    private void CacheTrackSizeChanged(object sender, SizeChangedEventArgs args) => ApplyCachedTrack();

    /// <summary>
    /// Draws the unbuffered track and the cached ranges the native player reports, in the
    /// slider's own track geometry: a range sits under the thumb positions it covers. Only
    /// what was reported is drawn; holes stay holes and an unknown cache draws nothing.
    /// </summary>
    private void ApplyCachedTrack()
    {
        if (viewModel is null) return;
        var (left, top, width, height, _) = SeekTrackGeometry();
        var enabled = SeekSlider.IsEnabled;
        var layout = FormattableString.Invariant($"{left:F1},{top:F1},{width:F1},{height:F1},{enabled}");
        if (layout == cachedTrackLayout) return;
        cachedTrackLayout = layout;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetHelpText(SeekSlider, string.Empty);

        CachedTrack.Children.Clear();
        if (width <= 0) return;
        var radius = height / 2;
        var track = WindowTheme.Brush(new Microsoft.UI.Xaml.Shapes.Rectangle
        {
            Width = width, Height = height, RadiusX = radius, RadiusY = radius,
        }, "Fill", enabled ? "ControlStrongFillColorDefaultBrush" : "ControlStrongFillColorDisabledBrush");
        Canvas.SetLeft(track, left); Canvas.SetTop(track, top);
        CachedTrack.Children.Add(track);
    }

    /// <summary>
    /// Where the slider's track is inside <see cref="CachedTrack"/>, and how far the thumb centre
    /// stays from each end of it. Read from the slider's template so the layers cannot drift.
    /// </summary>
    private (double Left, double Top, double Width, double Height, double Inset) SeekTrackGeometry()
    {
        seekTrackRect ??= FindTemplatePart<Microsoft.UI.Xaml.Shapes.Rectangle>(SeekSlider, "HorizontalTrackRect");
        seekThumb ??= FindTemplatePart<Microsoft.UI.Xaml.Controls.Primitives.Thumb>(SeekSlider, "HorizontalThumb");
        var inset = seekThumb is { ActualWidth: > 0 } thumb ? thumb.ActualWidth / 2 : 9;
        if (seekTrackRect is { ActualWidth: > 0, ActualHeight: > 0 } rect && rect.XamlRoot is not null)
        {
            try
            {
                var origin = rect.TransformToVisual(CachedTrack).TransformPoint(new Windows.Foundation.Point(0, 0));
                return (origin.X, origin.Y, rect.ActualWidth, rect.ActualHeight, inset);
            }
            catch (ArgumentException)
            {
                // Not laid out together yet; the next size change draws it in place.
            }
        }
        return (0, (CachedTrack.ActualHeight - 4) / 2, CachedTrack.ActualWidth, 4, inset);
    }

    private static T? FindTemplatePart<T>(DependencyObject root, string name) where T : FrameworkElement
    {
        var count = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(root);
        for (var index = 0; index < count; index++)
        {
            var child = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(root, index);
            if (child is T match && match.Name == name) return match;
            if (FindTemplatePart<T>(child, name) is { } nested) return nested;
        }
        return null;
    }

    /// <summary>
    /// The line under the track. Routine catch-up is said only once it outlasts a short grace;
    /// a lost connection or a spent recovery budget is said at once. The room's pause clears it
    /// at once, and audio that moves again clears it when the native player says so.
    /// </summary>
    private void ApplyBufferStatus()
    {
        BufferStatusRow.Visibility = Visibility.Collapsed;
        BufferStatusLine.Opacity = 0;
        BufferRetry.IsEnabled = false;
    }

    private void RetryBuffering(object sender, RoutedEventArgs args) { }

    private void ApplyProgress()
    {
        if (!presentationActive) return;
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("PlaybackBarView.xaml.ApplyProgress");
        if (viewModel is null) return;
        seekInteraction.ObserveTrack(viewModel.Playback.ActiveTrackId);
        updatingControls = true;
        SeekSlider.Maximum = Math.Max(1, viewModel.Playback.DurationSeconds);
        if (seekInteraction.PreviewSeconds is null)
            SeekSlider.Value = Math.Clamp(viewModel.Playback.PositionSeconds, 0, SeekSlider.Maximum);
        if (!isAdjustingVolume && !sendingVolume && pendingVolume is null && viewModel.IsConnected)
            VolumeSlider.Value = Math.Clamp(viewModel.Playback.Volume * 100, 0, 100);
        updatingControls = false;
        UpdatePositionText();
        // Cached ranges are placed by duration; a new song's duration can arrive with progress alone.
        if (viewModel.Playback.DurationSeconds != cachedTrackDuration)
        {
            cachedTrackDuration = viewModel.Playback.DurationSeconds;
            ApplyCachedTrack();
        }
    }

    private void UpdatePositionText()
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("PlaybackBarView.xaml.UpdatePositionText");
        if (viewModel is null) return;
        var position = seekInteraction.PreviewSeconds ?? viewModel.Playback.PositionSeconds;
        var text = $"{FormatTime(position)} / {FormatTime(viewModel.Playback.DurationSeconds)}";
        if (PositionText.Text != text) PositionText.Text = text;
    }

    internal static string FormatTime(double seconds)
    {
        var safe = seconds > 0 && double.IsFinite(seconds) ? seconds : 0;
        return TimeSpan.FromSeconds(safe).ToString(@"m\:ss");
    }

    private async void TogglePlayback(object sender, RoutedEventArgs args)
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.BeginOperation("PlaybackBarView.xaml.TogglePlayback");
        if (viewModel is not null)
        {
            await viewModel.TogglePlaybackAsync();
        }
    }

    private async void PlayNext(object sender, RoutedEventArgs args)
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.BeginOperation("PlaybackBarView.xaml.PlayNext");
        if (viewModel is not null)
        {
            await viewModel.PlayNextAsync();
        }
    }

    private async void PlayPrevious(object sender, RoutedEventArgs args)
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.BeginOperation("PlaybackBarView.xaml.PlayPrevious");
        if (viewModel is not null)
        {
            await viewModel.PlayPreviousAsync();
        }
    }

    private void ToggleShuffle(object sender, RoutedEventArgs args) => viewModel?.ToggleShuffle();
    private void CycleRepeatMode(object sender, RoutedEventArgs args) => viewModel?.CycleRepeatMode();
    private void MetadataTapped(object sender, TappedRoutedEventArgs args) => args.Handled = true;
    private void NowArtistClicked(object sender, RoutedEventArgs args)
    {
        if (viewModel is { CanNavigateLocalMetadata: true, CurrentTrackDetail: { } detail } model)
            CatalogLinks.OpenArtists(NowArtist, detail.Artists, model);
    }
    private async void NowAlbumClicked(object sender, RoutedEventArgs args)
    {
        if (viewModel is { CanNavigateLocalMetadata: true, CurrentTrackDetail: { } detail } model)
            await model.NavigateToAlbumAsync(detail.Album);
    }

    private void NowPlayingTapped(object sender, Microsoft.UI.Xaml.Input.TappedRoutedEventArgs args)
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.BeginOperation("PlaybackBarView.xaml.NowPlayingTapped");
        if (viewModel?.Playback.ActiveTrackId is null) return;
        DetailsRequested?.Invoke(this, EventArgs.Empty);
    }

    private void RequestImmersive(object sender, RoutedEventArgs args)
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.BeginOperation("PlaybackBarView.xaml.RequestImmersive");
        ImmersiveRequested?.Invoke(this, EventArgs.Empty);
    }

    private void RequestQueue(object sender, RoutedEventArgs args)
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.BeginOperation("PlaybackBarView.xaml.RequestQueue");
        QueueRequested?.Invoke(this, EventArgs.Empty);
    }

    private async void ToggleLyrics(object sender, RoutedEventArgs args)
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.BeginOperation("PlaybackBarView.xaml.ToggleLyrics");
        if (viewModel is not null) await viewModel.ToggleLyricsAsync();
    }

    private static void SetLabel(Control control, string label)
    {
        if (ToolTipService.GetToolTip(control) as string != label) ToolTipService.SetToolTip(control, label);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(control, label);
    }

    // ---- narrow bar: lesser tools move into the More menu ----

    private int toolTier = 2;

    private void BarSizeChanged(object sender, SizeChangedEventArgs args)
    {
        // 2: lyrics, queue, volume, immersive; 1: lyrics, volume, immersive; 0: volume only. The transport never yields.
        var tier = args.NewSize.Width >= 780 ? 2 : args.NewSize.Width >= 560 ? 1 : 0;
        if (tier == toolTier) return;
        toolTier = tier;
        QueueButton.Visibility = tier == 2 ? Visibility.Visible : Visibility.Collapsed;
        var some = tier >= 1 ? Visibility.Visible : Visibility.Collapsed;
        LyricsButton.Visibility = ImmersiveButton.Visibility = some;
    }
}
