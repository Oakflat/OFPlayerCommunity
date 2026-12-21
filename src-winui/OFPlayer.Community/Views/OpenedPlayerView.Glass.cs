using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using OFPlayer_WinUI.Services;
using OFPlayer_WinUI.Views.Backdrop;
using Windows.Foundation;
using Windows.Media.Playback;

namespace OFPlayer_WinUI.Views;

public sealed partial class OpenedPlayerView
{
    private OpenedVideoGlass videoGlass = null!;
    private DispatcherQueue presentationQueue = null!;
    private XamlRoot? presentationRoot;
    private bool hostVisible;
    private DispatcherQueueTimer firstFrameTimer = null!;
    private sealed class FrameFeed(MediaPlayer player)
    {
        public MediaPlayer Player { get; } = player;
        public long AvailableFrame;
        public int SubtitleDirty;
        public int HasSubtitleEvents;
    }

    private volatile FrameFeed? frameFeed;
    private MediaPlayer? FrameServerPlayer => frameFeed?.Player;
    private volatile bool videoNotificationsEnabled;
    private bool presentationSuspended, videoGlassActive, videoGlassRecovering;
    private int videoDrawQueued;
    private long presentedFrame, lastVideoGlassTick;
    private readonly List<(Border Panel, bool Strong, ImageBrush Brush)> videoGlassPanels = [];

    private bool CanRenderOpenedStage => stageOpen && IsLoaded && hostVisible && !presentationSuspended;
    private bool CanRenderVideoGlass => CanRenderOpenedStage && currentIsVideo && !accessibility.HighContrast
        && (chromeVisible || DrawerHost.Visibility == Visibility.Visible);

    private void RegisterVideoGlassPanels()
    {
        videoGlass = new(VideoFrameSurface);
        presentationQueue = DispatcherQueue;
        firstFrameTimer = presentationQueue.CreateTimer();
        firstFrameTimer.IsRepeating = false;
        firstFrameTimer.Interval = TimeSpan.FromSeconds(2);
        firstFrameTimer.Tick += (_, _) =>
        {
            if (CanRenderOpenedStage && !videoGlass.HasFrame && FrameServerPlayer is { } engine && IsPlaying)
                UseSystemVideoSurface(engine, "no frame arrived");
        };
        VideoFrameSurface.SizeChanged += (_, _) => RefreshVideoPresentation();
        VideoFrameSurface.CompositionScaleChanged += (_, _) => RefreshVideoPresentation();
        foreach (var (panel, strong) in new (Border, bool)[]
        {
            (StageDock, false), (TopActionsPill, false), (StageOsd, false), (HistoryDrawer, true),
        })
        {
            var brush = new ImageBrush { Stretch = Stretch.Fill, Transform = new CompositeTransform() };
            videoGlassPanels.Add((panel, strong, brush));
            panel.SizeChanged += (_, _) => UpdateVideoGlassLayout();
        }
    }

    private void AttachVideoFrameServer(MediaPlayer engine)
    {
        Surface.SetMediaPlayer(null);
        Surface.Visibility = Visibility.Collapsed;
        frameFeed = new(engine);
        VideoFrameSurface.Visibility = Visibility.Visible;
        try
        {
            if (CanRenderOpenedStage) videoGlass.Start();
            engine.IsVideoFrameServerEnabled = true;
            engine.VideoFrameAvailable += OnVideoFrameAvailable;
            engine.SubtitleFrameChanged += OnVideoSubtitleChanged;
            videoNotificationsEnabled = CanRenderOpenedStage;
        }
        catch (Exception error)
        {
            UseSystemVideoSurface(engine, error.Message);
        }
    }

    private void StopVideoFrameServer()
    {
        videoNotificationsEnabled = false;
        firstFrameTimer.Stop();
        var engine = FrameServerPlayer;
        frameFeed = null;
        if (engine is null) return;
        engine.VideoFrameAvailable -= OnVideoFrameAvailable;
        engine.SubtitleFrameChanged -= OnVideoSubtitleChanged;
        try { engine.IsVideoFrameServerEnabled = false; }
        catch (Exception error) { PreviewLog.Write($"opened video could not disable frame server: {error.Message}"); }
    }

    private void UseSystemVideoSurface(MediaPlayer engine, string reason)
    {
        if (engine != FrameServerPlayer) return;
        PreviewLog.Write($"opened video GPU fallback: {reason}");
        StopVideoFrameServer();
        ReleaseVideoSurfaces();
        VideoFrameSurface.Visibility = Visibility.Collapsed;
        Surface.SetMediaPlayer(engine);
        Surface.Visibility = Visibility.Visible;
        RefreshVideoGlass(force: true);
    }

    private void OnVideoFrameAvailable(MediaPlayer sender, object args)
    {
        if (frameFeed is not { } feed || sender != feed.Player) return;
        Interlocked.Increment(ref feed.AvailableFrame);
        QueueVideoFrame();
    }

    private void OnVideoSubtitleChanged(MediaPlayer sender, object args)
    {
        if (frameFeed is not { } feed || sender != feed.Player) return;
        Volatile.Write(ref feed.HasSubtitleEvents, 1);
        Interlocked.Exchange(ref feed.SubtitleDirty, 1);
        QueueVideoFrame();
    }

    private void QueueVideoFrame()
    {
        if (!videoNotificationsEnabled || Interlocked.Exchange(ref videoDrawQueued, 1) != 0) return;
        if (!presentationQueue.TryEnqueue(() =>
        {
            Interlocked.Exchange(ref videoDrawQueued, 0);
            DrawVideoFrame(refresh: false);
        })) Interlocked.Exchange(ref videoDrawQueued, 0);
    }

    private void RefreshVideoPresentation()
    {
        DrawVideoFrame(refresh: true);
        RefreshVideoGlass(force: true);
    }

    private void DrawVideoFrame(bool refresh)
    {
        if (!CanRenderOpenedStage || frameFeed is not { } feed || feed.Player != player) return;
        var engine = feed.Player;
        var frame = Interlocked.Read(ref feed.AvailableFrame);
        if (frame == 0) return;
        try
        {
            try { Draw(); }
            catch (Exception error) when (BackdropInterop.IsDeviceLost(error))
            {
                ReleaseVideoSurfaces();
                Draw();
            }
        }
        catch (Exception error) { UseSystemVideoSurface(engine, error.Message); }

        void Draw()
        {
            var newFrame = presentedFrame != frame || !videoGlass.HasFrame;
            var copied = false;
            if (newFrame || refresh)
            {
                var session = engine.PlaybackSession;
                var width = checked((int)session.NaturalVideoWidth);
                var height = checked((int)session.NaturalVideoHeight);
                if (width <= 0 || height <= 0) return;
                copied = videoGlass.CopyFrame(engine, width, height, fillAspect, newFrame);
                if (copied)
                {
                    presentedFrame = frame;
                    firstFrameTimer.Stop();
                }
            }
            if (!videoGlass.HasFrame) return;
            var subtitle = Interlocked.Exchange(ref feed.SubtitleDirty, 0) != 0;
            if (subtitle || (refresh && copied && Volatile.Read(ref feed.HasSubtitleEvents) != 0))
                videoGlass.RefreshSubtitles(engine);
            if (copied || subtitle || refresh) videoGlass.Present(StageView.ActualWidth, StageView.ActualHeight, fillAspect);
            if (copied && !refresh) RefreshVideoGlass(force: false);
        }
    }

    private async Task LoadVideoPosterAsync(byte[] bytes, int request, CancellationToken cancellation)
    {
        var poster = await BackdropBitmap.DecodeAsync(bytes, 160, cancellation);
        if (request != generation || cancellation.IsCancellationRequested || poster is null) return;
        videoGlass.UsePoster(poster);
        if (!videoGlass.HasFrame) RefreshVideoGlass(force: true);
    }

    private void RefreshVideoGlass(bool force)
    {
        if (!CanRenderVideoGlass || !videoGlass.HasPicture) return;
        var now = Environment.TickCount64;
        if (!force && now - lastVideoGlassTick < 80) return;
        lastVideoGlassTick = now;

        try
        {
            if (!videoGlass.Render(StageView.ActualWidth, StageView.ActualHeight, fillAspect)) return;
            videoGlassRecovering = false;
            var changed = !videoGlassActive;
            videoGlassActive = true;
            foreach (var (panel, strong, brush) in videoGlassPanels)
            {
                var image = strong ? videoGlass.Strong : videoGlass.Light;
                if (brush.ImageSource != image) brush.ImageSource = image;
                if (changed) panel.Background = brush;
            }
            if (changed || force) UpdateVideoGlassLayout();
        }
        catch (Exception error) when (BackdropInterop.IsDeviceLost(error) && FrameServerPlayer is not null && !videoGlassRecovering)
        {
            videoGlassRecovering = true;
            ReleaseVideoSurfaces();
            QueueVideoFrame();
        }
        catch (Exception error)
        {
            PreviewLog.Write($"opened video glass failed: {error.Message}");
            ClearVideoGlassBrushes();
            if (BackdropInterop.IsDeviceLost(error))
            {
                if (FrameServerPlayer is { } engine) UseSystemVideoSurface(engine, error.Message);
                else videoGlass.ReleaseDevice();
            }
            else videoGlass.ReleaseGlass();
        }
    }

    private void UpdateVideoGlassLayout()
    {
        if (!videoGlassActive || !IsLoaded || !StageView.IsLoaded || StageView.ActualWidth <= 0 || StageView.ActualHeight <= 0) return;
        foreach (var (panel, _, brush) in videoGlassPanels)
        {
            if (!panel.IsLoaded || panel.Visibility != Visibility.Visible || panel.ActualWidth <= 0 || panel.ActualHeight <= 0) continue;
            try
            {
                var origin = StageView.TransformToVisual(panel).TransformPoint(new Point(0, 0));
                var transform = (CompositeTransform)brush.Transform;
                var sx = StageView.ActualWidth / panel.ActualWidth;
                var sy = StageView.ActualHeight / panel.ActualHeight;
                if (Math.Abs(transform.ScaleX - sx) > 0.001) transform.ScaleX = sx;
                if (Math.Abs(transform.ScaleY - sy) > 0.001) transform.ScaleY = sy;
                if (Math.Abs(transform.TranslateX - origin.X) > 0.1) transform.TranslateX = origin.X;
                if (Math.Abs(transform.TranslateY - origin.Y) > 0.1) transform.TranslateY = origin.Y;
            }
            catch (ArgumentException) { }
        }
    }

    private void ClearVideoGlassBrushes()
    {
        if (!videoGlassActive) return;
        videoGlassActive = false;
        foreach (var (panel, _, brush) in videoGlassPanels)
        {
            brush.ImageSource = null;
            panel.ClearValue(Border.BackgroundProperty);
        }
    }

    private void ReleaseVideoSurfaces()
    {
        ClearVideoGlassBrushes();
        videoGlass.ReleaseDevice();
        presentedFrame = lastVideoGlassTick = 0;
        if (frameFeed is { } feed) Interlocked.Exchange(ref feed.SubtitleDirty, Volatile.Read(ref feed.HasSubtitleEvents));
    }

    private void DetachVideoGlass()
    {
        StopVideoFrameServer();
        ClearVideoGlassBrushes();
        videoGlass.Dispose();
        VideoFrameSurface.Visibility = Visibility.Collapsed;
        videoGlassRecovering = false;
        presentedFrame = lastVideoGlassTick = 0;
    }

    private void SuspendStageRendering()
    {
        videoNotificationsEnabled = false;
        firstFrameTimer.Stop();
        videoGlassRecovering = false;
        ReleaseVideoSurfaces();
        ReleaseAudioAmbient(keepPixels: true);
    }

    private void ResumeStageRendering()
    {
        if (!CanRenderOpenedStage) return;
        videoNotificationsEnabled = FrameServerPlayer is not null;
        if (videoNotificationsEnabled && IsPlaying && !videoGlass.HasFrame) firstFrameTimer.Start();
        RefreshVideoPresentation();
        RestoreAudioAmbient();
    }

    internal void SetPresentationSuspended(bool suspended)
    {
        if (presentationSuspended == suspended) return;
        presentationSuspended = suspended;
        if (suspended) SuspendStageRendering();
        else ResumeStageRendering();
    }

    internal void RefreshStageContrast()
    {
        StageView.RequestedTheme = accessibility.HighContrast ? ElementTheme.Default : ElementTheme.Dark;
        if (accessibility.HighContrast)
        {
            ClearVideoGlassBrushes();
            videoGlass.ReleaseGlass();
            ReleaseAudioAmbient(keepPixels: true);
        }
        else ResumeStageRendering();
    }

    private void ObserveOpenedPresentation()
    {
        presentationRoot = XamlRoot;
        hostVisible = presentationRoot?.IsHostVisible == true;
        if (presentationRoot is not null) presentationRoot.Changed += OpenedRootChanged;
        CompositionTarget.SurfaceContentsLost += OpenedSurfaceContentsLost;
        ResumeStageRendering();
    }

    private void StopObservingOpenedPresentation()
    {
        CompositionTarget.SurfaceContentsLost -= OpenedSurfaceContentsLost;
        if (presentationRoot is not null) presentationRoot.Changed -= OpenedRootChanged;
        presentationRoot = null;
        hostVisible = false;
        SuspendStageRendering();
    }

    private void OpenedRootChanged(XamlRoot sender, XamlRootChangedEventArgs args)
    {
        if (hostVisible == sender.IsHostVisible) return;
        hostVisible = sender.IsHostVisible;
        if (hostVisible) ResumeStageRendering();
        else SuspendStageRendering();
    }

    private void OpenedSurfaceContentsLost(object? sender, object args)
    {
        SuspendStageRendering();
        ResumeStageRendering();
    }
}
