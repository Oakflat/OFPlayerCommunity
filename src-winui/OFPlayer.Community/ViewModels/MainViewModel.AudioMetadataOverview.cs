using System.ComponentModel;
using OFPlayer.WinUI.Core;
using OFPlayer.WinUI.Core.Catalog;

namespace OFPlayer_WinUI.ViewModels;

/// <summary>Transient read-only dialog state; independent of catalog pages and playback owners.</summary>
public sealed partial class MainViewModel
{
    private readonly object audioMetadataOverviewGate = new();
    private NativeHostClient? audioMetadataOverviewClient;
    private CancellationTokenSource? audioMetadataOverviewLifetime;
    private string? audioMetadataOverviewLibrary;
    private CancellationTokenSource? audioMetadataOverviewRequest;
    private long audioMetadataOverviewSession;
    private long audioMetadataOverviewRequestGeneration;
    private bool audioMetadataOverviewObserved;
    private bool audioMetadataOverviewRemote;
    private bool audioMetadataOverviewConnected;
    private bool audioMetadataOverviewOpen;
    private string audioMetadataOverviewState = "inactive";
    private StoredAudioMetadataOverview? audioMetadataOverview;

    public bool AudioMetadataOverviewAvailable
    {
        get { ObserveAudioMetadataOverviewOwner(); lock (audioMetadataOverviewGate) return AudioMetadataOverviewOwnerIsLive(); }
    }

    public string AudioMetadataOverviewState
    {
        get { ObserveAudioMetadataOverviewOwner(); lock (audioMetadataOverviewGate) return audioMetadataOverviewState; }
    }

    public StoredAudioMetadataOverview? AudioMetadataOverview
    {
        get
        {
            ObserveAudioMetadataOverviewOwner();
            lock (audioMetadataOverviewGate) return audioMetadataOverviewState == "ready" ? audioMetadataOverview : null;
        }
    }

    private bool AudioMetadataOverviewOwnerIsLive() => !closing && IsConnected && !IsRemoteMode &&
        client is not null && lifetime is not null && !lifetime.IsCancellationRequested &&
        !string.IsNullOrWhiteSpace(ActiveLibraryId) && ReferenceEquals(client, audioMetadataOverviewClient) &&
        ReferenceEquals(lifetime, audioMetadataOverviewLifetime) && ActiveLibraryId == audioMetadataOverviewLibrary;

    private void ObserveAudioMetadataOverviewOwner()
    {
        var changed = false;
        lock (audioMetadataOverviewGate)
        {
            if (!audioMetadataOverviewObserved)
            {
                audioMetadataOverviewObserved = true;
                PropertyChanged += AudioMetadataOverviewOwnerChanged;
            }
            changed = !ReferenceEquals(client, audioMetadataOverviewClient) ||
                !ReferenceEquals(lifetime, audioMetadataOverviewLifetime) || ActiveLibraryId != audioMetadataOverviewLibrary ||
                IsRemoteMode != audioMetadataOverviewRemote || IsConnected != audioMetadataOverviewConnected;
            audioMetadataOverviewClient = client;
            audioMetadataOverviewLifetime = lifetime;
            audioMetadataOverviewLibrary = ActiveLibraryId;
            audioMetadataOverviewRemote = IsRemoteMode;
            audioMetadataOverviewConnected = IsConnected;
            if (changed || !AudioMetadataOverviewOwnerIsLive() && audioMetadataOverviewOpen)
            {
                RetireAudioMetadataOverview();
                changed = true;
            }
        }
        if (changed) PublishAudioMetadataOverview();
    }

    private void AudioMetadataOverviewOwnerChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(ActiveLibraryId) or nameof(IsConnected) or nameof(IsRemoteMode))
            // Synchronous retirement fences A -> B -> A and remote on -> off even
            // with no getter or dispatcher drain between notifications. This is
            // presentation isolation only, never remote/audio ownership authority.
            ObserveAudioMetadataOverviewOwner();
    }

    // Caller holds the private state lock. Never touches catalog/queue/preferences.
    private void RetireAudioMetadataOverview()
    {
        ++audioMetadataOverviewSession;
        ++audioMetadataOverviewRequestGeneration;
        audioMetadataOverviewOpen = false;
        audioMetadataOverviewState = "inactive";
        audioMetadataOverview = null;
        audioMetadataOverviewRequest?.Cancel();
        audioMetadataOverviewRequest?.Dispose();
        audioMetadataOverviewRequest = null;
    }

    public void CloseAudioMetadataOverview()
    {
        lock (audioMetadataOverviewGate) RetireAudioMetadataOverview();
        PublishAudioMetadataOverview();
    }

    public Task OpenAudioMetadataOverviewAsync()
    {
        ObserveAudioMetadataOverviewOwner();
        lock (audioMetadataOverviewGate)
        {
            RetireAudioMetadataOverview();
            audioMetadataOverviewOpen = AudioMetadataOverviewOwnerIsLive();
        }
        return RefreshAudioMetadataOverviewAsync();
    }

    public async Task RefreshAudioMetadataOverviewAsync()
    {
        ObserveAudioMetadataOverviewOwner();
        NativeHostClient activeClient;
        CancellationTokenSource activeLifetime;
        CancellationTokenSource request;
        CancellationToken token;
        string library;
        long session, generation;
        lock (audioMetadataOverviewGate)
        {
            if (!audioMetadataOverviewOpen || !AudioMetadataOverviewOwnerIsLive()) return;
            activeClient = client!;
            activeLifetime = lifetime!;
            library = ActiveLibraryId;
            session = audioMetadataOverviewSession;
            generation = ++audioMetadataOverviewRequestGeneration;
            audioMetadataOverviewRequest?.Cancel();
            audioMetadataOverviewRequest?.Dispose();
            request = audioMetadataOverviewRequest = CancellationTokenSource.CreateLinkedTokenSource(activeLifetime.Token);
            token = request.Token;
            audioMetadataOverview = null;
            audioMetadataOverviewState = "loading";
        }
        bool IsCurrentLocked() => audioMetadataOverviewOpen && AudioMetadataOverviewOwnerIsLive() &&
            audioMetadataOverviewSession == session && audioMetadataOverviewRequestGeneration == generation &&
            ReferenceEquals(audioMetadataOverviewRequest, request) && !token.IsCancellationRequested &&
            ReferenceEquals(client, activeClient) && ReferenceEquals(lifetime, activeLifetime) &&
            !activeLifetime.IsCancellationRequested && ActiveLibraryId == library;
        bool IsCurrent() { lock (audioMetadataOverviewGate) return IsCurrentLocked(); }
        void Apply(string state, StoredAudioMetadataOverview? snapshot = null, Exception? error = null)
        {
            post(() =>
            {
                lock (audioMetadataOverviewGate)
                {
                    if (!IsCurrentLocked()) return;
                    audioMetadataOverview = snapshot;
                    audioMetadataOverviewState = state;
                }
                RaiseAudioMetadataOverviewProperties();
                if (error is not null) ReportCommandError(error, isCurrent: IsCurrent);
            });
        }
        PublishAudioMetadataOverview();
        try
        {
            var result = await activeClient.SendAsync("library_get_stored_metadata_overview", new { activeLibrary = library }, token);
            if (!IsCurrent()) return;
            var snapshot = StoredAudioMetadataOverview.Parse(result);
            if (snapshot.LibraryId != library) throw new HostProtocolException("Stored metadata overview belongs to another library.");
            // Revision is advisory. An equal revision may contain refreshed stored values.
            Apply("ready", snapshot);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested || !IsCurrent()) { }
        catch (HostCommandException error) when (error.Code == "unknown-command")
        {
            if (IsCurrent()) Apply("unavailable");
        }
        catch (Exception error)
        {
            if (IsCurrent()) Apply("error", error: error);
        }
    }

    private void PublishAudioMetadataOverview()
    {
        long session, generation;
        lock (audioMetadataOverviewGate)
        {
            session = audioMetadataOverviewSession;
            generation = audioMetadataOverviewRequestGeneration;
        }
        post(() =>
        {
            lock (audioMetadataOverviewGate)
                if (session != audioMetadataOverviewSession || generation != audioMetadataOverviewRequestGeneration) return;
            // Only notify; a late loading notification cannot write over ready/error.
            RaiseAudioMetadataOverviewProperties();
        });
    }

    private void RaiseAudioMetadataOverviewProperties()
    {
        RaisePropertyChanged(nameof(AudioMetadataOverviewAvailable));
        RaisePropertyChanged(nameof(AudioMetadataOverviewState));
        RaisePropertyChanged(nameof(AudioMetadataOverview));
    }
}
