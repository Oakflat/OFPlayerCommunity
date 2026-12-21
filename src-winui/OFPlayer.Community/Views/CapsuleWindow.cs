using System.ComponentModel;
using System.Text.Json;
using Microsoft.UI.Dispatching;
using OFPlayer.WinUI.Core.Playback;
using OFPlayer_WinUI.Services;
using OFPlayer_WinUI.ViewModels;
using OFPlayer_WinUI.Views.Capsule;

namespace OFPlayer_WinUI.Views;

/// <summary>
/// Native WinUI 3 floating lyric capsule controller. Bridges live playback snapshots,
/// audio meter frames, lyrics edits, appearance settings and localization straight
/// into <see cref="CapsuleSurfaceView"/> without WebView2 or JSON IPC.
/// </summary>
public sealed class CapsuleWindow
{
    private static CapsuleWindow? current;

    private readonly CapsuleSurfaceView surface;
    private readonly NativeCapsuleWindowHost host;
    private readonly string instanceToken = Guid.NewGuid().ToString("N");
    private readonly object meterGate = new();

    private MainViewModel? viewModelRelay;
    private CapsuleMeterFrame? pendingMeter;
    private bool meterQueued;
    private int fullStateQueued;
    private bool closed;
    private string lastTrackId = string.Empty;
    private long lastProgressAtMs;
    private string lastPlaybackStatus = string.Empty;
    private double lastPlaybackPosition;

    private DispatcherQueue DispatcherQueue => host.DispatcherQueue;

    public static bool IsOpen => current?.host.IsRequested == true;
    internal static bool IsOpening => false;
    internal static bool IsVisible => current?.host.IsShown == true;

#if DEBUG
    internal static bool IsReadyForVerification => current is { closed: false };
    internal static bool HasHostForVerification => current is not null;
    internal static object? HostForVerification => current;
    internal static Task<string> ProbePageForVerificationAsync() =>
        Task.FromResult(current?.instanceToken ?? string.Empty);
#endif

    internal static void SetBackgroundMode(bool background)
    {
        // Native WinUI 3 capsule has no WebView2 renderer process; rendering pauses automatically when hidden.
    }

    internal static void MoveForReview(int x, int y) => current?.host.MoveForReview(x, y);

    public static void ShowOrActivate()
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("CapsuleWindow.ShowOrActivate");
        Preload();
        current?.Show();
    }

    public static void Preload()
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("CapsuleWindow.Preload");
        if (current is not null) return;
        current = new CapsuleWindow();
    }

    public static void ResetPosition()
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("CapsuleWindow.ResetPosition");
        Preload();
        if (current is not { closed: false } window) return;
        window.surface.CollapseForPositionReset();
        window.host.ResetPosition();
    }

    public static void HideIfOpen()
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("CapsuleWindow.HideIfOpen");
        if (current is not { closed: false } window) return;
        window.surface.SetPresentationActive(false);
        window.host.Hide();
        PreviewLog.Write($"capsule native hide: liveWindows={NativeCapsuleWindowHost.LiveWindowCount}");
    }

    public static void CloseIfOpen()
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("CapsuleWindow.CloseIfOpen");
        current?.host.Dispose();
    }

    public void NotifyReady() => QueueFullStateRefresh();

    private CapsuleWindow()
    {
        surface = new CapsuleSurfaceView();
        host = new NativeCapsuleWindowHost(surface, ApplicationDataPaths.Root);
        surface.ApplyTextScale(host.TextScaleFactor);

        surface.PreviousRequested += () => { if (MainViewModel.Active is { } vm) _ = vm.PlayPreviousAsync(); };
        surface.TogglePlaybackRequested += () => { if (MainViewModel.Active is { } vm) _ = vm.TogglePlaybackAsync(); };
        surface.NextRequested += () => { if (MainViewModel.Active is { } vm) _ = vm.PlayNextAsync(); };
        surface.SeekRequested += seconds => { if (MainViewModel.Active is { } vm) _ = vm.SeekAsync(seconds); };
        surface.CloseRequested += HideIfOpen;
        surface.DragRequested += (x, y) => _ = host.StartDraggingAsync(x, y);
        surface.HitRegionChanged += (w, exp, ch, eh) => host.SetHitRegion(w, exp, ch, eh);

        host.DragEnded += surface.NotifyDragEnded;
        host.PointerInsideChanged += surface.SetPointerInside;
        host.TextScaleChanged += surface.ApplyTextScale;
        host.Closed += OnHostClosed;

        Localization.LanguageChanged += OnLanguageChanged;
        PlaybackEventRelay.PlaybackChanged += OnPlaybackEvent;
        PlaybackEventRelay.MeterChanged += OnMeterEvent;
        AttachViewModelRelay();

        if (MainViewModel.Active is { } initialVm)
            surface.ApplyAppearance(initialVm.CapsuleAppearance, animate: false);
    }

    private void Show()
    {
        if (closed) return;
        AttachViewModelRelay();
        if (MainViewModel.Active is { } vm)
            surface.ApplyAppearance(vm.CapsuleAppearance, animate: false);

        host.Show();
        surface.SetPresentationActive(true);
        QueueFullStateRefresh();
        PreviewLog.Write($"capsule native show: liveWindows={NativeCapsuleWindowHost.LiveWindowCount}");
    }

    private void AttachViewModelRelay()
    {
        var active = MainViewModel.Active;
        if (ReferenceEquals(viewModelRelay, active)) return;

        if (viewModelRelay is not null)
        {
            viewModelRelay.LyricsChanged -= OnLyricsChanged;
            viewModelRelay.PropertyChanged -= OnViewModelPropertyChanged;
        }

        viewModelRelay = active;
        if (viewModelRelay is not null)
        {
            viewModelRelay.LyricsChanged += OnLyricsChanged;
            viewModelRelay.PropertyChanged += OnViewModelPropertyChanged;
        }
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (viewModelRelay is not { } vm) return;
        if (args.PropertyName == nameof(MainViewModel.CapsuleAppearance))
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                if (!closed) surface.ApplyAppearance(vm.CapsuleAppearance, animate: host.IsShown);
            });
            return;
        }

        if (vm.UsesCurrentPlaybackPresentation(vm.Playback.ActiveTrackId) &&
            args.PropertyName is nameof(MainViewModel.CurrentTrackDetail) or nameof(MainViewModel.PlaybackArtwork)
                or nameof(MainViewModel.PlaybackTitle) or nameof(MainViewModel.PlaybackArtist))
        {
            QueueFullStateRefresh();
        }
    }

    private void OnLyricsChanged() => QueueFullStateRefresh();

    private void OnLanguageChanged()
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (closed) return;
            host.UpdateTitle(Localization.Get("capsule.title"));
            surface.ApplyLocalization();
        });
    }

    private void OnMeterEvent(JsonElement data, long sequence)
    {
        if (closed || !host.IsShown) return;
        var parsed = CapsulePlaybackLogic.ParseMeterFrame(data, sequence);
        lock (meterGate)
        {
            pendingMeter = parsed;
            if (meterQueued) return;
            meterQueued = true;
        }

        if (!DispatcherQueue.TryEnqueue(() =>
        {
            CapsuleMeterFrame? frame;
            lock (meterGate) { frame = pendingMeter; meterQueued = false; }
            if (!closed && host.IsShown && frame is not null) surface.ApplyMeterFrame(frame);
        }))
        {
            lock (meterGate) meterQueued = false;
        }
    }

    private void OnPlaybackEvent(JsonElement snapshot)
    {
        if (closed || !host.IsShown) return;
        var trackId = snapshot.ValueKind == JsonValueKind.Object &&
            snapshot.TryGetProperty("activeTrackId", out var activeEl) &&
            activeEl.ValueKind == JsonValueKind.String
            ? activeEl.GetString() ?? string.Empty
            : string.Empty;

        if (trackId != lastTrackId)
        {
            lastTrackId = trackId;
            QueueFullStateRefresh();
            return;
        }

        var now = Environment.TickCount64;
        var status = snapshot.TryGetProperty("status", out var s) ? s.GetString() ?? string.Empty : string.Empty;
        var position = snapshot.TryGetProperty("currentTime", out var t) ? t.GetDouble() : 0;
        var discontinuity = status != lastPlaybackStatus || Math.Abs(position - lastPlaybackPosition) > 1.0;
        if (!discontinuity && now - lastProgressAtMs < 200) return;

        lastProgressAtMs = now;
        lastPlaybackStatus = status;
        lastPlaybackPosition = position;

        DispatcherQueue.TryEnqueue(() =>
        {
            if (closed || !host.IsShown || MainViewModel.Active is not { } vm) return;
            surface.ApplyProgressAnchor(vm.BuildCapsuleProgressAnchorSnapshot());
        });
    }

    private void QueueFullStateRefresh()
    {
        if (closed || !host.IsRequested || Interlocked.Exchange(ref fullStateQueued, 1) != 0) return;
        if (!DispatcherQueue.TryEnqueue(() =>
        {
            Interlocked.Exchange(ref fullStateQueued, 0);
            if (!closed && host.IsRequested) _ = PushFullStateAsync();
        }))
        {
            Interlocked.Exchange(ref fullStateQueued, 0);
        }
    }

    private async Task PushFullStateAsync()
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("CapsuleWindow.PushFullStateAsync");
        AttachViewModelRelay();
        var vm = MainViewModel.Active;
        if (vm is null || closed) return;

        var state = await vm.BuildCapsuleSnapshotAsync();
        if (state is null || closed) return;
        lastTrackId = state.TrackId ?? string.Empty;
        surface.ApplySnapshot(state);
    }

    private void OnHostClosed(object? sender, EventArgs args)
    {
        closed = true;
        Localization.LanguageChanged -= OnLanguageChanged;
        PlaybackEventRelay.PlaybackChanged -= OnPlaybackEvent;
        PlaybackEventRelay.MeterChanged -= OnMeterEvent;
        host.DragEnded -= surface.NotifyDragEnded;
        host.PointerInsideChanged -= surface.SetPointerInside;
        host.TextScaleChanged -= surface.ApplyTextScale;
        host.Closed -= OnHostClosed;

        if (viewModelRelay is not null)
        {
            viewModelRelay.LyricsChanged -= OnLyricsChanged;
            viewModelRelay.PropertyChanged -= OnViewModelPropertyChanged;
            viewModelRelay = null;
        }

        surface.Dispose();
        PreviewLog.Write("capsule native window closed");
        if (ReferenceEquals(current, this)) current = null;
    }
}
