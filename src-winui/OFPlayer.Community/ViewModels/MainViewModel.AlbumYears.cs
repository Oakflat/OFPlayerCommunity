using OFPlayer.WinUI.Core;
using OFPlayer.WinUI.Core.Catalog;
using OFPlayer_WinUI.Models;

namespace OFPlayer_WinUI.ViewModels;

/// <summary>Tag-year filtering and card ordering over complete local album groups.</summary>
public sealed partial class MainViewModel
{
    private NativeHostClient? albumYearClient;
    private CancellationTokenSource? albumYearLifetime;
    private string? albumYearLibrary;
    private long albumYearNavigationGeneration;
    private long albumYearPresentationGeneration;
    private long albumYearAppliedPresentation = -1;
    private AlbumYearSummary? albumYearSummary;
    private IReadOnlyList<AlbumYearOption> albumYearOptions = Array.Empty<AlbumYearOption>();
    private int? selectedAlbumYear;
    private string albumSortOption = "name";
    private string albumYearFilterState = "inactive";
    private bool albumYearVisibilitySubscribed;
    private bool albumYearRemoteVisible;
    private NativeHostClient? albumSortDefaultClient;
    private CancellationTokenSource? albumSortDefaultLifetime;
    private AlbumSortDefault albumSortDefault = AlbumSortDefault.Create("name");
    private bool albumSortDefaultLoaded, albumSortDefaultBusy, albumSortDefaultUnconfirmed;
    private bool albumSortUserSelected;
    private long albumSortDefaultReadEpoch, albumSortDefaultSaveEpoch;

    public bool IsAlbumYearView => !IsRemoteMode && ActiveCollectionRef == "view:albums" &&
        activeGroupKind == "album" && activeGroupKey is null && parentArtist is null;

    public bool AlbumYearFilterAvailable
    {
        get
        {
            ObserveAlbumYearOwner();
            return IsAlbumYearView && AlbumYearOwnerIsLive && albumYearFilterState == "ready" && albumYearSummary is not null;
        }
    }

    public string AlbumYearFilterState
    {
        get
        {
            ObserveAlbumYearOwner();
            return IsAlbumYearView && AlbumYearOwnerIsLive ? albumYearFilterState : "inactive";
        }
    }

    public IReadOnlyList<AlbumYearOption> AlbumYearOptions =>
        AlbumYearFilterAvailable ? albumYearOptions : Array.Empty<AlbumYearOption>();

    public int? SelectedAlbumYear
    {
        get { ObserveAlbumYearOwner(); return selectedAlbumYear; }
    }

    public int AlbumYearTotalCount => AlbumYearFilterAvailable ? albumYearSummary!.Groups.Count : 0;

    // "name" means the exact incoming native order, not a second label sort.
    // Choosing an option remains transient. Only the separate explicit action
    // persists a default for this local profile; it never writes playback state.
    public string AlbumSortOption
    {
        get { ObserveAlbumYearOwner(); return albumSortOption; }
    }

    public bool AlbumSortAvailable => AlbumYearFilterAvailable;

    public string AlbumSortDefaultOption
    { get { ObserveAlbumYearOwner(); return albumSortDefaultLoaded ? albumSortDefault.Option : "name"; } }
    public bool AlbumSortDefaultLoaded
    { get { ObserveAlbumYearOwner(); return albumSortDefaultLoaded; } }
    public bool AlbumSortDefaultConfigured
    { get { ObserveAlbumYearOwner(); return albumSortDefaultLoaded && albumSortDefault.IsConfigured; } }
    public bool AlbumSortDefaultWritable
    { get { ObserveAlbumYearOwner(); return albumSortDefaultLoaded && albumSortDefault.IsWritable; } }
    public bool AlbumSortDefaultBusy
    { get { ObserveAlbumYearOwner(); return albumSortDefaultBusy; } }
    public bool AlbumSortDefaultUnconfirmed
    { get { ObserveAlbumYearOwner(); return albumSortDefaultUnconfirmed; } }
    public bool CanSaveAlbumSortDefault => AlbumSortAvailable && AlbumSortDefaultWritable && !albumSortDefaultBusy;
    public bool CanRefreshAlbumSortDefault => !closing && IsConnected && client is not null &&
        lifetime is not null && !lifetime.IsCancellationRequested && !IsRemoteMode && !AlbumSortDefaultBusy;

    private bool AlbumYearOwnerIsLive => !closing && IsConnected && !string.IsNullOrWhiteSpace(ActiveLibraryId) &&
        client is not null && lifetime is not null &&
        !lifetime.IsCancellationRequested && ReferenceEquals(albumYearClient, client) &&
        ReferenceEquals(albumYearLifetime, lifetime) && albumYearLibrary == ActiveLibraryId;

    // Host replacement is not necessarily accompanied by a library setter. Every
    // projection and local action observes the actual client and lifetime, never
    // a playback/remote owner classification or just the library's string value.
    private void ObserveAlbumYearOwner()
    {
        if (!albumYearVisibilitySubscribed)
        {
            albumYearVisibilitySubscribed = true;
            albumYearRemoteVisible = IsRemoteMode;
            PropertyChanged += AlbumYearVisibilityChanged;
        }
        ObserveAlbumSortDefaultOwner();
        var changed = !ReferenceEquals(albumYearClient, client) || !ReferenceEquals(albumYearLifetime, lifetime) ||
            albumYearLibrary != ActiveLibraryId;
        if (!changed && (AlbumYearOwnerIsLive || albumYearSummary is null && selectedAlbumYear is null &&
            albumYearFilterState == "inactive")) return;
        albumYearClient = client;
        albumYearLifetime = lifetime;
        albumYearLibrary = ActiveLibraryId;
        albumYearSummary = null;
        albumYearOptions = Array.Empty<AlbumYearOption>();
        selectedAlbumYear = null;
        albumSortOption = albumSortDefaultLoaded ? albumSortDefault.Option : "name";
        albumSortUserSelected = false;
        RetireAlbumYearPresentation();
    }

    private void ObserveAlbumSortDefaultOwner()
    {
        if (ReferenceEquals(albumSortDefaultClient, client) && ReferenceEquals(albumSortDefaultLifetime, lifetime)) return;
        albumSortDefaultClient = client;
        albumSortDefaultLifetime = lifetime;
        albumSortDefault = AlbumSortDefault.Create("name");
        albumSortDefaultLoaded = albumSortDefaultBusy = albumSortDefaultUnconfirmed = false;
        Interlocked.Increment(ref albumSortDefaultReadEpoch);
        Interlocked.Increment(ref albumSortDefaultSaveEpoch);
    }

    private void RetireAlbumSortDefaultRequests()
    {
        Interlocked.Increment(ref albumSortDefaultReadEpoch);
        Interlocked.Increment(ref albumSortDefaultSaveEpoch);
        // An already-sent preference write can still commit. Retiring its UI
        // result is not cancellation or rollback of the native persistence RPC.
        if (albumSortDefaultBusy) albumSortDefaultUnconfirmed = true;
        albumSortDefaultBusy = false;
    }

    public Task RefreshAlbumSortDefaultAsync() => ReadAlbumSortDefaultAsync(reconciliation: false);

    private async Task ReadAlbumSortDefaultAsync(bool reconciliation)
    {
        ObserveAlbumYearOwner();
        if (!CanRefreshAlbumSortDefault) return;
        var owner = client!;
        var session = lifetime!;
        var token = session.Token;
        var library = ActiveLibraryId;
        var navigation = CaptureAlbumYearNavigation();
        var epoch = Interlocked.Increment(ref albumSortDefaultReadEpoch);
        bool Current() => !closing && IsConnected && !IsRemoteMode && !token.IsCancellationRequested &&
            ReferenceEquals(owner, client) && ReferenceEquals(session, lifetime) && library == ActiveLibraryId &&
            Interlocked.Read(ref albumSortDefaultReadEpoch) == epoch && IsAlbumYearNavigationCurrent(navigation);
        try
        {
            var response = await owner.SendAsync("desktop_preferences_load", null, token);
            if (!Current()) return;
            var value = AlbumSortDefault.FromLoadResponse(response);
            if (!Current()) return;
            albumSortDefault = value;
            albumSortDefaultLoaded = true;
            if (!reconciliation) albumSortDefaultUnconfirmed = false;
            // A prior or pending manual choice wins. Automatic reconciliation
            // only observes storage; it never applies a sort or replays a write.
            if (!reconciliation && !albumSortUserSelected && albumSortOption != value.Option)
            {
                albumSortOption = value.Option;
                if (AlbumSortAvailable) QueueAlbumYearPresentation();
            }
            post(() => { if (Current()) RaiseAlbumYearProperties(); });
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested || !Current()) { }
        catch (Exception error)
        {
            if (!Current()) return;
            albumSortDefaultLoaded = false;
            post(() =>
            {
                if (!Current()) return;
                RaiseAlbumYearProperties();
                ReportCommandError(error, isCurrent: Current);
            });
        }
    }

    public async Task SaveAlbumSortDefaultAsync()
    {
        ObserveAlbumYearOwner();
        if (!CanSaveAlbumSortDefault) return;
        var requested = AlbumSortDefault.Create(albumSortOption);
        var owner = client!;
        var session = lifetime!;
        var token = session.Token;
        var library = ActiveLibraryId;
        var navigation = CaptureAlbumYearNavigation();
        Interlocked.Increment(ref albumSortDefaultReadEpoch);
        var epoch = Interlocked.Increment(ref albumSortDefaultSaveEpoch);
        bool Current() => !closing && IsConnected && !IsRemoteMode && !token.IsCancellationRequested &&
            ReferenceEquals(owner, client) && ReferenceEquals(session, lifetime) && library == ActiveLibraryId &&
            Interlocked.Read(ref albumSortDefaultSaveEpoch) == epoch && IsAlbumYearNavigationCurrent(navigation);
        albumSortDefaultBusy = true;
        albumSortDefaultUnconfirmed = false;
        RaiseAlbumYearProperties();
        var reconcile = false;
        try
        {
            var response = await owner.SendAsync("desktop_preferences_save",
                new { patch = new { albumCardSortDefault = requested.ToWireValue() } }, token);
            if (!Current()) return;
            var confirmed = AlbumSortDefault.ConfirmSaveResponse(response, requested);
            if (!Current()) return;
            albumSortDefault = confirmed;
            albumSortDefaultLoaded = true;
            // Do not overwrite a transient choice made while this save awaited.
            post(() => { if (Current()) RaiseAlbumYearProperties(); });
        }
        catch (Exception error)
        {
            if (!Current()) return;
            albumSortDefaultUnconfirmed = true;
            reconcile = true;
            post(() => { if (Current()) ReportCommandError(error, isCurrent: Current); });
        }
        finally
        {
            // A late finally from an old owner must not clear a newer save.
            if (ReferenceEquals(owner, client) && ReferenceEquals(session, lifetime) &&
                Interlocked.Read(ref albumSortDefaultSaveEpoch) == epoch)
            {
                albumSortDefaultBusy = false;
                post(() => { if (Current()) RaiseAlbumYearProperties(); });
            }
        }
        if (reconcile && Current()) await ReadAlbumSortDefaultAsync(reconciliation: true);
    }

    private void AlbumYearVisibilityChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
    {
        if (args.PropertyName != nameof(IsRemoteMode) || albumYearRemoteVisible == IsRemoteMode) return;
        albumYearRemoteVisible = IsRemoteMode;
        ObserveAlbumYearOwner();
        // Remote browsing overlays the local page without Catalog navigation.
        // Retire synchronously in the existing visibility notification: posting
        // this work would let an on -> off cycle revive older queued callbacks.
        RetireAlbumYearPresentation();
        RaiseAlbumYearProperties();
        // The return grants only a new local catalog read, never playback or
        // remote/audio ownership. Tracks, artists, genres and inactive libraries
        // do not acquire an album-root request from an overlay transition.
        if (!albumYearRemoteVisible && IsAlbumYearView && AlbumYearOwnerIsLive)
            _ = LoadAlbumYearSummaryAsync();
    }

    private void AlbumYearLibraryChanged()
    {
        ObserveAlbumYearOwner();
        RaiseAlbumYearProperties();
    }

    private void RetireAlbumYearPresentation()
    {
        RetireAlbumSortDefaultRequests();
        Interlocked.Increment(ref albumYearNavigationGeneration);
        Interlocked.Increment(ref albumYearPresentationGeneration);
        albumYearAppliedPresentation = -1;
        albumYearFilterState = "inactive";
        if (groupPresentation is { } owner && owner.Kind == "album" && owner.Artist is null)
            groupPresentation = null;
    }

    private long CaptureAlbumYearNavigation()
    {
        ObserveAlbumYearOwner();
        return Interlocked.Read(ref albumYearNavigationGeneration);
    }

    private bool IsAlbumYearNavigationCurrent(long generation)
    {
        ObserveAlbumYearOwner();
        return Interlocked.Read(ref albumYearNavigationGeneration) == generation;
    }

    private long? CaptureAlbumYearCardPresentation() => IsAlbumYearView
        ? Interlocked.Read(ref albumYearPresentationGeneration) : null;

    private bool IsAlbumYearCardCurrent(long? presentation)
    {
        if (presentation is null) return true; // Existing artist/genre card authority remains unchanged.
        ObserveAlbumYearOwner();
        return AlbumYearOwnerIsLive && IsAlbumYearView && (albumYearFilterState is "ready" or "unavailable") &&
            Interlocked.Read(ref albumYearPresentationGeneration) == presentation && albumYearAppliedPresentation == presentation;
    }

    // Retire queued work when navigation is requested, not only when its posted
    // callback runs. A -> B -> A can never make an older callback current again.
    // Await the accepted UI destination before issuing its existing catalog reads.
    private async Task<bool> ApplyAlbumYearNavigationAsync(Action apply)
    {
        ObserveAlbumYearOwner();
        var activeClient = client;
        var activeLifetime = lifetime;
        var token = activeLifetime?.Token ?? CancellationToken.None;
        RetireAlbumYearPresentation();
        var generation = Interlocked.Read(ref albumYearNavigationGeneration);
        var appliedGeneration = generation;
        bool IsCurrent(long expected) => !closing && !token.IsCancellationRequested &&
            ReferenceEquals(client, activeClient) && ReferenceEquals(lifetime, activeLifetime) &&
            IsAlbumYearNavigationCurrent(expected);
        var applied = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        post(() =>
        {
            if (!IsCurrent(generation)) { applied.TrySetResult(false); return; }
            try
            {
                apply();
                // A library setter in this action legitimately advances the scope.
                appliedGeneration = Interlocked.Read(ref albumYearNavigationGeneration);
                RaiseAlbumYearProperties();
                applied.TrySetResult(true);
            }
            catch (Exception error) { applied.TrySetException(error); }
        });
        try { return await applied.Task.WaitAsync(token) && IsCurrent(appliedGeneration); }
        catch (OperationCanceledException) when (token.IsCancellationRequested || closing) { return false; }
    }

    public void SetAlbumYearFilter(int? year)
    {
        if (!AlbumYearFilterAvailable || year is < 0 or > 9999) return;
        if (year is > 0 && !albumYearSummary!.YearFacets.Any(facet => facet.Year == year)) return;
        if (selectedAlbumYear == year) return;
        selectedAlbumYear = year;
        QueueAlbumYearPresentation();
    }

    public void SetAlbumSortOption(string? option)
    {
        if (option is not ("name" or "track-count" or "duration") || !AlbumSortAvailable) return;
        albumSortUserSelected = true; // Even an explicit same-value choice retires automatic restoration.
        if (albumSortOption == option) return;
        albumSortOption = option;
        QueueAlbumYearPresentation();
    }

    private void QueueAlbumYearPresentation()
    {
        var summary = albumYearSummary!;
        // Year and sort share one generation and capture the latest pair before
        // posting. Reversed callbacks cannot restore either older selection.
        var year = selectedAlbumYear;
        var sort = albumSortOption;
        var activeClient = client!;
        var activeLifetime = lifetime;
        var library = ActiveLibraryId;
        var generation = Interlocked.Read(ref albumYearNavigationGeneration);
        var presentation = Interlocked.Increment(ref albumYearPresentationGeneration);
        albumYearAppliedPresentation = -1;
        groupPresentation = null;
        bool IsCurrent() => !closing && IsConnected && ReferenceEquals(client, activeClient) &&
            ReferenceEquals(lifetime, activeLifetime) && activeLifetime?.IsCancellationRequested != true &&
            library == ActiveLibraryId && IsAlbumYearView && IsAlbumYearNavigationCurrent(generation) &&
            Interlocked.Read(ref albumYearPresentationGeneration) == presentation &&
            albumYearFilterState == "ready" && ReferenceEquals(albumYearSummary, summary);
        post(() =>
        {
            if (!IsCurrent()) return;
            ApplyAlbumYearGroups(ProjectAlbumYearCards(summary, year, sort));
            groupPresentation = (activeClient, library, "album", null);
            albumYearAppliedPresentation = presentation;
            RaiseAlbumYearProperties();
        });
    }

    private void AdoptHydratedAlbumYearSummary(AlbumYearSummary summary)
    {
        albumYearSummary = summary;
        albumYearOptions = BuildAlbumYearOptions(summary);
        if (selectedAlbumYear is > 0 && !summary.YearFacets.Any(facet => facet.Year == selectedAlbumYear))
            selectedAlbumYear = null;
    }

    private bool HasCachedAlbumYearSummary =>
        AlbumYearOwnerIsLive && albumYearSummary is { } summary && summary.LibraryId == ActiveLibraryId;

    private bool ApplyCachedAlbumYearSummaryIfAvailable()
    {
        ObserveAlbumYearOwner();
        if (!IsAlbumYearView || !HasCachedAlbumYearSummary || albumYearSummary is not { } summary) return false;
        albumYearFilterState = "ready";
        ApplyAlbumYearGroups(ProjectAlbumYearCards(summary, selectedAlbumYear, albumSortOption));
        groupPresentation = (client!, ActiveLibraryId, "album", null);
        albumYearAppliedPresentation = Interlocked.Read(ref albumYearPresentationGeneration);
        return true;
    }

    private async Task LoadAlbumYearSummaryAsync(Action? enterAlbumRoot = null)
    {
        ObserveAlbumYearOwner();
        if (!AlbumYearOwnerIsLive || (enterAlbumRoot is null && !IsAlbumYearView)) return;
        if (enterAlbumRoot is not null) RetireAlbumYearPresentation();
        var activeClient = client!;
        var activeLifetime = lifetime!;
        var library = ActiveLibraryId;
        var collection = ActiveCollectionRef;
        var generation = Interlocked.Read(ref albumYearNavigationGeneration);
        pageRequest?.Cancel();
        pageRequest?.Dispose();
        pageRequest = CancellationTokenSource.CreateLinkedTokenSource(activeLifetime.Token);
        var token = pageRequest.Token;
        var epoch = Interlocked.Increment(ref pageEpoch);
        var reusingCached = enterAlbumRoot is null && albumYearFilterState == "ready" &&
            albumYearSummary is { } cachedSummary && cachedSummary.LibraryId == library &&
            groupPresentation == (activeClient, library, "album", null);
        if (enterAlbumRoot is null && TryReuseCurrentAlbumYearView(activeClient, library, epoch)) return;
        var presentation = reusingCached
            ? Interlocked.Read(ref albumYearPresentationGeneration)
            : Interlocked.Increment(ref albumYearPresentationGeneration);
        if (!reusingCached) albumYearAppliedPresentation = -1;
        bool entered = enterAlbumRoot is null;
        if (entered && !reusingCached)
        {
            albumYearFilterState = "loading";
            groupPresentation = null;
        }
        bool IsCurrent() => !closing && IsConnected && ReferenceEquals(client, activeClient) &&
            ReferenceEquals(lifetime, activeLifetime) && !activeLifetime.IsCancellationRequested &&
            !token.IsCancellationRequested && Interlocked.Read(ref pageEpoch) == epoch &&
            library == ActiveLibraryId && (entered ? IsAlbumYearView : !IsRemoteMode && ActiveCollectionRef == collection) &&
            IsAlbumYearNavigationCurrent(generation);
        bool CanApply() => IsCurrent() && (reusingCached || Interlocked.Read(ref albumYearPresentationGeneration) == presentation);
        Task PublishAsync(Action publish)
        {
            var applied = enterAlbumRoot is null ? null : new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            post(() =>
            {
                try
                {
                    if (!CanApply()) return;
                    if (!entered)
                    {
                        enterAlbumRoot!();
                        entered = true;
                    }
                    publish();
                    if (enterAlbumRoot is not null) NavigationChanged?.Invoke();
                }
                catch (Exception error) when (applied is not null) { applied.TrySetException(error); }
                finally { applied?.TrySetResult(); }
            });
            return applied?.Task.WaitAsync(token) ?? Task.CompletedTask;
        }
        if (entered && !reusingCached) post(() =>
        {
            if (!CanApply() || albumYearFilterState != "loading") return;
            IsLoadingPage = true;
            RaiseAlbumYearProperties();
        });

        try
        {
            System.Text.Json.JsonElement result;
            try
            {
                result = await activeClient.SendAsync("desktop_catalog_album_year_summary", new { activeLibrary = library }, token);
            }
            catch (HostCommandException error) when (error.Code == "unknown-command")
            {
                // Only absence of this exact command permits a single legacy read.
                // Authorization, database, timeout and malformed-data failures never
                // become an unsupported-host downgrade or fabricated unknown years.
                if (!CanApply()) return;
                var legacy = await activeClient.SendAsync("desktop_catalog_group_summary",
                    new { activeLibrary = library, groupKind = "album", artistFilter = (string?)null }, token);
                if (!CanApply()) return;
                var groups = GroupEntry.ListFromJson(legacy, "album");
                await PublishAsync(() =>
                {
                    rowArtworkRequests.Clear();
                    rowArtworkOrder.Clear();
                    albumYearSummary = null;
                    albumYearOptions = Array.Empty<AlbumYearOption>();
                    selectedAlbumYear = null;
                    albumYearFilterState = "unavailable";
                    ApplyAlbumYearGroups(groups);
                    groupPresentation = (activeClient, library, "album", null);
                    albumYearAppliedPresentation = presentation;
                    IsLoadingPage = false;
                    RaiseAlbumYearProperties();
                });
                return;
            }

            if (!CanApply()) return;
            var summary = AlbumYearSummary.Parse(result);
            if (summary.LibraryId != library) throw new HostProtocolException("Album tag-year summary belongs to another library.");
            if (albumYearSummary is { } previous && summary.CatalogRevision < previous.CatalogRevision)
                throw new HostProtocolException("Album tag-year summary revision moved backwards.");
            RecordAlbumYearSummarySnapshot(summary, result);
            if (reusingCached && albumYearSummary?.CatalogRevision == summary.CatalogRevision && albumYearFilterState == "ready")
                return;
            await PublishAsync(() =>
            {
                if (albumYearSummary?.CatalogRevision != summary.CatalogRevision)
                {
                    rowArtworkRequests.Clear();
                    rowArtworkOrder.Clear();
                }
                AdoptHydratedAlbumYearSummary(summary);
                albumYearFilterState = "ready";
                ApplyAlbumYearGroups(ProjectAlbumYearCards(summary, selectedAlbumYear, albumSortOption));
                groupPresentation = (activeClient, library, "album", null);
                albumYearAppliedPresentation = reusingCached
                    ? Interlocked.Read(ref albumYearPresentationGeneration) : presentation;
                IsLoadingPage = false;
                RaiseAlbumYearProperties();
            });
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested || !IsCurrent())
        {
            // A newer request, navigation, owner or shutdown retired this read.
        }
        catch (Exception error)
        {
            if (!CanApply()) return;
            await PublishAsync(() =>
            {
                albumYearFilterState = "error";
                groupPresentation = null;
                albumYearAppliedPresentation = -1;
                IsLoadingPage = false;
                RaiseAlbumYearProperties();
                ReportCommandError(error, isCurrent: IsCurrent);
            });
        }
        finally
        {
            if (IsCurrent()) post(() => { if (IsCurrent()) IsLoadingPage = false; });
        }
    }

    private static IReadOnlyList<GroupEntry> ProjectAlbumYearCards(AlbumYearSummary summary, int? year, string sort)
    {
        var order = sort switch
        {
            "track-count" => AlbumCardSortOrder.TrackCountDescending,
            "duration" => AlbumCardSortOrder.DurationDescending,
            _ => AlbumCardSortOrder.Native,
        };
        // Always start with the complete summary, never the visible cards or a
        // track page. Filtering removes cards, never members from an album.
        return AlbumCardOrdering.Apply(summary.Groups, order)
            .Where(group => year is null || (year == 0 ? group.Years.Count == 0 : group.Years.Contains(year.Value)))
            .Select(ToAlbumYearCard).ToArray();
    }

    private static GroupEntry ToAlbumYearCard(AlbumYearGroup group) =>
        new("album", group.Key, group.Label, group.TrackCount, group.DurationSeconds)
        {
            SampleTrackId = group.SampleTrackId,
            SampleArtwork = group.SampleArtwork,
            SearchHint = group.ArtistsText,
        };

    private void ApplyAlbumYearGroups(IReadOnlyList<GroupEntry> groups)
    {
        var query = SearchText.Trim();
        if (query.Length > 0) groups = groups.Where(group => group.MatchesSearch(query)).ToArray();
        ReconcileGroups(groups, "album");
        Tracks.Clear();
        TotalCount = groups.Count;
        HasMore = false;
        HasPrevious = false;
        TrackWindowOffset = 0;
        InvalidateTrackNavigation();
        RaisePropertyChanged(nameof(LoadedCount));
    }

    private void RaiseAlbumYearProperties()
    {
        RaisePropertyChanged(nameof(IsAlbumYearView));
        RaisePropertyChanged(nameof(AlbumYearFilterAvailable));
        RaisePropertyChanged(nameof(AlbumYearFilterState));
        RaisePropertyChanged(nameof(AlbumYearOptions));
        RaisePropertyChanged(nameof(SelectedAlbumYear));
        RaisePropertyChanged(nameof(AlbumYearTotalCount));
        RaisePropertyChanged(nameof(AlbumSortAvailable));
        RaisePropertyChanged(nameof(AlbumSortOption));
        RaisePropertyChanged(nameof(AlbumSortDefaultOption));
        RaisePropertyChanged(nameof(AlbumSortDefaultLoaded));
        RaisePropertyChanged(nameof(AlbumSortDefaultConfigured));
        RaisePropertyChanged(nameof(AlbumSortDefaultWritable));
        RaisePropertyChanged(nameof(AlbumSortDefaultBusy));
        RaisePropertyChanged(nameof(AlbumSortDefaultUnconfirmed));
        RaisePropertyChanged(nameof(CanSaveAlbumSortDefault));
        RaisePropertyChanged(nameof(CanRefreshAlbumSortDefault));
    }
}
