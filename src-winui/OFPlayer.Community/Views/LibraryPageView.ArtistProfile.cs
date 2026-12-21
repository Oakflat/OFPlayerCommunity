using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using OFPlayer_WinUI.Models;
using OFPlayer_WinUI.Services;
using OFPlayer_WinUI.ViewModels;

namespace OFPlayer_WinUI.Views;

public sealed partial class LibraryPageView
{
    private const int ArtistPrefetchLimit = 12;
    private CancellationTokenSource? artistBrowseLifetime;
    private CancellationTokenSource? artistDetailLifetime;
    private string? artistBrowseLibrary;
    private string? displayedArtistKey;
    private string[] lastArtistViewport = [];
    private bool artistReadQueued;
    private bool artistBatchLoading;
    private bool artistReadDirty;
    private bool artistPrefetchStarted;
    private long artistVisibilityToken;

    private void InitializeArtistProfiles(MainViewModel model)
    {
        model.ArtistProfileChanged += OnArtistProfileChanged;
        model.ScraperConfigChanged += OnScraperConfigChanged;
        GroupsList.ContainerContentChanging += OnArtistContainerChanging;
        artistVisibilityToken = RegisterPropertyChangedCallback(VisibilityProperty, (_, _) =>
        {
            if (Visibility == Visibility.Visible) QueueApply();
            else RetireArtistProfiles();
        });
    }

    private void DisposeArtistProfiles()
    {
        if (viewModel is { } model)
        {
            model.ArtistProfileChanged -= OnArtistProfileChanged;
            model.ScraperConfigChanged -= OnScraperConfigChanged;
        }
        GroupsList.ContainerContentChanging -= OnArtistContainerChanging;
        UnregisterPropertyChangedCallback(VisibilityProperty, artistVisibilityToken);
        RetireArtistProfiles();
    }

    private void RetireArtistProfiles()
    {
        EndArtistBrowse();
        SetArtistDetailKey(null);
    }

    private void EndArtistBrowse()
    {
        artistBrowseLifetime?.Cancel();
        artistBrowseLifetime?.Dispose();
        artistBrowseLifetime = null;
        artistBrowseLibrary = null;
        lastArtistViewport = [];
        artistPrefetchStarted = false;
    }

    private void OnScraperConfigChanged()
    {
        EndArtistBrowse();
        QueueApply();
    }

    private void ApplyArtistSurfaces(MainViewModel model)
    {
        var showProfile = model.IsArtistDetail && !model.IsLyricsVisible && !model.IsRemoteMode;
        ArtistProfileBanner.Visibility = showProfile ? Visibility.Visible : Visibility.Collapsed;
        ScrapeAlbumButton.Visibility = model.IsScraperAlbumDetail && !model.IsLyricsVisible && !model.IsRemoteMode
            ? Visibility.Visible : Visibility.Collapsed;
        ScrapeAlbumButton.IsEnabled = model.IsConnected;
        var artistKey = showProfile ? model.ScraperArtistDetailKey : null;
        var key = Visibility == Visibility.Visible && model.IsConnected ? artistKey : null;
        if (SetArtistDetailKey(key) && key is not null)
        {
            artistDetailLifetime = new CancellationTokenSource();
            _ = LoadArtistDetailProfileAsync(model, key, artistDetailLifetime.Token);
        }
        if (artistKey is not null)
            ArtistProfileBanner.ShowArtist(model, artistKey, model.PageTitle, model.Tracks.FirstOrDefault());

        if (!model.IsConnected || !model.IsArtistList || model.IsRemoteMode || Visibility != Visibility.Visible)
        {
            EndArtistBrowse();
            return;
        }
        if (artistBrowseLifetime is null || artistBrowseLibrary != model.ActiveLibraryId)
        {
            EndArtistBrowse();
            artistBrowseLibrary = model.ActiveLibraryId;
            artistBrowseLifetime = new CancellationTokenSource();
        }
        QueueArtistGridProfiles();
    }

    private bool SetArtistDetailKey(string? key)
    {
        if (displayedArtistKey == key) return false;
        artistDetailLifetime?.Cancel();
        artistDetailLifetime?.Dispose();
        artistDetailLifetime = null;
        displayedArtistKey = key;
        return true;
    }

    private async Task LoadArtistDetailProfileAsync(MainViewModel model, string key, CancellationToken cancel)
    {
        try
        {
            await model.GetArtistProfilesBatchAsync([key], cancel);
            var providers = await model.ListScraperProvidersAsync(cancel);
            if (!cancel.IsCancellationRequested)
                ArtistProfileBanner.SetSources(providers.ToDictionary(provider => provider.Id));
        }
        catch (Exception)
        {
            // The existing portrait and local photo action stay available if the host is busy.
        }
    }

    private void OnArtistContainerChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.InRecycleQueue || args.Phase != 0) return;
        var isArtist = args.Item is GroupEntry { Kind: "artist" };
        if (args.ItemContainer.ContentTemplateRoot is FrameworkElement root)
        {
            if (root.FindName("GroupFrame") is Border frame)
            {
                var radius = isArtist ? new CornerRadius(78) : new CornerRadius(12);
                if (frame.CornerRadius != radius) frame.CornerRadius = radius;
            }
            var alignment = isArtist ? TextAlignment.Center : TextAlignment.Left;
            if (root.FindName("GroupTitle") is TextBlock title && title.TextAlignment != alignment)
                title.TextAlignment = alignment;
            if (root.FindName("GroupSummary") is TextBlock summary && summary.TextAlignment != alignment)
                summary.TextAlignment = alignment;
        }
        if (isArtist && viewModel is { IsArtistList: true })
            QueueArtistGridProfiles();
    }

    private void GroupAvatarLoaded(object sender, RoutedEventArgs args)
    {
        if (sender is Image image) UpdateGroupAvatar(image);
    }

    private void GroupAvatarChanged(FrameworkElement sender, DataContextChangedEventArgs args)
    {
        if (sender is Image image) UpdateGroupAvatar(image);
    }

    private void UpdateGroupAvatar(Image image)
    {
        var avatar = viewModel is { IsArtistList: true } model && image.DataContext is GroupEntry { Kind: "artist" } entry
            ? model.CachedArtistProfile(MainViewModel.ScraperArtistKey(entry.Key))?.AvatarPath : null;
        if (string.IsNullOrWhiteSpace(avatar))
        {
            if (image.Visibility == Visibility.Visible || image.Source is not null)
            {
                image.Visibility = Visibility.Collapsed;
                _ = ArtworkLoader.ApplyAsync(image, null);
                SetMonogramVisible(image, true);
            }
            return;
        }
        image.Visibility = Visibility.Visible;
        if (ArtworkLoader.TryApplyCached(image, avatar))
        {
            SetMonogramVisible(image, false);
            return;
        }
        if (image.DataContext is { } ctx)
            _ = ApplyKnownArtworkWithFallbackAsync(image, ctx, avatar);
        else
            _ = ArtworkLoader.ApplyAsync(image, avatar);
    }

    private void OnArtistProfileChanged(string key)
    {
        if (viewModel is not { } model) return;
        if (displayedArtistKey == key) ArtistProfileBanner.ApplyProfile(model.CachedArtistProfile(key));

        if (!model.IsArtistList || GroupsList.ItemsPanelRoot is not Panel panel) return;
        foreach (var container in panel.Children.OfType<GridViewItem>())
        {
            if (container.ContentTemplateRoot is FrameworkElement root &&
                root.FindName("GroupAvatar") is Image { DataContext: GroupEntry entry } image &&
                entry.Kind == "artist" && MainViewModel.ScraperArtistKey(entry.Key) == key)
                UpdateGroupAvatar(image);
        }
    }

    private void QueueArtistGridProfiles()
    {
        if (artistBrowseLifetime is null) return;
        if (artistBatchLoading) { artistReadDirty = true; return; }
        if (artistReadQueued) return;
        artistReadQueued = DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, async () =>
        {
            artistReadQueued = false;
            await LoadArtistViewportAsync();
        });
    }

    private async Task LoadArtistViewportAsync()
    {
        if (artistBrowseLifetime is not { } visit || viewModel is not { IsArtistList: true } model ||
            GroupsList.ItemsPanelRoot is not ItemsWrapGrid panel || GroupsList.Visibility != Visibility.Visible)
            return;
        var first = Math.Max(0, panel.FirstVisibleIndex);
        var last = Math.Min(model.Groups.Count - 1, panel.LastVisibleIndex);
        if (last < first) return;

        var artists = model.Groups.Skip(first).Take(last - first + 1)
            .Where(group => group.Kind == "artist" && CatalogNames.IsKnown(group.Label))
            .Select(group => (Key: MainViewModel.ScraperArtistKey(group.Key), Name: group.Label))
            .Where(artist => artist.Key.Length > 0).DistinctBy(artist => artist.Key).ToArray();
        var keys = artists.Select(artist => artist.Key).ToArray();
        if (keys.SequenceEqual(lastArtistViewport)) return;
        lastArtistViewport = keys;
        artistBatchLoading = true;
        var cancel = visit.Token;
        try
        {
            await model.GetArtistProfilesBatchAsync(keys, cancel);
            if (!cancel.IsCancellationRequested && !artistPrefetchStarted)
            {
                var missing = artists.Where(artist => model.CachedArtistProfile(artist.Key) is null &&
                        !model.HasAttemptedArtistPrefetch(artist.Key))
                    .Take(ArtistPrefetchLimit).ToArray();
                if (missing.Length > 0)
                {
                    artistPrefetchStarted = true;
                    _ = PrefetchArtistProfilesAsync(model, missing, cancel);
                }
            }
        }
        catch (Exception)
        {
            // Browsing continues with album art when no scraper response is available.
        }
        finally
        {
            artistBatchLoading = false;
            if (artistReadDirty)
            {
                artistReadDirty = false;
                QueueArtistGridProfiles();
            }
        }
    }

    private static async Task PrefetchArtistProfilesAsync(MainViewModel model, (string Key, string Name)[] artists,
        CancellationToken cancel)
    {
        try
        {
            var config = await model.GetScraperConfigAsync(cancel);
            if (!config.Enabled || !config.AutoFetchArtistAvatars) return;
            foreach (var batch in artists.Chunk(2))
            {
                if (cancel.IsCancellationRequested) return;
                await Task.WhenAll(batch.Select(artist => FetchPortraitAsync(model, artist, cancel)));
            }
        }
        catch (Exception)
        {
            // Prefetch does not surface connection failures or cancellation to the browser.
        }
    }

    private static async Task FetchPortraitAsync(MainViewModel model, (string Key, string Name) artist, CancellationToken cancel)
    {
        try
        {
            if (cancel.IsCancellationRequested) return;
            if (model.CachedArtistProfile(artist.Key) is null)
            {
                await model.FetchArtistAsync(artist.Key, artist.Name, cancel: cancel);
                if (!cancel.IsCancellationRequested) model.MarkArtistPrefetchAttempted(artist.Key);
            }
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            // Cancelled before completion; keep retryable on next visit.
        }
        catch (Exception)
        {
            if (!cancel.IsCancellationRequested) model.MarkArtistPrefetchAttempted(artist.Key);
            // One provider or artist failure does not stop the rest of the batch.
        }
    }

    private void ApplyArtistScraperStrings()
    {
        ArtistProfileBanner.ApplyStrings();
        ScrapeAlbumButton.Content = Localization.GetScraper("scrape");
        ToolTipService.SetToolTip(ScrapeAlbumButton, Localization.GetScraper("albumTitle"));
        SearchOnlineLyricsButton.Text = Localization.GetScraper("lyricsTitle");
    }

    private async void OpenAlbumScraper(object sender, RoutedEventArgs args)
    {
        if (viewModel is not { IsConnected: true, IsScraperAlbumDetail: true } model || XamlRoot is not { } root) return;
        var sample = model.Tracks.FirstOrDefault();
        var artist = sample?.Artists.FirstOrDefault(CatalogNames.IsKnown) ?? sample?.Artist ?? "";
        await MetadataScraperDialog.ShowAlbumAsync(root, model, artist, model.PageTitle);
    }
}
