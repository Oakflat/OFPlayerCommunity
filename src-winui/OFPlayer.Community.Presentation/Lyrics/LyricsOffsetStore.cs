using System.Text.Json;

namespace OFPlayer.WinUI.Core.Lyrics;

/// <summary>Per-installation lyric offsets, saved in least-to-most recently used order.</summary>
public sealed class LyricsOffsetStore
{
    public const int MaximumOffsetMs = 60_000;
    public const int Capacity = 2_000;
    private readonly string path;
    private readonly object gate = new();
    private Dictionary<string, int>? offsets;
    private readonly LinkedList<string> recent = new();

    public LyricsOffsetStore(string path) => this.path = Path.GetFullPath(path);

    public static int Clamp(long offsetMs) => (int)Math.Clamp(offsetMs, -MaximumOffsetMs, MaximumOffsetMs);

    public int GetOffset(string trackId)
    {
        lock (gate)
        {
            if (!Load().TryGetValue(trackId, out var value)) return 0;
            recent.Remove(trackId);
            recent.AddLast(trackId);
            return value;
        }
    }

    public void SetOffset(string trackId, int offsetMs)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(trackId);
        lock (gate)
        {
            var values = Load();
            if (offsetMs == 0 && !values.ContainsKey(trackId)) return;
            var updated = recent.Where(id => id != trackId).ToDictionary(id => id, id => values[id], StringComparer.Ordinal);
            if (offsetMs != 0)
            {
                if (updated.Count == Capacity)
                    updated = updated.Skip(1).ToDictionary(StringComparer.Ordinal);
                updated.Add(trackId, Clamp(offsetMs));
            }
            Save(updated);
            offsets = updated;
            recent.Clear();
            foreach (var id in updated.Keys) recent.AddLast(id);
        }
    }

    private Dictionary<string, int> Load()
    {
        if (offsets is not null) return offsets;
        var values = new Dictionary<string, int>(StringComparer.Ordinal);
        try
        {
            using var input = File.OpenRead(path);
            using var document = JsonDocument.Parse(input);
            if (document.RootElement.ValueKind == JsonValueKind.Object)
            {
                foreach (var entry in document.RootElement.EnumerateObject())
                {
                    if (string.IsNullOrWhiteSpace(entry.Name) || entry.Value.ValueKind != JsonValueKind.Number ||
                        !entry.Value.TryGetInt64(out var offset) || offset == 0) continue;
                    if (values.ContainsKey(entry.Name)) recent.Remove(entry.Name);
                    values[entry.Name] = Clamp(offset);
                    recent.AddLast(entry.Name);
                    if (values.Count <= Capacity) continue;
                    values.Remove(recent.First!.Value);
                    recent.RemoveFirst();
                }
            }
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
        catch (JsonException) { }
        return offsets = values;
    }

    private void Save(Dictionary<string, int> values)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write))
            {
                JsonSerializer.Serialize(output, values);
                output.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }
}
