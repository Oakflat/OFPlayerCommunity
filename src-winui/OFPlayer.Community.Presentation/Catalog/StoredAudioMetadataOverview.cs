using System.Globalization;
using System.Text;
using System.Text.Json;

namespace OFPlayer.WinUI.Core.Catalog;

/// <summary>A count of stored labels, not a codec or audio-quality assertion.</summary>
public sealed record StoredAudioMetadataBucket(string Key, long Count);

/// <summary>A bounded, complete snapshot of one authorized local library.</summary>
public sealed class StoredAudioMetadataOverview
{
    private static readonly string[] FormatKeys =
        ["aac", "aifc", "aiff", "alac", "ape", "dff", "dsf", "flac", "m4a", "mp3", "mp4", "ogg", "opus", "wav", "wavpack", "wma", "unknown", "other"];
    private static readonly string[] SampleRateKeys =
        ["8000", "11025", "12000", "16000", "22050", "24000", "32000", "44100", "48000", "64000", "88200", "96000", "176400", "192000", "352800", "384000", "705600", "768000", "2822400", "5644800", "11289600", "22579200", "45158400", "unknown", "other"];
    private static readonly string[] BitDepthKeys = ["1", "8", "16", "20", "24", "32", "64", "unknown", "other"];

    public string LibraryId { get; }
    public ulong CatalogRevision { get; }
    public long TotalTrackCount { get; }
    public IReadOnlyList<StoredAudioMetadataBucket> Formats { get; }
    public IReadOnlyList<StoredAudioMetadataBucket> SampleRates { get; }
    public IReadOnlyList<StoredAudioMetadataBucket> BitDepths { get; }

    private StoredAudioMetadataOverview(string libraryId, ulong revision, long total,
        IReadOnlyList<StoredAudioMetadataBucket> formats, IReadOnlyList<StoredAudioMetadataBucket> sampleRates,
        IReadOnlyList<StoredAudioMetadataBucket> bitDepths)
    {
        LibraryId = libraryId;
        CatalogRevision = revision;
        TotalTrackCount = total;
        Formats = formats;
        SampleRates = sampleRates;
        BitDepths = bitDepths;
    }

    public static StoredAudioMetadataOverview Parse(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object) throw Invalid("The result must be an object.");
        // Measure the original result, including whitespace/escapes, not a smaller DTO serialization.
        if (Encoding.UTF8.GetByteCount(value.GetRawText()) > 16_384) throw Invalid("The result exceeds 16 KiB.");
        RequireFields(value, "schemaVersion", "libraryId", "catalogRevision", "totalTrackCount", "formats", "sampleRates", "bitDepths");
        if (ReadCount(value.GetProperty("schemaVersion")) != 1) throw Invalid("Unsupported schema version.");
        var library = ReadString(value.GetProperty("libraryId"));
        if (string.IsNullOrWhiteSpace(library) || Encoding.UTF8.GetByteCount(library) > 512)
            throw Invalid("Invalid library identity.");
        var revisionText = ReadString(value.GetProperty("catalogRevision"));
        if (revisionText.Length is 0 or > 20 || revisionText.Length > 1 && revisionText[0] == '0' ||
            revisionText.Any(character => character is < '0' or > '9') ||
            !ulong.TryParse(revisionText, NumberStyles.None, CultureInfo.InvariantCulture, out var revision))
            throw Invalid("The revision must be a canonical decimal u64 string.");
        var total = ReadCount(value.GetProperty("totalTrackCount"));
        return new(library, revision, total,
            ReadBuckets(value.GetProperty("formats"), FormatKeys, total),
            ReadBuckets(value.GetProperty("sampleRates"), SampleRateKeys, total),
            ReadBuckets(value.GetProperty("bitDepths"), BitDepthKeys, total));
    }

    private static IReadOnlyList<StoredAudioMetadataBucket> ReadBuckets(JsonElement value, string[] keys, long total)
    {
        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() != keys.Length)
            throw Invalid("Invalid histogram cardinality.");
        var buckets = new StoredAudioMetadataBucket[keys.Length];
        long sum = 0;
        var index = 0;
        foreach (var item in value.EnumerateArray())
        {
            RequireFields(item, "key", "count");
            var key = ReadString(item.GetProperty("key"));
            if (key != keys[index]) throw Invalid("Histogram keys must match the fixed order.");
            var count = ReadCount(item.GetProperty("count"));
            // Since sum <= total, subtraction is safe and rejects overflow before addition.
            if (count > total - sum) throw Invalid("Histogram counts exceed the total.");
            sum = checked(sum + count);
            buckets[index++] = new(key, count);
        }
        if (sum != total) throw Invalid("Histogram counts do not conserve the total.");
        return Array.AsReadOnly(buckets);
    }

    private static void RequireFields(JsonElement value, params string[] expected)
    {
        if (value.ValueKind != JsonValueKind.Object) throw Invalid("Expected an object.");
        var remaining = new HashSet<string>(expected, StringComparer.Ordinal);
        foreach (var field in value.EnumerateObject())
            if (!remaining.Remove(field.Name)) throw Invalid("Duplicate or unknown field.");
        if (remaining.Count != 0) throw Invalid("Required field is missing.");
    }

    private static string ReadString(JsonElement value) => value.ValueKind == JsonValueKind.String
        ? value.GetString()! : throw Invalid("Expected a string.");

    private static long ReadCount(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt64(out var count) || count < 0)
            throw Invalid("Expected a nonnegative Int64 integer.");
        return count;
    }

    private static HostProtocolException Invalid(string reason) => new($"Invalid stored audio metadata overview: {reason}");
}
