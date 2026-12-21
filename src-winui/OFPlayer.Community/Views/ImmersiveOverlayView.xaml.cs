using System.ComponentModel;
using System.Diagnostics;
using System.Numerics;
using System.Text.Json;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using OFPlayer.WinUI.Core.Lyrics;
using OFPlayer_WinUI.Models;
using OFPlayer_WinUI.Services;
using OFPlayer_WinUI.ViewModels;
using OFPlayer_WinUI.Views.Immersive;
using Windows.UI;

namespace OFPlayer_WinUI.Views;

/// <summary>
/// Pure native WinUI 3 in-window immersive player overlay: Direct3D 11 flowing mesh
/// cover backdrop, damped TTML/LRC lyrics viewport, auto-hiding playback controls,
/// and native Up-Next search card with Shelf Cat. Input, footer auto-hide, and
/// responsive stage transitions live in <c>ImmersiveOverlayView.Input.cs</c>.
/// </summary>
public sealed partial class ImmersiveOverlayView : UserControl
{
    private const int FooterAutoHideDelayMs = 5000;
    private const int FooterActivityThrottleMs = 250;
    private const int IdleResourceReleaseDelayMs = 15000;

    private static readonly Vector4 EnterEase = new(0.22f, 1f, 0.36f, 1f);
    private static readonly Vector4 ExitEase = new(0.4f, 0f, 1f, 1f);

    private readonly SolidColorBrush glassNormalBg = new(Color.FromArgb(20, 255, 255, 255));
    private readonly SolidColorBrush glassHoverBg = new(Color.FromArgb(51, 255, 255, 255));
    private readonly SolidColorBrush glassActiveBg = new(Color.FromArgb(89, 150, 190, 255));
    private readonly SolidColorBrush quietTransparentBg = new(Color.FromArgb(0, 0, 0, 0));
    private readonly SolidColorBrush quietHoverBg = new(Color.FromArgb(28, 255, 255, 255));
    private readonly SolidColorBrush primaryNormalBg = new(Color.FromArgb(51, 255, 255, 255));
    private readonly SolidColorBrush primaryHoverBg = new(Color.FromArgb(74, 255, 255, 255));
    private readonly SolidColorBrush artistLinkBrush = new(Color.FromArgb(158, 245, 245, 247));
    private readonly SolidColorBrush artistLinkHoverBrush = new(Color.FromArgb(255, 255, 255, 255));

    private readonly ImmersiveBackdropSurface backdrop = new();
    private readonly DispatcherQueueTimer footerHideTimer;
    private readonly DispatcherQueueTimer playbackClockTimer;
    private readonly DispatcherQueueTimer idleReleaseTimer;
    private readonly Microsoft.UI.Composition.Visual artworkHostVisual;
    private readonly Microsoft.UI.Composition.Visual seekFillVisual;
    private readonly Microsoft.UI.Composition.Visual seekThumbVisual;
    private readonly string instanceToken = Guid.NewGuid().ToString("N");
    private double lastArtworkShiftX = double.NaN;
    private int lastDisplayedSec = -1;
    private int lastDisplayedDurSec = -1;

    private MainViewModel? viewModel;
    private MainViewModel? attachedViewModel;
    private bool started;
    private bool closed;
    private bool presentationActive;
    private bool taskbarHidden;
    private bool footerPinned;
    private bool footerCollapsed;
    private bool footerHovering;
    private long lastFooterActivityMs;

    private string? activeTrackId;
    private string currentTitle = string.Empty;
    private string currentArtist = string.Empty;
    private string? currentArtwork;
    private bool playing;
    private double durationSeconds;
    private double anchorPositionSeconds;
    private long anchorTick;
    private double displayPositionSeconds;
    private bool seekScrubbing;
    private double seekScrubSeconds;
    private bool suppressVolumeEvent;
    private double lastAudibleVolumePct = 80;
    private double upNextReservePx;
    private bool hasLyrics;
    private bool playbackLoopAttached;

    private int trackRequestToken;
    private int lyricsRequestToken;
    private string appliedLyricsKey = string.Empty;
    private CancellationTokenSource? artworkLoadCts;
    private Microsoft.UI.Composition.SpriteVisual? artworkShadowVisual;

    public event EventHandler? CloseRequested;
    public event EventHandler? ToggleTaskbarRequested;

#if DEBUG
    internal bool IsReadyForVerification => !closed;
    internal Task<string> ProbePageForVerificationAsync() => Task.FromResult(instanceToken);
#endif

    public ImmersiveOverlayView()
    {
        InitializeComponent();
        BackdropHost.Children.Add(backdrop);
        InitializeArtworkShadow();
        ElementCompositionPreview.SetIsTranslationEnabled(FooterBar, true);
        ElementCompositionPreview.SetIsTranslationEnabled(ArtworkHost, true);
        ElementCompositionPreview.SetIsTranslationEnabled(ArtworkCard, true);
        ElementCompositionPreview.SetIsTranslationEnabled(MetaBlock, true);
        ElementCompositionPreview.SetIsTranslationEnabled(ActionsBar, true);
        ElementCompositionPreview.SetIsTranslationEnabled(LyricsStageHost, true);
        ElementCompositionPreview.SetIsTranslationEnabled(SeekThumb, true);

        artworkHostVisual = ElementCompositionPreview.GetElementVisual(ArtworkHost);
        seekFillVisual = ElementCompositionPreview.GetElementVisual(SeekFill);
        seekFillVisual.CenterPoint = new Vector3(0f, 2.5f, 0f);
        seekFillVisual.Scale = new Vector3(0f, 1f, 1f);
        seekThumbVisual = ElementCompositionPreview.GetElementVisual(SeekThumb);

        playbackClockTimer = DispatcherQueue.CreateTimer();
        playbackClockTimer.Interval = TimeSpan.FromMilliseconds(200);
        playbackClockTimer.Tick += (_, _) => OnPlaybackClockTick();

        footerHideTimer = DispatcherQueue.CreateTimer();
        footerHideTimer.IsRepeating = false;
        footerHideTimer.Interval = TimeSpan.FromMilliseconds(FooterAutoHideDelayMs);
        footerHideTimer.Tick += (_, _) =>
        {
            if (!footerPinned && !footerHovering && !seekScrubbing) SetFooterCollapsed(true);
        };

        idleReleaseTimer = DispatcherQueue.CreateTimer();
        idleReleaseTimer.IsRepeating = false;
        idleReleaseTimer.Interval = TimeSpan.FromMilliseconds(IdleResourceReleaseDelayMs);
        idleReleaseTimer.Tick += (_, _) => ReleaseIdleResources(clearFieldCache: false);

        LyricsView.LineClicked += startMs => _ = SeekToSecondsAsync(startMs / 1000.0);
        UpNextLayer.ReserveChanged += OnUpNextReserveChanged;

        Localization.LanguageChanged += OnLanguageChanged;
        Unloaded += (_, _) => OnClosedCleanup();
        ApplyLocalization();
    }

    public void Start()
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("ImmersiveOverlayView.Start");
        if (started || closed) return;
        started = true;
        AttachViewModel();
        PlaybackEventRelay.PlaybackChanged += OnPlaybackEvent;
    }

    public void Preload() => Start();

    internal void SetBackgroundMode(bool background)
    {
        if (background && !presentationActive)
        {
            idleReleaseTimer.Stop();
            backdrop.SetPresentationState(false, false);
            LyricsView.SetPresentationActive(false);
            SetPlaybackClockLoop(false);
            ReleaseIdleResources(clearFieldCache: true);
        }
    }

    private void ReleaseIdleResources(bool clearFieldCache)
    {
        if (closed || presentationActive) return;
        ReleaseHeroCoverBitmap();
        UpNextLayer.TrimIdleResources();
        backdrop.ReleaseGpuResources(clearFieldCache);
    }

    public bool TryHandleEscape() => presentationActive && UpNextLayer.TryHandleEscape();

    public void SetTaskbarHidden(bool hidden)
    {
        taskbarHidden = hidden;
        TaskbarIcon.Glyph = hidden ? "\uE73F" : "\uE740";
        UpdateActionLabels();
    }

    public void NotifyWebEnter()
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("ImmersiveOverlayView.NotifyWebEnter");
        if (closed) return;
        Start();
        AttachViewModel();

        presentationActive = true;
        idleReleaseTimer.Stop();
        appliedLyricsKey = string.Empty;
        trackRequestToken++;
        lyricsRequestToken++;

        SyncFromCurrentViewModel(forceTrackReload: true);
        EnsureHeroCoverLoaded();
        backdrop.SetPresentationState(true, playing);
        LyricsView.SetPresentationActive(true);
        UpNextLayer.SetPresentationState(true, activeTrackId, playing);
        SetPlaybackClockLoop(playing);

        SetFooterCollapsed(false, immediate: true);
        ScheduleFooterAutoHide();
        PlayEnterAnimation();
        Focus(FocusState.Programmatic);
    }

    public void NotifyWebExit()
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("ImmersiveOverlayView.NotifyWebExit");
        if (closed) return;
        presentationActive = false;
        footerHideTimer.Stop();
        footerHovering = false;
        seekScrubbing = false;
        trackRequestToken++;
        lyricsRequestToken++;

        SetPlaybackClockLoop(false);
        backdrop.SetPresentationState(false, false);
        LyricsView.SetPresentationActive(false);
        UpNextLayer.SetPresentationState(false, activeTrackId, false);
        PlayLeaveAnimation();
        idleReleaseTimer.Stop();
        idleReleaseTimer.Start();
    }

    internal Task ReleaseAsync()
    {
        OnClosedCleanup();
        return Task.CompletedTask;
    }

    private void AttachViewModel()
    {
        var active = viewModel = MainViewModel.Active;
        UpNextLayer.AttachViewModel(active);
        if (ReferenceEquals(attachedViewModel, active)) return;

        if (attachedViewModel is not null)
        {
            attachedViewModel.LyricsChanged -= OnLyricsChanged;
            attachedViewModel.PropertyChanged -= OnViewModelPropertyChanged;
        }

        attachedViewModel = active;
        if (attachedViewModel is not null)
        {
            attachedViewModel.LyricsChanged += OnLyricsChanged;
            attachedViewModel.PropertyChanged += OnViewModelPropertyChanged;
        }
    }

    private void OnLanguageChanged() => DispatcherQueue.TryEnqueue(() =>
    {
        if (closed) return;
        ApplyLocalization();
        UpNextLayer.ApplyLocalization();
    });

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (closed || !presentationActive) return;
        if (e.PropertyName is nameof(MainViewModel.CurrentTrackDetail) or nameof(MainViewModel.PlaybackArtwork)
            or nameof(MainViewModel.PlaybackTitle) or nameof(MainViewModel.PlaybackArtist))
        {
            DispatcherQueue.TryEnqueue(() => { if (!closed && presentationActive) ApplyCurrentMetadataFromViewModel(); });
        }
    }

    private void OnLyricsChanged()
    {
        if (closed || !presentationActive || attachedViewModel is not { } vm) return;
        var trackId = vm.ActiveLyricsTrackId ?? activeTrackId;
        var version = vm.LyricsVersion;
        if (string.IsNullOrEmpty(trackId) || trackId != activeTrackId) return;
        var key = $"{trackId}#{version}";
        if (key == appliedLyricsKey) return;

        DispatcherQueue.TryEnqueue(() =>
        {
            if (!closed && presentationActive && trackId == activeTrackId)
                _ = LoadLyricsAsync(trackId, CurrentPlaybackSeconds(), key);
        });
    }

    private void OnPlaybackEvent(JsonElement snapshot)
    {
        if (closed || !presentationActive) return;
        var clone = snapshot.Clone();
        DispatcherQueue.TryEnqueue(() => { if (!closed && presentationActive) ApplyPlaybackSnapshotJson(clone); });
    }

    private void SyncFromCurrentViewModel(bool forceTrackReload)
    {
        var vm = viewModel ?? MainViewModel.Active;
        if (vm is null) return;
        var pb = vm.Playback;
        ApplyPlaybackCore(pb.ActiveTrackId, pb.Status == "Playing", pb.DurationSeconds, pb.PositionSeconds, pb.Volume, null, forceTrackReload);
        ApplyCurrentMetadataFromViewModel();
    }

    private void ApplyPlaybackSnapshotJson(JsonElement payload)
    {
        if (payload.ValueKind != JsonValueKind.Object) return;
        var trackId = ReadString(payload, "activeTrackId");
        var isPlaying = string.Equals(ReadString(payload, "status"), "playing", StringComparison.OrdinalIgnoreCase);
        var duration = ReadDouble(payload, "duration") ?? ReadDouble(payload, "durationSeconds") ?? durationSeconds;
        var position = ReadDouble(payload, "currentTime") ?? ReadDouble(payload, "positionSeconds") ?? anchorPositionSeconds;
        var volume = ReadDouble(payload, "volume");
        long? queueVer = payload.TryGetProperty("queueVersion", out var qv) && qv.ValueKind == JsonValueKind.Number && qv.TryGetInt64(out var q) ? q : null;
        ApplyPlaybackCore(trackId, isPlaying, duration, position, volume, queueVer, forceTrackReload: false);
    }

    private void ApplyPlaybackCore(string? nextTrackId, bool isPlaying, double duration, double position, double? volume, long? queueVersion, bool forceTrackReload)
    {
        var trackChanged = !string.Equals(activeTrackId, nextTrackId, StringComparison.Ordinal);
        playing = isPlaying;
        durationSeconds = double.IsFinite(duration) && duration > 0 ? duration : 0;
        anchorPositionSeconds = double.IsFinite(position) && position >= 0 ? position : 0;
        anchorTick = Stopwatch.GetTimestamp();
        if (!seekScrubbing) displayPositionSeconds = anchorPositionSeconds;

        if (volume is { } vol && double.IsFinite(vol))
        {
            var pct = Math.Clamp(vol * 100.0, 0, 100);
            if (pct > 0.5) lastAudibleVolumePct = pct;
            if (Math.Abs(VolumeSlider.Value - pct) > 0.4)
            {
                suppressVolumeEvent = true;
                try { VolumeSlider.Value = pct; }
                finally { suppressVolumeEvent = false; }
            }
            UpdateVolumeIcon(pct);
        }

        PlayPauseIcon.Glyph = playing ? "\uE769" : "\uE768";
        UpdatePlayPauseLabels();
        UpdateTimeAndSeekUi(displayPositionSeconds);
        backdrop.SetPlaying(playing);
        LyricsView.SetPlaying(playing);
        LyricsView.UpdateTime(LyricTimeline.ToMs(displayPositionSeconds));
        SetPlaybackClockLoop(playing && presentationActive);

        if (queueVersion is not null) UpNextLayer.NotifyQueueVersion(queueVersion);

        if (!string.IsNullOrEmpty(nextTrackId) && (trackChanged || forceTrackReload))
        {
            if (trackChanged)
            {
                SetHasLyrics(false);
                LyricsView.SetLyrics(Array.Empty<LyricTimeline.DisplayLine>(), 0);
            }
            activeTrackId = nextTrackId;
            appliedLyricsKey = string.Empty;
            UpNextLayer.SetPresentationState(presentationActive, activeTrackId, playing);
            ApplyCurrentMetadataFromViewModel();
            _ = LoadTrackAndLyricsAsync(nextTrackId, anchorPositionSeconds, animateCoverSwap: trackChanged);
        }
        else if (string.IsNullOrEmpty(nextTrackId) && activeTrackId is not null)
        {
            activeTrackId = null;
            appliedLyricsKey = string.Empty;
            SetHasLyrics(false);
            LyricsView.SetLyrics(Array.Empty<LyricTimeline.DisplayLine>(), 0);
            SetMetadata(string.Empty, string.Empty, [], false, null, animateCover: false);
            StageNoticeText.Visibility = Visibility.Collapsed;
            UpNextLayer.SetPresentationState(presentationActive, null, false);
        }
    }

    private void ApplyCurrentMetadataFromViewModel()
    {
        var vm = viewModel ?? MainViewModel.Active;
        if (vm is null || string.IsNullOrEmpty(activeTrackId)) return;
        if (!vm.UsesCurrentPlaybackPresentation(activeTrackId)) return;

        var detail = vm.CurrentTrackDetail;
        var title = !string.IsNullOrWhiteSpace(detail?.Title) ? detail.Title : vm.PlaybackTitle;
        var artist = !string.IsNullOrWhiteSpace(detail?.Artist) ? detail.Artist : vm.PlaybackArtist;
        var artists = detail?.Artists is { Count: > 0 } list
            ? list
            : !string.IsNullOrWhiteSpace(artist) ? new[] { artist } : Array.Empty<string>();
        var artwork = !string.IsNullOrWhiteSpace(detail?.Artwork) ? detail.Artwork : vm.PlaybackArtwork;
        SetMetadata(title, artist, artists, vm.CanNavigateLocalMetadata, artwork, animateCover: false);
    }

    private async Task LoadTrackAndLyricsAsync(string trackId, double positionSeconds, bool animateCoverSwap)
    {
        var vm = viewModel ?? MainViewModel.Active;
        if (vm is null) return;
        var token = ++trackRequestToken;

        try
        {
            if (vm.UsesCurrentPlaybackPresentation(trackId))
            {
                ApplyCurrentMetadataFromViewModel();
            }
            else if (vm.HostClientForBridge is { } client)
            {
                var track = await client.SendAsync("desktop_catalog_get_track", new { trackId, includeArtwork = true }, CancellationToken.None);
                if (closed || !presentationActive || token != trackRequestToken || activeTrackId != trackId) return;
                if (track.ValueKind == JsonValueKind.Object)
                {
                    var title = ReadString(track, "displayTitle") ?? ReadString(track, "title") ?? string.Empty;
                    var artist = ReadString(track, "artist") ?? string.Empty;
                    var artists = CatalogNames.ReadArtists(track);
                    var artwork = ReadString(track, "artwork");
                    SetMetadata(title, artist, artists, vm.CanNavigateLocalMetadata, artwork, animateCoverSwap);
                }
            }
        }
        catch (Exception error)
        {
            if (closed || token != trackRequestToken) return;
            PreviewLog.Write($"immersive track load failed: {error.GetType().Name}: {error.Message}");
        }

        await LoadLyricsAsync(trackId, positionSeconds, key: null);
    }

    private async Task LoadLyricsAsync(string trackId, double positionSeconds, string? key)
    {
        var vm = viewModel ?? MainViewModel.Active;
        if (vm is null || !presentationActive) return;
        if (key is not null && key == appliedLyricsKey) return;
        var token = ++lyricsRequestToken;

        try
        {
            var resolved = await vm.ResolvePlaybackLyricsAsync(trackId, positionSeconds);
            if (closed || !presentationActive || token != lyricsRequestToken || activeTrackId != trackId) return;
            if (key is not null) appliedLyricsKey = key;

            var reason = ReadString(resolved, "reason");
            var source = ReadString(resolved, "source");
            var offsetMs = resolved.ValueKind == JsonValueKind.Object && resolved.TryGetProperty("playbackOffsetMs", out var offEl) && offEl.TryGetInt64(out var offVal) ? offVal : 0L;
            var rawLines = resolved.ValueKind == JsonValueKind.Object && resolved.TryGetProperty("lines", out var linesEl)
                ? LyricHostPayload.ParseLines(linesEl)
                : Array.Empty<LyricTimeline.InputLine>();
            var displayLines = LyricTimeline.CreateDisplayLines(rawLines, disableBilingualGrouping: source == "sidecar-ttml");

            if (offsetMs != 0 && displayLines.Count > 0)
            {
                var shiftSec = offsetMs / 1000.0;
                displayLines = displayLines.Select(line => line with
                {
                    StartSeconds = line.StartSeconds is { } s ? Math.Max(0, s + shiftSec) : null,
                    EndSeconds = line.EndSeconds is { } e ? Math.Max((line.StartSeconds ?? 0) + shiftSec, e + shiftSec) : null,
                    Words = line.Words.Count == 0
                        ? line.Words
                        : line.Words.Select(w => new LyricTimeline.Word(
                            w.Text,
                            w.StartSeconds is { } ws ? Math.Max(0, ws + shiftSec) : null,
                            w.EndSeconds is { } we ? Math.Max(0, we + shiftSec) : null)).ToArray(),
                }).ToArray();
            }

            SetHasLyrics(displayLines.Count > 0);
            LyricsView.SetLyrics(displayLines, LyricTimeline.ToMs(CurrentPlaybackSeconds()));
            SyncPlaybackClockMode();
            StageNoticeText.Text = string.Empty;
            StageNoticeText.Visibility = Visibility.Collapsed;
        }
        catch (Exception error)
        {
            if (closed || token != lyricsRequestToken || activeTrackId != trackId) return;
            if (key is not null) appliedLyricsKey = key;
            SetHasLyrics(false);
            LyricsView.SetLyrics(Array.Empty<LyricTimeline.DisplayLine>(), 0);
            SyncPlaybackClockMode();
            PreviewLog.Write($"immersive lyrics load failed: {error.GetType().Name}: {error.Message}");
        }
    }

    private void SetHasLyrics(bool present)
    {
        if (hasLyrics == present) return;
        hasLyrics = present;
        LyricsStageHost.Visibility = present ? Visibility.Visible : Visibility.Collapsed;
        UpdateResponsiveStageLayout(animateShift: presentationActive);
        SyncPlaybackClockMode();
    }

    private static string? ReadString(JsonElement el, string field) =>
        el.ValueKind == JsonValueKind.Object && el.TryGetProperty(field, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static double? ReadDouble(JsonElement el, string field) =>
        el.ValueKind == JsonValueKind.Object && el.TryGetProperty(field, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var n) ? n : null;

    private void OnClosedCleanup()
    {
        if (closed) return;
        closed = true;
        presentationActive = false;
        footerHideTimer.Stop();
        playbackClockTimer.Stop();
        idleReleaseTimer.Stop();
        artworkHostVisual.StopAnimation("Translation");
        artworkLoadCts?.Cancel();
        artworkLoadCts?.Dispose();
        artworkLoadCts = null;
        ElementCompositionPreview.SetElementChildVisual(ArtworkShadowHost, null);
        artworkShadowVisual?.Dispose();
        artworkShadowVisual = null;
        SetPlaybackClockLoop(false);
        Localization.LanguageChanged -= OnLanguageChanged;
        PlaybackEventRelay.PlaybackChanged -= OnPlaybackEvent;
        if (attachedViewModel is not null)
        {
            attachedViewModel.LyricsChanged -= OnLyricsChanged;
            attachedViewModel.PropertyChanged -= OnViewModelPropertyChanged;
            attachedViewModel = null;
        }
        backdrop.Dispose();
    }
}
