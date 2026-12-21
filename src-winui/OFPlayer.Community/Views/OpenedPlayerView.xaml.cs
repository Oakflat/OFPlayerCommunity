using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using OFPlayer_WinUI.Services;
using Windows.ApplicationModel.DataTransfer;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Storage;
using Windows.Storage.FileProperties;
using Windows.Storage.Pickers;
using Windows.UI.ViewManagement;

namespace OFPlayer_WinUI.Views;

public sealed partial class OpenedPlayerView : UserControl
{
    private readonly AccessibilitySettings accessibility = new();
    private readonly DispatcherQueueTimer positionTimer;
    private readonly DispatcherQueueTimer chromeHideTimer;
    private readonly DispatcherQueueTimer singleTapTimer;

    private OpenedFileHistory? history;
    private MediaPlayer? player;
    private OpenedFile? current;
    private MediaSource? source;
    private CancellationTokenSource? mediaLoadCts;
    private bool initialized;
    private bool started;
    private bool rememberCurrent;
    private int generation;
    private bool stageOpen;
    private bool currentIsVideo;
    private bool fillAspect;
    private bool showRemainingTime;
    private bool seekingSlider;
    private bool updatingControls;
    private bool pointerOverChrome;
    private bool chromeVisible = true;
    private bool historyDirty;
    private bool dragOverlayShown;
    private int activeFlyouts;
    private double savedVolume = 1.0;
    private double lastNonZeroVolume = 1.0;
    private double playbackRate = 1.0;
    private bool isMuted;
    private bool stringsSubscribed;
    private string mediaFilter = "all";
    private string? missingFilePath;
    private string? currentSubtitle;

    internal Func<Task>? AcquireOutput { get; set; }
    internal Func<IEnumerable<(string Id, string Name)>>? Targets { get; set; }
    internal Func<string, OpenedFile, Func<(long Position, bool Play)>, Task>? SendFile { get; set; }

    public OpenedPlayerView()
    {
        InitializeComponent();
        initialized = true;
        Files.ItemsSource = historyRows;
        DrawerFiles.ItemsSource = drawerRows;
        RegisterVideoGlassPanels();
        AttachTactileMotion();
        SyncVolumeControls();
        VolumeSlider.ValueChanged += VolumeSliderChanged;
        FlyoutVolumeSlider.ValueChanged += FlyoutVolumeSliderChanged;

        positionTimer = DispatcherQueue.CreateTimer();
        positionTimer.Interval = TimeSpan.FromMilliseconds(250);
        positionTimer.Tick += (_, _) =>
        {
            UpdatePlaybackProgress();
        };

        chromeHideTimer = DispatcherQueue.CreateTimer();
        chromeHideTimer.Interval = TimeSpan.FromMilliseconds(2800);
        chromeHideTimer.IsRepeating = false;
        chromeHideTimer.Tick += (_, _) => HideVideoChrome();

        singleTapTimer = DispatcherQueue.CreateTimer();
        singleTapTimer.Interval = TimeSpan.FromMilliseconds(210);
        singleTapTimer.IsRepeating = false;
        singleTapTimer.Tick += (_, _) => TogglePlayPauseInternal(showOsd: true);

        PositionSlider.AddHandler(PointerPressedEvent, new PointerEventHandler(SeekPointerPressed), handledEventsToo: true);
        PositionSlider.AddHandler(PointerReleasedEvent, new PointerEventHandler(SeekPointerEnded), handledEventsToo: true);
        PositionSlider.AddHandler(PointerCaptureLostEvent, new PointerEventHandler(SeekPointerEnded), handledEventsToo: true);
        PositionSlider.AddHandler(PointerCanceledEvent, new PointerEventHandler(SeekPointerCanceled), handledEventsToo: true);

        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs args)
    {
        if (!stringsSubscribed)
        {
            Localization.LanguageChanged += OnLanguageChanged;
            stringsSubscribed = true;
        }
        ApplyStrings();
        ApplyResponsiveLayout(ActualWidth, ActualHeight);
        ObserveOpenedPresentation();
        Refresh();
    }

    private void OnUnloaded(object sender, RoutedEventArgs args)
    {
        if (stringsSubscribed)
        {
            Localization.LanguageChanged -= OnLanguageChanged;
            stringsSubscribed = false;
        }
        positionTimer.Stop();
        chromeHideTimer.Stop();
        singleTapTimer.Stop();
        StopObservingOpenedPresentation();
    }

    private void OnLanguageChanged() => DispatcherQueue.TryEnqueue(() =>
    {
        ApplyStrings();
        Refresh();
    });

    internal Task OpenAsync(string path) => OpenInternalAsync(path, fromStart: false);

    private async Task OpenInternalAsync(string path, bool fromStart)
    {
        var stayOnStage = stageOpen;
        if (stayOnStage) ReleasePlayerOnly();
        else CloseFile(keepNotice: false);

        var request = generation;
        try
        {
            if (!OpenedFiles.Supported(path))
                throw new IOException(Localization.Get("opened.error"));

            var fullPath = Path.GetFullPath(path);
            if (!File.Exists(fullPath))
            {
                if (stayOnStage) CloseFile(keepNotice: true);
                ShowMissingFileNotice(fullPath);
                return;
            }

            var file = await StorageFile.GetFileFromPathAsync(fullPath);
            if (request != generation) return;
            if (AcquireOutput is not null) await AcquireOutput();
            if (request != generation) return;

            history ??= new OpenedFileHistory();
            var existing = history.Find(file.Path);
            var startPosition = fromStart ? 0 : existing?.Position ?? 0;
            current = new OpenedFile(file.Path, startPosition, existing?.Duration ?? 0, DateTimeOffset.UtcNow);
            rememberCurrent = true;
            currentIsVideo = current.IsVideo;
            fillAspect = false;
            currentSubtitle = current.FolderName;

            var engine = new MediaPlayer
            {
                AutoPlay = false,
                Volume = savedVolume,
                IsMuted = isMuted,
            };
            player = engine;

            engine.MediaOpened += (_, _) => DispatcherQueue.TryEnqueue(() =>
            {
                if (engine != player || current is null || !TryGetSession(out var session) || session is null) return;
                try
                {
                    session.PlaybackRate = playbackRate;
                    if (session.CanSeek && current.Position > 0)
                        session.Position = TimeSpan.FromMilliseconds(current.Position);
                    UpdatePlaybackProgress();
                    engine.Play();
                }
                catch (COMException) { }
                catch (ObjectDisposedException) { }
            });
            engine.PlaybackSession.PlaybackStateChanged += (_, _) => DispatcherQueue.TryEnqueue(() =>
            {
                if (engine != player || !TryGetSession(out var session) || session is null) return;
                var state = session.PlaybackState;
                if (state == MediaPlaybackState.Playing)
                {
                    started = true;
                    SetSendEnabled(true);
                    positionTimer.Start();
                    if (CanRenderOpenedStage && FrameServerPlayer == engine && !videoGlass.HasFrame) firstFrameTimer.Start();
                    ScheduleChromeHide();
                }
                else
                {
                    positionTimer.Stop();
                    firstFrameTimer.Stop();
                    ShowChrome(keepVisible: true);
                    if (state == MediaPlaybackState.Paused) RefreshVideoGlass(force: true);
                }
                UpdatePlayPauseLabels();
                UpdateAudioCoverBreathing();
                UpdatePlaybackProgress();
                if (state is MediaPlaybackState.Playing or MediaPlaybackState.Paused) Checkpoint();
            });
            engine.PlaybackSession.SeekCompleted += (_, _) => DispatcherQueue.TryEnqueue(() =>
            {
                if (engine != player) return;
                UpdatePlaybackProgress();
                Checkpoint();
                RefreshVideoGlass(force: true);
            });
            engine.MediaEnded += (_, _) => DispatcherQueue.TryEnqueue(() =>
            {
                if (engine != player) return;
                positionTimer.Stop();
                Checkpoint(ended: true);
                started = false;
                SetSendEnabled(false);
                UpdatePlayPauseLabels();
                UpdateAudioCoverBreathing();
                UpdatePlaybackProgress();
                ShowChrome(keepVisible: true);
            });
            engine.MediaFailed += (_, _) => DispatcherQueue.TryEnqueue(() =>
            {
                if (engine != player) return;
                if (engine == FrameServerPlayer && source is { } retrySource)
                {
                    UseSystemVideoSurface(engine, "media open failed in frame-server mode");
                    try
                    {
                        engine.Source = null;
                        engine.Source = retrySource;
                        return;
                    }
                    catch (COMException) { }
                }
                CloseFile();
                ShowHomeNotice(Localization.Get("opened.error"), InfoBarSeverity.Error);
            });

            ConfigureStageForMedia(current);
            if (!stayOnStage) EnterStage();
            if (current.IsVideo) AttachVideoFrameServer(engine);
            source = MediaSource.CreateFromStorageFile(file);
            engine.Source = source;

            mediaLoadCts?.Cancel();
            mediaLoadCts?.Dispose();
            mediaLoadCts = new CancellationTokenSource();
            _ = LoadMediaPresentationAsync(file, current, request, mediaLoadCts.Token);
        }
        catch (FileNotFoundException)
        {
            if (request == generation)
            {
                if (stayOnStage) CloseFile(keepNotice: true);
                ShowMissingFileNotice(path);
            }
        }
        catch (Exception ex)
        {
            if (request == generation)
            {
                CloseFile();
                ShowHomeNotice(Localization.Get("opened.error") + " " + ex.Message, InfoBarSeverity.Error);
            }
        }
    }

    private void ConfigureStageForMedia(OpenedFile item)
    {
        StageView.RequestedTheme = accessibility.HighContrast
            ? ElementTheme.Default
            : ElementTheme.Dark;

        StageTitleBlock.Visibility = item.IsVideo ? Visibility.Visible : Visibility.Collapsed;
        VideoBackdrop.Visibility = item.IsVideo ? Visibility.Visible : Visibility.Collapsed;
        Surface.Visibility = Visibility.Collapsed;
        Surface.Stretch = Stretch.Uniform;
        TopScrim.Visibility = item.IsVideo ? Visibility.Visible : Visibility.Collapsed;
        BottomScrim.Visibility = item.IsVideo ? Visibility.Visible : Visibility.Collapsed;
        AspectButton.Visibility = item.IsVideo ? Visibility.Visible : Visibility.Collapsed;

        AudioBackdrop.Visibility = item.IsVideo ? Visibility.Collapsed : Visibility.Visible;
        AudioStage.Visibility = item.IsVideo ? Visibility.Collapsed : Visibility.Visible;
        AudioCoverImage.Source = null;
        AudioCoverImage.Visibility = Visibility.Collapsed;
        AudioFallbackIcon.Visibility = Visibility.Visible;
        OpenedPlayerMotion.AnimateScale(AudioCoverFrame, 0.96f, durationMs: 0);

        MiniCoverImage.Source = null;
        MiniCoverImage.Visibility = Visibility.Collapsed;
        MiniMediaIcon.Glyph = item.MediaGlyph;
        MiniMediaIcon.Visibility = Visibility.Visible;

        ApplyStageMetadataText(item.DisplayTitle, item.FolderName, item.ExtensionBadge);
        SyncVolumeControls();
        SpeedLabel.Text = FormatRate(playbackRate);
        UpdatePlayPauseLabels();
        UpdateAspectLabels();
        DismissStageNoticeInternal();
        HideDrawer(immediate: true);
        ShowChrome(keepVisible: true);
    }

    private void ApplyStageMetadataText(string title, string subtitle, string formatBadge)
    {
        currentSubtitle = subtitle;
        StageTitle.Text = title;
        StageMeta.Text = string.IsNullOrEmpty(subtitle) ? formatBadge : $"{formatBadge} · {subtitle}";
        AudioTitle.Text = title;
        AudioSubtitle.Text = subtitle;
        AudioFormatText.Text = formatBadge;
        AudioFormatChip.Visibility = string.IsNullOrWhiteSpace(formatBadge) ? Visibility.Collapsed : Visibility.Visible;
        MiniTitle.Text = title;
    }

    private async Task LoadMediaPresentationAsync(StorageFile file, OpenedFile item, int request, CancellationToken ct)
    {
        try
        {
            if (item.IsVideo)
            {
                var video = await file.Properties.GetVideoPropertiesAsync().AsTask(ct);
                if (request != generation) return;
                var title = string.IsNullOrWhiteSpace(video.Title) ? item.DisplayTitle : video.Title.Trim();
                var meta = video.Width > 0 && video.Height > 0 ? $"{video.Width}×{video.Height}" : item.FolderName;
                ApplyStageMetadataText(title, meta, item.ExtensionBadge);
            }
            else
            {
                var music = await file.Properties.GetMusicPropertiesAsync().AsTask(ct);
                if (request != generation) return;
                var title = string.IsNullOrWhiteSpace(music.Title) ? item.DisplayTitle : music.Title.Trim();
                var parts = new[] { music.Artist?.Trim(), music.Album?.Trim() }
                    .Where(s => !string.IsNullOrWhiteSpace(s))
                    .ToArray();
                var subtitle = parts.Length > 0 ? string.Join(" · ", parts) : item.FolderName;
                ApplyStageMetadataText(title, subtitle, item.ExtensionBadge);
            }

            using var thumb = await file.GetThumbnailAsync(
                item.IsVideo ? ThumbnailMode.VideosView : ThumbnailMode.MusicView,
                512,
                ThumbnailOptions.UseCurrentScale).AsTask(ct);
            if (request != generation || thumb is null || thumb.Type != ThumbnailType.Image || thumb.Size is 0 or > 16 * 1024 * 1024) return;

            byte[] bytes;
            using (var input = thumb.AsStreamForRead())
            using (var copy = new MemoryStream((int)thumb.Size))
            {
                await input.CopyToAsync(copy, ct);
                bytes = copy.ToArray();
            }
            if (request != generation || bytes.Length == 0) return;

            using var mem = new Windows.Storage.Streams.InMemoryRandomAccessStream();
            await mem.WriteAsync(bytes.AsBuffer()).AsTask(ct);
            mem.Seek(0);
            var bitmap = new BitmapImage();
            await bitmap.SetSourceAsync(mem).AsTask(ct);
            if (request != generation) return;

            if (!item.IsVideo)
            {
                AudioCoverImage.Source = bitmap;
                AudioCoverImage.Visibility = Visibility.Visible;
                AudioFallbackIcon.Visibility = Visibility.Collapsed;
                Motion.FadeIn(AudioCoverImage, Motion.SlowMs);

            }
            MiniCoverImage.Source = bitmap;
            MiniCoverImage.Visibility = Visibility.Visible;
            MiniMediaIcon.Visibility = Visibility.Collapsed;
            Motion.FadeIn(MiniCoverImage, Motion.FastMs);
            if (item.IsVideo) await LoadVideoPosterAsync(bytes, request, ct);
            else await LoadAudioAmbientAsync(bytes, request, ct);
        }
        catch (OperationCanceledException) { }
        catch { }
    }

    private void Checkpoint(bool ended = false)
    {
        if (!started || current is null || history is null || !TryGetSession(out var session) || session is null) return;
        try
        {
            var duration = session.NaturalDuration > TimeSpan.Zero ? (long)session.NaturalDuration.TotalMilliseconds : current.Duration;
            var position = ended ? 0 : (long)session.Position.TotalMilliseconds;
            current = current with { Position = position, Duration = duration };
        }
        catch (COMException) { return; }
        catch (ObjectDisposedException) { return; }
        if (!rememberCurrent) return;

        history.Save(current, immediate: false);
        historyDirty = true;
        if (!stageOpen) UpdateContinueProgressInPlace(current);
    }

    private void ReleasePlayerOnly()
    {
        generation++;
        positionTimer.Stop();
        chromeHideTimer.Stop();
        singleTapTimer.Stop();
        mediaLoadCts?.Cancel();
        mediaLoadCts?.Dispose();
        mediaLoadCts = null;
        DetachVideoGlass();
        ReleaseAudioAmbient(keepPixels: false);
        Checkpoint();
        started = false;
        SetSendEnabled(false);

        var old = player;
        player = null;
        current = null;
        if (old is not null)
        {
            try { old.Pause(); } catch { }
            Surface.SetMediaPlayer(null);
            try { old.Source = null; old.Dispose(); } catch { }
        }
        source?.Dispose();
        source = null;
    }

    internal void CloseFile() => CloseFile(keepNotice: false);

    private void CloseFile(bool keepNotice)
    {
        ReleasePlayerOnly();
        history?.Flush();

        var wasStage = stageOpen;
        var hadMini = MiniBar.Visibility == Visibility.Visible;
        stageOpen = false;
        Surface.Visibility = Visibility.Collapsed;
        HideDrawer(immediate: true);
        DismissStageNoticeInternal();
        if (!keepNotice) DismissHomeNoticeInternal();

        if (wasStage)
        {
            Motion.DismissQuick(StageView, offsetY: 10, durationMs: 150);
            Motion.Show(HomeView, offsetY: -6, durationMs: 210, restart: true);
        }
        else
        {
            StageView.Visibility = Visibility.Collapsed;
            HomeView.Visibility = Visibility.Visible;
        }

        if (hadMini)
        {
            Motion.DismissQuick(MiniBar, offsetY: 22, durationMs: 150, completed: UpdateMiniBarInset);
        }
        else
        {
            MiniBar.Visibility = Visibility.Collapsed;
            UpdateMiniBarInset();
        }

        Refresh();
    }

    private async void Pick(object sender, RoutedEventArgs args)
    {
        try
        {
            var picker = new FileOpenPicker();
            foreach (var ext in OpenedFiles.Extensions) picker.FileTypeFilter.Add(ext);
            WinRT.Interop.InitializeWithWindow.Initialize(picker, PickerHost.MainWindowHandle);
            if (await picker.PickSingleFileAsync() is { } file) await OpenAsync(file.Path);
        }
        catch (Exception ex) { ShowActiveNotice(ex.Message, InfoBarSeverity.Error); }
    }

    private void DragFile(object sender, DragEventArgs args)
    {
        var accepted = args.DataView.Contains(StandardDataFormats.StorageItems);
        args.AcceptedOperation = accepted ? DataPackageOperation.Copy : DataPackageOperation.None;
        if (accepted && !dragOverlayShown)
        {
            dragOverlayShown = true;
            Motion.Show(DragOverlay, durationMs: 140);
            OpenedPlayerMotion.ShowZoom(DragCard, fromScale: 0.94f, offsetY: 6, durationMs: 180);
        }
        else if (!accepted && dragOverlayShown) HideDragOverlay();
    }

    private void DragFileLeave(object sender, DragEventArgs args) => HideDragOverlay();

    private void HideDragOverlay()
    {
        if (!dragOverlayShown) return;
        dragOverlayShown = false;
        Motion.DismissQuick(DragOverlay, 0, 0, durationMs: 130);
    }

    private async void DropFile(object sender, DragEventArgs args)
    {
        HideDragOverlay();
        try
        {
            if (args.DataView.Contains(StandardDataFormats.StorageItems) &&
                (await args.DataView.GetStorageItemsAsync()).FirstOrDefault() is StorageFile file)
                await OpenAsync(file.Path);
        }
        catch (Exception ex) { ShowActiveNotice(ex.Message, InfoBarSeverity.Error); }
    }
}
