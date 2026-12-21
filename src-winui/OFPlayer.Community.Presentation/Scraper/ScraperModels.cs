using System.Text.Json;
using System.Text.Json.Serialization;

namespace OFPlayer.WinUI.Core.Scraper;

public sealed record ScraperProviderDescriptor(
    string Id, string DisplayName, bool RequiresKey, IReadOnlyList<string> KeyFields,
    IReadOnlyList<string> Capabilities, string DocsUrl, bool DefaultEnabled,
    ushort DefaultPriority, bool PreviewOnly)
{
    public static IReadOnlyList<ScraperProviderDescriptor> ParseList(JsonElement json) =>
        ScraperJson.Read<ScraperProviderDescriptor[]>(json);
}

public sealed record PublicProviderConfig(
    string Id, bool Enabled, ushort Priority, bool HasApiKey, bool HasClientId, bool HasClientSecret)
{
    public static PublicProviderConfig Parse(JsonElement json) => ScraperJson.Read<PublicProviderConfig>(json);
}

public sealed record ScraperProxyConfig(string Mode, string? Url);

public sealed record PublicScraperConfig(
    bool Enabled, bool AutoFetchArtistAvatars, string PreferredLanguage,
    ScraperProxyConfig Proxy, IReadOnlyList<PublicProviderConfig> Providers)
{
    public static PublicScraperConfig Parse(JsonElement json) => ScraperJson.Read<PublicScraperConfig>(json);
}

public sealed record ScraperCacheResult(long ClearedEntries, long ClearedArtistProfiles)
{
    public static ScraperCacheResult Parse(JsonElement json) => ScraperJson.Read<ScraperCacheResult>(json);
}

public sealed record ArtistProfile(
    string ArtistKey, string DisplayName, string AvatarPath, string BannerPath, string Bio,
    IReadOnlyList<string> Genres, string Country, string Mbid, string WikidataId,
    string? SourceProvider, string SourceUrl, bool IsManualOverride, long UpdatedAt, long ExpiresAt,
    IReadOnlyDictionary<string, ScraperAttribution> Attributions)
{
    public static ArtistProfile Parse(JsonElement json) => ScraperJson.Read<ArtistProfile>(json);

    public static IReadOnlyDictionary<string, ArtistProfile> ParseBatch(JsonElement json) =>
        ScraperJson.Read<Dictionary<string, ArtistProfile>>(json);
}

public sealed record ScraperAttribution(string Provider, string Url, string Credit, string LicenseUrl);

public abstract class ScraperCandidate
{
    public string Provider { get; init; } = "";
    public string SourceUrl { get; init; } = "";
    public ushort Confidence { get; init; }
    public IReadOnlyDictionary<string, ScraperAttribution> FieldSources { get; init; } =
        new Dictionary<string, ScraperAttribution>();

    // The host owns the candidate schema. Apply sends the original flattened object,
    // including field attribution and fields introduced by newer providers.
    [JsonIgnore]
    public JsonElement Raw { get; private set; }

    public static T Parse<T>(JsonElement json) where T : ScraperCandidate
    {
        var candidate = ScraperJson.Read<T>(json);
        candidate.Raw = json.Clone();
        return candidate;
    }
}

public sealed class ArtistCandidate : ScraperCandidate
{
    public string Name { get; init; } = "";
    public string AvatarUrl { get; init; } = "";
    public string BannerUrl { get; init; } = "";
    public string Bio { get; init; } = "";
    public IReadOnlyList<string> Genres { get; init; } = [];
    public string Country { get; init; } = "";
    public string Mbid { get; init; } = "";
    public string WikidataId { get; init; } = "";
    public IReadOnlyList<string> UrlRelations { get; init; } = [];
}

public sealed class AlbumCandidate : ScraperCandidate
{
    public string Album { get; init; } = "";
    public string Artist { get; init; } = "";
    public uint? Year { get; init; }
    public string CoverUrl { get; init; } = "";
    public string Description { get; init; } = "";
    public IReadOnlyList<string> Genres { get; init; } = [];
    public IReadOnlyList<string> Styles { get; init; } = [];
    public string Label { get; init; } = "";
    public string Mbid { get; init; } = "";
    public string ReleaseGroupMbid { get; init; } = "";
}

public sealed class TrackCandidate : ScraperCandidate
{
    public string Title { get; init; } = "";
    public string Artist { get; init; } = "";
    public string Album { get; init; } = "";
    public string AlbumArtist { get; init; } = "";
    public ulong? DurationMs { get; init; }
    public uint? TrackNumber { get; init; }
    public uint? DiscNumber { get; init; }
    public uint? Year { get; init; }
    public string Isrc { get; init; } = "";
    public IReadOnlyList<string> Genres { get; init; } = [];
    public string CoverUrl { get; init; } = "";
    public string Mbid { get; init; } = "";
    public string ReleaseMbid { get; init; } = "";
    public string ReleaseGroupMbid { get; init; } = "";
}

public sealed class LyricsCandidate : ScraperCandidate
{
    public string Title { get; init; } = "";
    public string Artist { get; init; } = "";
    public string Album { get; init; } = "";
    public ulong? DurationMs { get; init; }
    public string SyncedLyrics { get; init; } = "";
    public string PlainLyrics { get; init; } = "";
    public bool Instrumental { get; init; }

    public string Preview => string.IsNullOrWhiteSpace(SyncedLyrics) ? PlainLyrics : SyncedLyrics;
}

public enum ProviderStatus
{
    Hit,
    Miss,
    Disabled,
    MissingCredentials,
    MissingIdentifier,
    Error,
    PreviewOnly,
}

public sealed record ProviderOutcome(string Provider, ProviderStatus Status, ulong CandidateCount, string? Error)
{
    public static ProviderOutcome Parse(JsonElement json) => ScraperJson.Read<ProviderOutcome>(json);
}

public sealed record ScrapeBundle<T>(IReadOnlyList<T> Candidates, T? Merged, IReadOnlyList<ProviderOutcome> Outcomes)
    where T : ScraperCandidate
{
    public static ScrapeBundle<T> Parse(JsonElement json) => new(
        json.GetProperty("candidates").EnumerateArray().Select(ScraperCandidate.Parse<T>).ToArray(),
        json.GetProperty("merged") is { ValueKind: JsonValueKind.Object } merged ? ScraperCandidate.Parse<T>(merged) : null,
        ScraperJson.Read<ProviderOutcome[]>(json.GetProperty("outcomes")));
}

public sealed record ArtistFetch(ArtistProfile? Profile, ScrapeBundle<ArtistCandidate> Bundle)
{
    public static ArtistFetch Parse(JsonElement json) => new(
        json.GetProperty("profile") is { ValueKind: JsonValueKind.Object } profile ? ArtistProfile.Parse(profile) : null,
        ScrapeBundle<ArtistCandidate>.Parse(json.GetProperty("bundle")));
}

internal static class ScraperJson
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter<ProviderStatus>(JsonNamingPolicy.CamelCase, allowIntegerValues: false) },
    };

    internal static T Read<T>(JsonElement json) => json.Deserialize<T>(Options)
        ?? throw new JsonException("Missing scraper response.");
}
