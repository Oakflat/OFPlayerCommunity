using System.Globalization;
using System.Text.Json;

namespace OFPlayer.WinUI.Core.Catalog;

/// <summary>A complete existing album group, not a year-filtered set of tracks.</summary>
public sealed record AlbumYearGroup(string Key, string Label, int TrackCount, double DurationSeconds,
    string SampleTrackId, IReadOnlyList<int> Years)
{
    public string? SampleArtwork { get; init; }
    public string ArtistsText { get; init; } = string.Empty;
}

public sealed record AlbumYearFacet(int Year, int Count);

/// <summary>Null selects all albums; zero selects albums with no valid tag year.</summary>
public sealed record AlbumYearOption(int? Year, int AlbumCount);

/// <summary>
/// Versioned, whole-library projection from the native catalog. The revision is
/// an observation, not an atomic content identity: equal revisions may contain
/// refreshed metadata. Album identities and their native ordering stay opaque.
/// </summary>
public sealed record AlbumYearSummary(string LibraryId, ulong CatalogRevision,
    IReadOnlyList<AlbumYearGroup> Groups, IReadOnlyList<AlbumYearFacet> YearFacets, int UnknownAlbumCount)
{
    private const double MaximumDisplaySeconds = 9e11;

    public static AlbumYearSummary Parse(JsonElement value)
    {
        RequireObject(value, "summary");
        if (ReadInteger(value, "schemaVersion", 1, 1) != 1) throw Invalid("Unsupported schema version.");
        var library = ReadString(value, "libraryId");
        var revisionText = ReadString(value, "catalogRevision");
        if (revisionText.Length > 20 || revisionText.Length > 1 && revisionText[0] == '0' ||
            revisionText.Any(character => character is < '0' or > '9') ||
            !ulong.TryParse(revisionText, NumberStyles.None, CultureInfo.InvariantCulture, out var revision))
            throw Invalid("catalogRevision must be a canonical decimal u64 string.");

        var groups = new List<AlbumYearGroup>();
        var keys = new HashSet<string>(StringComparer.Ordinal);
        var expectedFacets = new Dictionary<int, int>();
        var expectedUnknown = 0;
        foreach (var item in ReadArray(value, "groups").EnumerateArray())
        {
            RequireObject(item, "group");
            var key = ReadString(item, "key");
            if (!keys.Add(key)) throw Invalid("Duplicate album key.");
            var label = ReadString(item, "label");
            var count = ReadInteger(item, "trackCount", 1, int.MaxValue);
            var durationValue = Required(item, "durationSeconds");
            if (durationValue.ValueKind != JsonValueKind.Number || !durationValue.TryGetDouble(out var duration) ||
                !double.IsFinite(duration) || duration < 0 || duration > MaximumDisplaySeconds)
                throw Invalid("durationSeconds is outside the finite display range.");
            var sample = ReadString(item, "sampleTrackId");
            var years = new List<int>();
            var previous = 0;
            foreach (var yearValue in ReadArray(item, "years").EnumerateArray())
            {
                var year = Integer(yearValue, "year", 1, 9999);
                if (year <= previous) throw Invalid("Album years must be unique and ascending.");
                previous = year;
                years.Add(year);
                expectedFacets[year] = expectedFacets.GetValueOrDefault(year) + 1;
            }
            if (years.Count == 0) expectedUnknown++;
            // Do not sort or compare string order here. Rust UTF-8 ordering is
            // not .NET UTF-16 ordinal ordering (notably for supplementary text).
            groups.Add(new(key, label, count, duration, sample, years.AsReadOnly())
            {
                SampleArtwork = item.TryGetProperty("sampleArtwork", out var artwork) && artwork.ValueKind == JsonValueKind.String
                    ? artwork.GetString() : null,
                ArtistsText = item.TryGetProperty("artistsText", out var artists) && artists.ValueKind == JsonValueKind.String
                    ? artists.GetString() ?? string.Empty : string.Empty,
            });
        }

        var facets = new List<AlbumYearFacet>();
        var previousYear = 10000;
        foreach (var item in ReadArray(value, "yearFacets").EnumerateArray())
        {
            RequireObject(item, "facet");
            var year = ReadInteger(item, "year", 1, 9999);
            var count = ReadInteger(item, "count", 1, int.MaxValue);
            if (year >= previousYear || !expectedFacets.TryGetValue(year, out var expected) || count != expected)
                throw Invalid("Year facets must be descending, unique, and match complete album groups.");
            previousYear = year;
            facets.Add(new(year, count));
        }
        if (facets.Count != expectedFacets.Count) throw Invalid("Year facets are incomplete.");
        var unknown = ReadInteger(value, "unknownAlbumCount", 0, int.MaxValue);
        if (unknown != expectedUnknown) throw Invalid("Unknown album count does not match complete album groups.");
        return new(library, revision, groups.AsReadOnly(), facets.AsReadOnly(), unknown);
    }

    private static JsonElement Required(JsonElement value, string name) =>
        value.TryGetProperty(name, out var field) ? field : throw Invalid($"Missing {name}.");

    private static string ReadString(JsonElement value, string name)
    {
        var field = Required(value, name);
        if (field.ValueKind != JsonValueKind.String || field.GetString() is not { Length: > 0 } text)
            throw Invalid($"{name} must be a nonempty string.");
        return text;
    }

    private static JsonElement ReadArray(JsonElement value, string name)
    {
        var field = Required(value, name);
        return field.ValueKind == JsonValueKind.Array ? field : throw Invalid($"{name} must be an array.");
    }

    private static int ReadInteger(JsonElement value, string name, int minimum, int maximum) =>
        Integer(Required(value, name), name, minimum, maximum);

    private static int Integer(JsonElement value, string name, int minimum, int maximum)
    {
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out var number) || number < minimum || number > maximum)
            throw Invalid($"{name} must be an integer in {minimum}..{maximum}.");
        return number;
    }

    private static void RequireObject(JsonElement value, string name)
    {
        if (value.ValueKind != JsonValueKind.Object) throw Invalid($"{name} must be an object.");
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in value.EnumerateObject())
            if (!names.Add(property.Name)) throw Invalid($"Duplicate field in {name}.");
    }

    private static HostProtocolException Invalid(string reason) => new($"Invalid album tag-year summary: {reason}");
}
