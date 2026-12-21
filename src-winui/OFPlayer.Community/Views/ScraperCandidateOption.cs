using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media.Imaging;
using OFPlayer.WinUI.Core.Scraper;
using OFPlayer_WinUI.Services;

namespace OFPlayer_WinUI.Views;

internal sealed class ScraperCandidateOption
{
    private readonly Uri? imageUri;
    private BitmapImage? thumbnail;

    internal ScraperCandidateOption(ScraperCandidate candidate, bool merged,
        IReadOnlyDictionary<string, ScraperProviderDescriptor> providers)
    {
        Candidate = candidate;
        var sources = candidate.FieldSources.Values.Select(source => source.Provider)
            .Prepend(candidate.Provider).Distinct(StringComparer.Ordinal).ToArray();
        PreviewOnly = false;
        var sourceLabel = Join(sources.Select(id => ProviderName(id, providers)));
        ProviderLabel = Join(sourceLabel, Localization.FormatScraper("confidence", candidate.Confidence));
        ThumbnailCornerRadius = candidate is ArtistCandidate ? new CornerRadius(26) : new CornerRadius(6);

        var (title, summary, image, field) = Describe(candidate);
        Title = merged ? Localization.GetScraper("merged") : title;
        Summary = merged ? Join(title, summary) : summary;
        var imageProvider = candidate.FieldSources.GetValueOrDefault(field)?.Provider ?? candidate.Provider;
        imageUri = SafeImageUri(image, imageProvider);
    }

    internal ScraperCandidate Candidate { get; }
    internal bool PreviewOnly { get; }
    public string Title { get; }
    public string ProviderLabel { get; }
    public string Summary { get; }
    public BitmapImage? Thumbnail => imageUri is null ? null :
        thumbnail ??= new BitmapImage { DecodePixelWidth = 104, UriSource = imageUri };
    public Visibility ThumbnailVisibility => imageUri is null ? Visibility.Collapsed : Visibility.Visible;
    public CornerRadius ThumbnailCornerRadius { get; }

    internal static string ProviderName(string id, IReadOnlyDictionary<string, ScraperProviderDescriptor> providers) =>
        providers.TryGetValue(id, out var provider) ? provider.DisplayName : id;

    internal static string OutcomeLabel(ProviderOutcome outcome, IReadOnlyDictionary<string, ScraperProviderDescriptor> providers)
    {
        var name = ProviderName(outcome.Provider, providers);
        if (outcome.Status == ProviderStatus.Hit) return Localization.FormatScraper("hit", name, outcome.CandidateCount);
        var key = outcome.Status switch
        {
            ProviderStatus.Miss => "miss",
            ProviderStatus.Disabled => "disabled",
            ProviderStatus.MissingCredentials => "missingCredentials",
            ProviderStatus.MissingIdentifier => "missingIdentifier",
            ProviderStatus.PreviewOnly => "previewOnly",
            _ => "providerError",
        };
        if (outcome.CandidateCount > 0) name = Localization.FormatScraper("hit", name, outcome.CandidateCount);
        return Localization.FormatScraper("outcome", name, Localization.GetScraper(key));
    }

    private static (string Title, string Summary, string Image, string Field) Describe(ScraperCandidate candidate) =>
        candidate switch
        {
            ArtistCandidate artist => (artist.Name, Join(artist.Country, Join(artist.Genres), artist.Bio), artist.AvatarUrl, "avatarUrl"),
            AlbumCandidate album => (album.Album, Join(album.Artist, Number(album.Year), album.Label,
                Join(album.Genres), Join(album.Styles), album.Description), album.CoverUrl, "coverUrl"),
            TrackCandidate track => (track.Title, Join(track.Artist, track.Album, Number(track.Year),
                track.TrackNumber is > 0 ? Localization.FormatScraper("trackNumber", track.TrackNumber) : "",
                track.DiscNumber is > 0 ? Localization.FormatScraper("discNumber", track.DiscNumber) : "",
                Join(track.Genres)), track.CoverUrl, "coverUrl"),
            LyricsCandidate lyrics => (lyrics.Title, Join(lyrics.Artist, lyrics.Album,
                Localization.GetScraper(lyrics.Instrumental ? "instrumental" :
                    string.IsNullOrWhiteSpace(lyrics.SyncedLyrics) ? "plain" : "synced"),
                lyrics.Preview.Length > 240 ? lyrics.Preview[..240] + "…" : lyrics.Preview), "", ""),
            _ => ("", "", "", ""),
        };

    private static Uri? SafeImageUri(string image, string provider)
    {
        if (!Uri.TryCreate(image, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
            !uri.IsDefaultPort || uri.UserInfo.Length > 0 || uri.HostNameType != UriHostNameType.Dns)
            return null;

        var allowed = provider switch
        {
            "cover-art-archive" => HostIs(uri, "archive.org") || HostIs(uri, "coverartarchive.org"),
            "wikimedia" => HostIs(uri, "wikimedia.org"),
            "theaudiodb" => HostIs(uri, "theaudiodb.com"),
            "fanart-tv" => HostIs(uri, "fanart.tv"),
            "itunes" => HostIs(uri, "mzstatic.com"),
            "deezer" => HostIs(uri, "dzcdn.net"),
            "discogs" => HostIs(uri, "discogs.com") || HostIs(uri, "discogs.net"),
            "lastfm" => HostIs(uri, "last.fm") || uri.IdnHost == "lastfm.freetls.fastly.net",
            "spotify" => HostIs(uri, "scdn.co"),
            _ => false,
        };
        return allowed ? uri : null;
    }

    private static bool HostIs(Uri uri, string domain) =>
        uri.IdnHost.Equals(domain, StringComparison.OrdinalIgnoreCase) ||
        uri.IdnHost.EndsWith("." + domain, StringComparison.OrdinalIgnoreCase);

    private static string Number(uint? value) => value?.ToString(Localization.Culture) ?? "";
    private static string Join(params string[] values) => Join((IEnumerable<string>)values);
    private static string Join(IEnumerable<string> values) => string.Join(" · ", values.Where(value => !string.IsNullOrWhiteSpace(value)));
}
