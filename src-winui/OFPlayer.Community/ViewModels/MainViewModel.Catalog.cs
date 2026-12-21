using System.Collections.ObjectModel;
using System.Text.Json;
using OFPlayer.WinUI.Core;
using OFPlayer_WinUI.Models;

namespace OFPlayer_WinUI.ViewModels;

/// <summary>Persisted queue info extracted from command results (display only).</summary>
public sealed record SessionQueueInfo(IReadOnlyList<string> QueueTrackIds, ulong? Revision, string? CurrentTrackId)
{
    public static SessionQueueInfo FromJson(JsonElement element)
    {
        var ids = new List<string>();

        if (element.TryGetProperty("queueTrackIds", out var array) && array.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in array.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String)
                {
                    ids.Add(item.GetString()!);
                }
            }
        }

        return new SessionQueueInfo(ids, OFPlayer.WinUI.Core.Playback.PlaybackStateOrder.ReadRevision(element, "queueRevision"),
            element.TryGetProperty("currentTrackId", out var track) && track.ValueKind == JsonValueKind.String ? track.GetString() : null);
    }
}

/// <summary>
/// Catalog navigation, paging, search and selection (W2, partial of MainViewModel).
///
/// Search and sorting run in the Rust host (single source of truth). The view model
/// only keeps the current page, cancels superseded requests and drops stale
/// responses via a request epoch so late answers can never overwrite newer input.
/// </summary>
public sealed partial class MainViewModel
{
    private const int PageSize = 200;

    private readonly List<LibraryNode> libraries = new();
    private readonly List<PlaylistNode> playlists = new();

    private string pageTitle = Services.Localization.Get("nav.library");
    private string activeLibraryId = string.Empty;
    private string? activeCollectionRef;
    private string? activeGroupKind;
    private string? parentArtist;
    private string? parentArtistLabel;
    private (NativeHostClient Client, string Library, string Kind, string? Artist)? groupPresentation;
    private long artistAlbumsEpoch;
    private readonly Dictionary<(string LibraryId, string Kind), IReadOnlyList<GroupEntry>> groupSummaryCache = new();
    private readonly Dictionary<string, ulong> browseMetadataCheckedRevisions = new(StringComparer.Ordinal);
    public event Action? LibrarySurfaceRequested;

    public bool CanNavigateLocalMetadata => playback.ActiveTrackId is { } id && id != "external" &&
        !id.StartsWith("remote/", StringComparison.Ordinal);
    public Task NavigateToArtistAsync(string artistName) => NavigateToGroupAsync("artist", artistName);
    public Task NavigateToAlbumAsync(string albumName) => NavigateToGroupAsync("album", albumName);

    private async Task NavigateToGroupAsync(string kind, string name)
    {
        if (!CatalogNames.IsKnown(name) || client is null) return;
        LibrarySurfaceRequested?.Invoke();
        if (IsRemoteMode) CloseRemote();
        searchDebounce?.Cancel();
        await OpenGroupCoreAsync(new GroupEntry(kind, name.Trim(), name.Trim(), 0, 0), linkedMetadata: true);
    }
    public bool CanGoBackGroup => activeGroupKey is not null || parentArtist is not null;
    public bool IsArtistDetail => activeGroupKind == "artist" && activeGroupKey is not null;
    public bool IsArtistList => activeGroupKind == "artist" && activeGroupKey is null;
    public string ArtistSortOption { get; private set; } = "name";
    public bool NewTracksFirst { get; private set; }
    public async Task SetNewTracksFirstAsync(bool value)
    {
        NewTracksFirst = value;
        RaisePropertyChanged(nameof(NewTracksFirst));
        await PersistPreferencesAsync(new { newTracksFirst = value });
    }
    public async Task SetArtistSortOptionAsync(string value)
    {
        value = value == "track-count" ? value : "name";
        if (ArtistSortOption == value) return;
        ArtistSortOption = value;
        foreach (var key in groupSummaryCache.Keys.Where(key => key.Kind == "artist").ToArray())
            groupSummaryCache[key] = SortGroupEntries(groupSummaryCache[key], "artist", value);
        RaisePropertyChanged(nameof(ArtistSortOption));
        if (IsArtistList && groupSummaryCache.TryGetValue((ActiveLibraryId, "artist"), out var cached))
            ApplyFilteredGroupList(cached, "artist");
        await PersistPreferencesAsync(new { artistSortOption = value });
        if (IsArtistList && !groupSummaryCache.ContainsKey((ActiveLibraryId, "artist")))
            await LoadGroupSummaryAsync();
    }
    public string GroupBackLabel => AtLinkedGroup ? Services.Localization.Get("common.back") : parentArtist is not null && activeGroupKind == "album" && activeGroupKey is not null
        ? Services.Localization.Format("library.back.to", ("name", parentArtistLabel ?? parentArtist))
        : Services.Localization.Get(activeGroupKind == "artist" || parentArtist is not null ? "library.back.artists" : "library.back.albums");
    private string? activeGroupKey;
    private string searchText = string.Empty;
    private string typeFilter = string.Empty;
    private string sortOption = "recent";
    private readonly OFPlayer.WinUI.Core.Playback.CollectionSortPreferences collectionSorting = new();
    private NavigationCounts navigationCounts = NavigationCounts.Empty;
    private IReadOnlyList<string> availableFormats = Array.Empty<string>();
    private int totalCount;
    private int selectedCount;
    private int queueTrackCount;
    private bool isLoadingPage;
    private bool isMultiSelect;
    private bool hasMore;
    private bool hasPrevious;
    private int trackWindowOffset;
    private long trackNavigationRevision;
    private CancellationTokenSource? pageRequest;
    private CancellationTokenSource? searchDebounce;
    private long pageEpoch;
    /// <summary>Full filtered id list for the current page query (queue source).</summary>
    private IReadOnlyList<string> currentCollectionTrackIds = Array.Empty<string>();
    private IReadOnlyList<string> PresentedQueueIds => currentQueueTrackIds;

    public IReadOnlyList<LibraryNode> Libraries => libraries;

    public OFPlayer.WinUI.Core.Catalog.BatchObservableCollection<GroupEntry> Groups { get; } = new();

    /// <summary>True while the album/artist group list is shown (not inside a group).</summary>
    public bool IsGroupListVisible => activeGroupKind is not null && activeGroupKey is null;

    /// <summary>True while browsing tracks inside one album/artist group.</summary>
    public bool IsInsideGroup => activeGroupKind is not null && activeGroupKey is not null;

    public NavigationCounts Counts => navigationCounts;

    public string ActiveLibraryId
    {
        get => activeLibraryId;
        private set
        {
            if (activeLibraryId == value) return;
            SetProperty(ref activeLibraryId, value);
            AlbumYearLibraryChanged();
        }
    }

    public string? ActiveCollectionRef
    {
        get => activeCollectionRef;
        private set => SetProperty(ref activeCollectionRef, value);
    }

    public string SearchText
    {
        get => searchText;
        private set => SetProperty(ref searchText, value);
    }

    public string SortOption
    {
        get => sortOption;
        private set => SetProperty(ref sortOption, value);
    }

    public string TypeFilter
    {
        get => typeFilter;
        private set => SetProperty(ref typeFilter, value);
    }

    public IReadOnlyList<string> AvailableFormats
    {
        get => availableFormats;
        private set => SetProperty(ref availableFormats, value);
    }

    public int TotalCount
    {
        get => totalCount;
        private set => SetProperty(ref totalCount, value);
    }

    public int LoadedCount => Tracks.Count;

    public int SelectedCount
    {
        get => selectedCount;
        private set => SetProperty(ref selectedCount, value);
    }

    public int QueueTrackCount
    {
        get => queueTrackCount;
        private set => SetProperty(ref queueTrackCount, value);
    }

    public bool IsLoadingPage
    {
        get => isLoadingPage;
        private set => SetProperty(ref isLoadingPage, value);
    }

    public bool IsMultiSelect
    {
        get => isMultiSelect;
        private set => SetProperty(ref isMultiSelect, value);
    }

    public bool HasMore
    {
        get => hasMore;
        private set => SetProperty(ref hasMore, value);
    }

    /// <summary>Zero-based global index of the first displayed track.</summary>
    public int TrackWindowOffset
    {
        get => trackWindowOffset;
        private set => SetProperty(ref trackWindowOffset, value);
    }

    public bool HasPrevious
    {
        get => hasPrevious;
        private set => SetProperty(ref hasPrevious, value);
    }

    /// <summary>Changes for each query and authoritative refresh; preview caches use this key.</summary>
    public string TrackNavigationIdentity => string.Join("|", new[]
    {
        ActiveLibraryId, ActiveCollectionRef ?? "", activeGroupKind ?? "", activeGroupKey ?? "",
        parentArtist ?? "", SearchText, TypeFilter, SortOption, trackNavigationRevision.ToString(),
    }.Select(value => $"{value.Length}:{value}"));

    public IReadOnlyList<PlaylistNode> PlaylistsForLibrary(string libraryId, bool includeSystem = false) =>
        playlists.Where(playlist => playlist.LibraryId == libraryId && (includeSystem || playlist.Kind != "system")).ToList();

    public void ToggleMultiSelect() => IsMultiSelect = !IsMultiSelect;

    public void SetSelectedRows(IReadOnlyList<TrackQueryRow> rows) => SelectedCount = rows.Count;

    public void SetSortOption(string option)
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("MainViewModel.Catalog.SetSortOption");
        option = OFPlayer.WinUI.Core.Playback.CollectionSortPreferences.Normalize(option);
        if (SortOption == option)
        {
            return;
        }

        SortOption = option;
        InvalidateTrackNavigation();
        _ = PersistPreferencesAsync(collectionSorting.Set(ActiveCollectionRef, option));
        _ = LoadFirstPageAsync();
    }

    public void SetTypeFilter(string format)
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("MainViewModel.Catalog.SetTypeFilter");
        var normalized = format ?? string.Empty;

        if (TypeFilter == normalized)
        {
            return;
        }

        TypeFilter = normalized;
        InvalidateTrackNavigation();
        _ = LoadFirstPageAsync();
    }

    /// <summary>Debounced search: old keystrokes cancel their pending requests.</summary>
    public void SetSearchText(string text)
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("MainViewModel.Catalog.SetSearchText");
        var normalized = text ?? string.Empty;
        if (SearchText == normalized && !IsGroupListVisible)
        {
            return;
        }

        SearchText = normalized;
        InvalidateTrackNavigation();
        searchDebounce?.Cancel();
        searchDebounce?.Dispose();
        searchDebounce = null;
        if (IsAlbumYearView && AlbumYearFilterAvailable)
        {
            QueueAlbumYearPresentation();
            return;
        }
        if (IsGroupListVisible && activeGroupKind is { } groupKind)
        {
            if (groupSummaryCache.TryGetValue((ActiveLibraryId, groupKind), out var cached))
            {
                ApplyFilteredGroupList(cached, groupKind);
            }
            else
            {
                _ = LoadGroupSummaryAsync();
            }

            return;
        }

        searchDebounce = new CancellationTokenSource();
        var token = searchDebounce.Token;

        _ = SearchAfterDelayAsync(token);
    }

    private async Task SearchAfterDelayAsync(CancellationToken token)
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("MainViewModel.Catalog.SearchAfterDelayAsync");
        try
        {
            await Task.Delay(250, token);
            if (!closing && !IsGroupListVisible) await LoadFirstPageAsync();
        }
        catch (OperationCanceledException)
        {
            // A newer keystroke superseded this search.
        }
    }


    public async Task LoadMoreAsync()
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("MainViewModel.Catalog.LoadMoreAsync");
        if (IsLoadingPage || !HasMore || trackDragActive || savingTrackOrder)
        {
            return;
        }

        await LoadPageAsync(OFPlayer.WinUI.Core.Catalog.TrackWindowPaging.NextOffset(TrackWindowOffset, Tracks.Count), append: true);
    }

    public async Task LoadPreviousAsync()
    {
        if (IsLoadingPage || !HasPrevious || trackDragActive || savingTrackOrder) return;
        var start = OFPlayer.WinUI.Core.Catalog.TrackWindowPaging.PreviousStart(TrackWindowOffset, PageSize);
        await LoadTrackWindowAsync(start, append: false, prepend: true, CancellationToken.None);
    }

    /// <summary>
    /// Loads the library/playlist structure. `selectDefault` selects the first
    /// library after loading (startup); management mutations pass false so the
    /// current selection survives renames/reorders.
    /// </summary>
    private async Task LoadStructureAsync(bool selectDefault = true)
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("MainViewModel.Catalog.LoadStructureAsync");
        var activeClient = client;
        if (activeClient is null)
        {
            return;
        }

        var structureEpoch = Interlocked.Increment(ref catalogStructureEpoch);
        var structureJson = await activeClient.SendAsync("desktop_catalog_load_structure", new { includeRevision = true }, CancellationToken.None);
        if (closing || !ReferenceEquals(activeClient, client) ||
            Interlocked.Read(ref catalogStructureEpoch) != structureEpoch) return;
        var structure = CatalogStructure.FromJson(structureJson);

        libraries.Clear();
        OnCatalogStructureRevisionLoaded(structure, forceInvalidateWhenUnknown: !selectDefault);
        libraries.AddRange(structure.Libraries);
        playlists.Clear();
        playlists.AddRange(structure.Playlists);

        post(() =>
        {
            NavigationChanged?.Invoke();

            if (selectDefault && libraries.Count > 0)
            {
                _ = SelectLibraryAsync(libraries[0].Id);
            }
        });
    }

}
