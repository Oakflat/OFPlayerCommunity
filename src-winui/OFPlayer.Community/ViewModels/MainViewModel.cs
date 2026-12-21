using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json;
using OFPlayer.WinUI.Core;
using OFPlayer.WinUI.Core.Protocol;
using OFPlayer.WinUI.Core.Playback;
using OFPlayer_WinUI.Models;
using OFPlayer_WinUI.Services;

namespace OFPlayer_WinUI.ViewModels;

public enum StatusKind
{
    Informational,
    Warning,
    Success,
    Error,
}

/// <summary>
/// Main-window view model for OFPlayer Community. All host communication, navigation,
/// and local playback decisions live here; the Rust community host owns catalog, queue,
/// and audio facts while this view model retains display state only.
/// </summary>
public sealed partial class MainViewModel : INotifyPropertyChanged, IAsyncDisposable
{
    private readonly Action<Action> post;
    private NativeHostService? hostService;
    private NativeHostClient? client;
    private CancellationTokenSource? lifetime;
    private bool closing;
    private string hostVersion = string.Empty;

    public string HostVersionText => hostVersion;
    internal static MainViewModel? Active { get; private set; }
    internal NativeHostClient? HostClientForBridge => client;

    private PlaybackStateSnapshot playback = PlaybackStateSnapshot.Idle;
    private readonly OFPlayer.WinUI.Core.Playback.PlaybackStateOrder playbackStateOrder = new();
    private readonly QueueObservationOrder queueObservationOrder = new();
    private IReadOnlyList<string> currentQueueTrackIds = Array.Empty<string>();
    private bool isBusy;
    private bool isConnected;
    private string statusMessage = Localization.Get("status.starting");
    private StatusKind statusKind = StatusKind.Informational;
    private string connectButtonText = Localization.Get("common.retry");

    public MainViewModel(Action<Action> post)
    {
        this.post = post;
        Active = this;
        FailureText.Reported += ShowReportedFailure;
        Tracks.CollectionChanged += (_, _) => RaisePropertyChanged(nameof(LoadedCount));
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    public event Action? NavigationChanged;
    public ObservableCollection<TrackQueryRow> Tracks { get; } = new();

    public bool IsConnected
    {
        get => isConnected;
        private set => SetProperty(ref isConnected, value);
    }

    public bool IsBusy
    {
        get => isBusy;
        private set => SetProperty(ref isBusy, value);
    }

    public string PageTitle
    {
        get => pageTitle;
        private set => SetProperty(ref pageTitle, value);
    }

    public string StatusMessage
    {
        get => statusMessage;
        private set
        {
            StatusDetail = string.Empty;
            StatusFailureTitle = string.Empty;
            SetProperty(ref statusMessage, value);
        }
    }

    private string statusDetail = string.Empty;
    private string statusFailureTitle = string.Empty;
    public string StatusDetail { get => statusDetail; private set => SetProperty(ref statusDetail, value); }
    public string StatusFailureTitle { get => statusFailureTitle; private set => SetProperty(ref statusFailureTitle, value); }

    public StatusKind StatusKind
    {
        get => statusKind;
        private set => SetProperty(ref statusKind, value);
    }

    public string ConnectButtonText
    {
        get => connectButtonText;
        private set => SetProperty(ref connectButtonText, value);
    }

    public PlaybackStateSnapshot Playback => playback;
    public string PlaybackLabel => BuildPlaybackLabel();

    public string DataRootText => hostService is null
        ? string.Empty
        : Localization.Format("settings.storage.dataRoot", ("path", hostService.DataRoot));

    public async Task ConnectAsync()
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("MainViewModel.ConnectAsync");
        if (closing || IsConnected || IsBusy) return;

        CloseAudioMetadataOverview();
        IsBusy = true;
        StatusDetail = string.Empty;
        StatusKind = StatusKind.Informational;
        StatusMessage = Localization.Get("status.starting");

        try
        {
            lifetime?.Cancel();
            if (client is not null) await client.DisposeAsync();
            lifetime?.Dispose();
            lifetime = new CancellationTokenSource();
            hostService ??= new NativeHostService();

            var connected = await hostService.ConnectAsync(lifetime.Token);
            if (closing)
            {
                await connected.DisposeAsync();
                return;
            }
            client = connected;
            playbackStateOrder.Reset();
            queueObservationOrder.Reset();
            ResetAudioEngineStatus();
            _ = RunEventLoopAsync(connected, lifetime.Token);
            IsConnected = true;
            ConnectButtonText = Localization.Get("common.retry");
            hostVersion = connected.Handshake?.HostVersion ?? string.Empty;
            StatusKind = StatusKind.Success;
            StatusMessage = string.Empty;
            PreviewLog.Write($"community vm connected: session={connected.SessionId} dataRoot={hostService.DataRoot}");

            StartDailyActivity(hostService.DataRoot);
            await LoadStructureAsync(selectDefault: true);
            await RestoreSessionAsync();
            await LoadPreferencesAsync();
            await RefreshAlbumSortDefaultAsync();
            await RefreshAudioEngineAsync();
            ApplyPreferredVolumeToEngine();

            SyncStorageWatchAsync();
            ScheduleStartupScan();
            _ = LoadListeningStatsAsync();
        }
        catch (Exception error)
        {
            lifetime?.Cancel();
            if (client is not null)
            {
                try { await client.DisposeAsync(); }
                catch (Exception cleanupError) { FailureText.Capture(cleanupError, "ConnectAsync cleanup", notify: false); }
            }
            PreviewLog.Write($"community vm connect failed: {error.GetType().Name}: {error.Message}");
            StatusKind = StatusKind.Error;
            var failure = FailureText.Capture(error, nameof(ConnectAsync), notify: false);
            StatusMessage = FailureText.Summary(failure);
            StatusFailureTitle = Localization.Get("status.startFailed");
            StatusDetail = failure.Details;
            ConnectButtonText = Localization.Get("common.retry");
            client = null;
            hostService = null;
            IsConnected = false;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task RestoreSessionAsync()
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("MainViewModel.RestoreSessionAsync");
        if (client is null) return;
        var result = await client.SendAsync("playback_session_sync_catalog", null, CancellationToken.None);
        ApplyCommandResult(result);
    }

#if DEBUG || OFPLAYER_DEV
    internal event Action? DevelopmentNativeShutdown;
#endif

    public async ValueTask DisposeAsync()
    {
        closing = true;
        CloseAudioMetadataOverview();
        FailureText.Reported -= ShowReportedFailure;
        searchDebounce?.Cancel();
        searchDebounce?.Dispose();
        searchDebounce = null;
        pageRequest?.Cancel();
        pageRequest?.Dispose();
        pageRequest = null;

        lifetime?.Cancel();
        lifetime?.Dispose();
        lifetime = null;

        var connected = client;
        client = null;

        if (activity is not null)
        {
            await activity.DisposeAsync();
            activity = null;
        }

#if DEBUG || OFPLAYER_DEV
        DevelopmentNativeShutdown?.Invoke();
#endif

        if (connected is not null)
            await connected.DisposeAsync();
    }

    public void DismissStatusNotification()
    {
        StatusKind = StatusKind.Informational;
        StatusMessage = string.Empty;
    }

    private void ShowReportedFailure(FailureReport failure)
    {
        if (closing || failure.ReasonKey == FailureReason.Cancelled) return;
        post(() =>
        {
            if (closing) return;
            StatusKind = StatusKind.Error;
            StatusMessage = FailureText.Summary(failure);
            StatusFailureTitle = FailureText.Operation(failure);
            StatusDetail = failure.Details;
        });
    }

    private void ReportCommandError(Exception error, [CallerMemberName] string operation = "", Func<bool>? isCurrent = null)
    {
        if (closing) return;
        var failure = FailureText.Capture(error, operation, notify: false);
        if (failure.ReasonKey == FailureReason.Cancelled || isCurrent?.Invoke() == false) return;
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("MainViewModel.ReportCommandError");
        post(() =>
        {
            if (closing || isCurrent?.Invoke() == false) return;
            StatusKind = StatusKind.Error;
            StatusMessage = error.Message.Contains("Selected track path is not available on disk") ||
                error.Message.Contains("indexed local path")
                    ? Localization.Get("missing.file.hint")
                    : FailureText.Summary(failure);
            StatusFailureTitle = FailureText.Operation(failure);
            StatusDetail = failure.Details;
        });
    }

    private TrackQueryRow? FindLoadedTrack(string? trackId) =>
        trackId is null ? null : Tracks.FirstOrDefault(row => row.Id == trackId);

    private void RaisePropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));

    private void SetProperty<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        RaisePropertyChanged(propertyName);
    }
}
