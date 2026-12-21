using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace OFPlayer.WinUI.Core.Catalog;

/// <summary>
/// Persisted browse-index entry for an artist or legacy album group summary.
/// Keyed by library and authoritative catalog revision so restarts do not drop
/// the browse grid or force unnecessary re-queries when the catalog is unchanged.
/// </summary>
public sealed record CachedBrowseGroupItem(
    string Key,
    string Label,
    int TrackCount,
    double DurationSeconds,
    string? SampleTrackId,
    string? SampleArtwork,
    string SearchHint);

public sealed record CachedGroupSummarySnapshot(
    string LibraryId,
    string Kind,
    ulong CatalogRevision,
    IReadOnlyList<CachedBrowseGroupItem> Groups);

/// <summary>
/// Revision-keyed persistent disk cache for local Artists and Albums browse summaries
/// and per-library browse-metadata verification state. Entries have no short wall-clock
/// expiry: they remain valid across restarts until the catalog revision advances.
/// </summary>
public sealed class CatalogBrowseCache
{
    private const int SchemaVersion = 1;
    private const long MaxFileBytes = 32L * 1024 * 1024;
    private readonly string directory;
    private readonly object ioGate = new();

    public CatalogBrowseCache(string dataRoot)
    {
        if (string.IsNullOrWhiteSpace(dataRoot) || !Path.IsPathFullyQualified(dataRoot))
            throw new ArgumentException("Catalog browse cache requires a qualified data root.", nameof(dataRoot));
        directory = Path.Combine(Path.GetFullPath(dataRoot), "cache", "browse-index");
    }

    public string CacheDirectory => directory;

    public AlbumYearSummary? TryLoadAlbumYearSummary(string libraryId, ulong? expectedRevision = null)
    {
        if (string.IsNullOrWhiteSpace(libraryId)) return null;
        var path = EntryPath("album-years", libraryId);
        if (!TryReadJson(path, out var doc)) return null;
        using (doc)
        {
            try
            {
                var summary = AlbumYearSummary.Parse(doc.RootElement);
                if (!string.Equals(summary.LibraryId, libraryId, StringComparison.Ordinal)) return null;
                if (expectedRevision is { } expected && summary.CatalogRevision != expected) return null;
                return summary;
            }
            catch
            {
                TryDelete(path);
                return null;
            }
        }
    }

    public void SaveAlbumYearSummary(string libraryId, string rawJson)
    {
        if (string.IsNullOrWhiteSpace(libraryId) || string.IsNullOrWhiteSpace(rawJson)) return;
        if (Encoding.UTF8.GetByteCount(rawJson) > MaxFileBytes) return;
        WriteAtomically(EntryPath("album-years", libraryId), rawJson);
    }

    public CachedGroupSummarySnapshot? TryLoadGroupSummary(string libraryId, string kind, ulong? expectedRevision = null)
    {
        if (string.IsNullOrWhiteSpace(libraryId) || string.IsNullOrWhiteSpace(kind)) return null;
        var path = EntryPath($"groups-{kind}", libraryId);
        if (!TryReadJson(path, out var doc)) return null;
        using (doc)
        {
            try
            {
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) return null;
                if (!root.TryGetProperty("schemaVersion", out var ver) || ver.ValueKind != JsonValueKind.Number || ver.GetInt32() != SchemaVersion)
                    return null;
                var storedLib = ReadString(root, "libraryId");
                var storedKind = ReadString(root, "kind");
                var revText = ReadString(root, "catalogRevision");
                if (!string.Equals(storedLib, libraryId, StringComparison.Ordinal) ||
                    !string.Equals(storedKind, kind, StringComparison.Ordinal) ||
                    !TryParseRevision(revText, out var revision))
                    return null;
                if (expectedRevision is { } expected && revision != expected) return null;
                if (!root.TryGetProperty("groups", out var array) || array.ValueKind != JsonValueKind.Array)
                    return null;

                var groups = new List<CachedBrowseGroupItem>();
                foreach (var item in array.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object) continue;
                    var label = ReadString(item, "label");
                    if (string.IsNullOrWhiteSpace(label)) continue;
                    var key = ReadString(item, "key");
                    var count = item.TryGetProperty("trackCount", out var c) && c.ValueKind == JsonValueKind.Number && c.TryGetInt32(out var ci) ? ci : 0;
                    var duration = item.TryGetProperty("durationSeconds", out var d) && d.ValueKind == JsonValueKind.Number && d.TryGetDouble(out var dv) && double.IsFinite(dv) ? dv : 0.0;
                    groups.Add(new CachedBrowseGroupItem(
                        string.IsNullOrWhiteSpace(key) ? label : key,
                        label,
                        count,
                        duration,
                        ReadString(item, "sampleTrackId"),
                        ReadString(item, "sampleArtwork"),
                        ReadString(item, "artistsText") ?? string.Empty));
                }
                return new CachedGroupSummarySnapshot(libraryId, kind, revision, groups.AsReadOnly());
            }
            catch
            {
                TryDelete(path);
                return null;
            }
        }
    }

    public void SaveGroupSummary(string libraryId, string kind, ulong catalogRevision, IReadOnlyList<CachedBrowseGroupItem> groups)
    {
        if (string.IsNullOrWhiteSpace(libraryId) || string.IsNullOrWhiteSpace(kind)) return;
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteNumber("schemaVersion", SchemaVersion);
            writer.WriteString("libraryId", libraryId);
            writer.WriteString("kind", kind);
            writer.WriteString("catalogRevision", catalogRevision.ToString(CultureInfo.InvariantCulture));
            writer.WriteStartArray("groups");
            foreach (var group in groups)
            {
                writer.WriteStartObject();
                writer.WriteString("key", group.Key);
                writer.WriteString("label", group.Label);
                writer.WriteNumber("trackCount", group.TrackCount);
                writer.WriteNumber("durationSeconds", double.IsFinite(group.DurationSeconds) ? group.DurationSeconds : 0.0);
                if (!string.IsNullOrEmpty(group.SampleTrackId)) writer.WriteString("sampleTrackId", group.SampleTrackId);
                if (!string.IsNullOrEmpty(group.SampleArtwork)) writer.WriteString("sampleArtwork", group.SampleArtwork);
                if (!string.IsNullOrEmpty(group.SearchHint)) writer.WriteString("artistsText", group.SearchHint);
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WriteEndObject();
        }
        if (stream.Length > MaxFileBytes) return;
        WriteBytesAtomically(EntryPath($"groups-{kind}", libraryId), stream.ToArray());
    }

    public ulong? TryLoadBrowseMetadataCheckedRevision(string libraryId)
    {
        if (string.IsNullOrWhiteSpace(libraryId)) return null;
        var path = EntryPath("browse-meta-checked", libraryId);
        if (!TryReadJson(path, out var doc)) return null;
        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            if (!string.Equals(ReadString(root, "libraryId"), libraryId, StringComparison.Ordinal)) return null;
            return TryParseRevision(ReadString(root, "catalogRevision"), out var rev) ? rev : null;
        }
    }

    public void SaveBrowseMetadataCheckedRevision(string libraryId, ulong catalogRevision)
    {
        if (string.IsNullOrWhiteSpace(libraryId)) return;
        var json = JsonSerializer.Serialize(new
        {
            schemaVersion = SchemaVersion,
            libraryId,
            catalogRevision = catalogRevision.ToString(CultureInfo.InvariantCulture),
        });
        WriteAtomically(EntryPath("browse-meta-checked", libraryId), json);
    }

    public void InvalidateLibrary(string libraryId)
    {
        if (string.IsNullOrWhiteSpace(libraryId)) return;
        lock (ioGate)
        {
            TryDelete(EntryPath("album-years", libraryId));
            TryDelete(EntryPath("groups-artist", libraryId));
            TryDelete(EntryPath("groups-album", libraryId));
        }
    }

    public void ClearAll()
    {
        lock (ioGate)
        {
            try
            {
                if (!Directory.Exists(directory)) return;
                foreach (var file in Directory.EnumerateFiles(directory, "v1-*.json"))
                    TryDelete(file);
            }
            catch { }
        }
    }

    public static bool TryParseRevision(string? text, out ulong revision)
    {
        revision = 0;
        if (string.IsNullOrWhiteSpace(text) || text.Length > 20) return false;
        if (text.Length > 1 && text[0] == '0') return false;
        foreach (var ch in text)
        {
            if (ch is < '0' or > '9') return false;
        }
        return ulong.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out revision);
    }

    private string EntryPath(string scope, string libraryId)
    {
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{scope}\n{libraryId}")));
        return Path.Combine(directory, $"v{SchemaVersion}-{scope}-{hash[..24]}.json");
    }

    private bool TryReadJson(string path, out JsonDocument document)
    {
        document = null!;
        try
        {
            if (!File.Exists(path)) return false;
            var info = new FileInfo(path);
            if (info.Length is <= 2 or > MaxFileBytes) { TryDelete(path); return false; }
            var bytes = File.ReadAllBytes(path);
            document = JsonDocument.Parse(bytes);
            return true;
        }
        catch
        {
            TryDelete(path);
            return false;
        }
    }

    private void WriteAtomically(string path, string content) =>
        WriteBytesAtomically(path, Encoding.UTF8.GetBytes(content));

    private void WriteBytesAtomically(string path, byte[] bytes)
    {
        lock (ioGate)
        {
            string? staging = null;
            try
            {
                Directory.CreateDirectory(directory);
                staging = Path.Combine(directory, $".tmp-{Guid.NewGuid():N}.json");
                File.WriteAllBytes(staging, bytes);
                File.Move(staging, path, overwrite: true);
                staging = null;
            }
            catch { }
            finally
            {
                if (staging is not null) TryDelete(staging);
            }
        }
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch { }
    }

    private static string? ReadString(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;
}
