using System.Security.Cryptography;
using System.Text;

namespace OFPlayer.WinUI.Core.Catalog;

/// <summary>
/// Bounded persistent disk LRU cache for pre-scaled UI card thumbnails (album covers
/// and artist avatars). Avoids re-reading and software-decoding multi-MB original cover
/// images on every cold restart or scroll eviction, with no short wall-clock expiry.
/// </summary>
public sealed class CardThumbnailDiskCache
{
    private const string Prefix = "card-v1-";
    private const int MaxEntryBytes = 2 * 1024 * 1024;
    private readonly string directory;
    private readonly long maxBytes;
    private readonly int maxFiles;
    private readonly object gate = new();
    private int writesSincePrune = 64; // Trigger one bounded budget check on first write after launch.

    public CardThumbnailDiskCache(string dataRoot, long maxBytes = 128L << 20, int maxFiles = 4096)
    {
        if (string.IsNullOrWhiteSpace(dataRoot) || !Path.IsPathFullyQualified(dataRoot))
            throw new ArgumentException("Card thumbnail cache requires a qualified data root.", nameof(dataRoot));
        if (maxBytes < 1 || maxFiles < 1) throw new ArgumentOutOfRangeException(nameof(maxBytes));
        directory = Path.Combine(Path.GetFullPath(dataRoot), "cache", "ui-thumbnails");
        this.maxBytes = maxBytes;
        this.maxFiles = maxFiles;
    }

    public string CacheDirectory => directory;

    public string KeyFor(string sourceIdentity, int decodeWidth, long stamp)
    {
        var input = $"{sourceIdentity}\n{decodeWidth}\n{stamp}";
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(input)))[..32];
    }

    public byte[]? TryRead(string key)
    {
        if (!IsValidKey(key)) return null;
        var path = EntryPath(key);
        try
        {
            if (!File.Exists(path)) return null;
            var info = new FileInfo(path);
            if (info.Length is < 16 or > MaxEntryBytes)
            {
                TryDelete(path);
                return null;
            }
            var bytes = ReadAllBytesShared(path);
            if (bytes is null || !LooksLikeImage(bytes))
            {
                TryDelete(path);
                return null;
            }
            // Refresh access time lazily (at most once per hour) to avoid write amplification on every hit.
            if (DateTime.UtcNow - info.LastWriteTimeUtc > TimeSpan.FromHours(1))
            {
                try { File.SetLastWriteTimeUtc(path, DateTime.UtcNow); }
                catch { }
            }
            return bytes;
        }
        catch
        {
            return null;
        }
    }

    public void Save(string key, byte[] bytes)
    {
        if (!IsValidKey(key) || bytes.Length is < 16 or > MaxEntryBytes || !LooksLikeImage(bytes)) return;
        var path = EntryPath(key);
        var shouldPrune = false;
        lock (gate)
        {
            string? staging = null;
            try
            {
                Directory.CreateDirectory(directory);
                if (File.Exists(path)) return;
                staging = Path.Combine(directory, $".tmp-{Guid.NewGuid():N}.img");
                File.WriteAllBytes(staging, bytes);
                File.Move(staging, path, overwrite: true);
                staging = null;
                if (++writesSincePrune >= 64)
                {
                    writesSincePrune = 0;
                    shouldPrune = true;
                }
            }
            catch { }
            finally
            {
                if (staging is not null) TryDelete(staging);
            }
        }
        if (shouldPrune) PruneIfNeeded();
    }

    public void PruneIfNeeded()
    {
        lock (gate)
        {
            try
            {
                if (!Directory.Exists(directory)) return;
                var files = new List<(string Path, long Length, DateTime LastWriteUtc)>();
                long totalBytes = 0;
                foreach (var path in Directory.EnumerateFiles(directory, Prefix + "*.img"))
                {
                    try
                    {
                        var info = new FileInfo(path);
                        files.Add((path, info.Length, info.LastWriteTimeUtc));
                        totalBytes += info.Length;
                    }
                    catch { }
                }

                if (files.Count <= maxFiles && totalBytes <= maxBytes) return;
                files.Sort((a, b) => a.LastWriteUtc.CompareTo(b.LastWriteUtc));
                var remainingCount = files.Count;
                foreach (var entry in files)
                {
                    if (remainingCount <= maxFiles && totalBytes <= maxBytes) break;
                    if (TryDelete(entry.Path))
                    {
                        remainingCount--;
                        totalBytes = Math.Max(0, totalBytes - entry.Length);
                    }
                }
            }
            catch { }
        }
    }

    public void Remove(string key)
    {
        if (!IsValidKey(key)) return;
        lock (gate) { TryDelete(EntryPath(key)); }
    }

    public void Clear()
    {
        lock (gate)
        {
            try
            {
                if (!Directory.Exists(directory)) return;
                foreach (var path in Directory.EnumerateFiles(directory, Prefix + "*.img"))
                    TryDelete(path);
            }
            catch { }
        }
    }

    private string EntryPath(string key) => Path.Combine(directory, $"{Prefix}{key}.img");

    private static bool IsValidKey(string key)
    {
        if (string.IsNullOrEmpty(key) || key.Length > 64) return false;
        foreach (var ch in key)
        {
            if (ch is not ((>= '0' and <= '9') or (>= 'a' and <= 'f'))) return false;
        }
        return true;
    }

    private static bool LooksLikeImage(byte[] bytes) =>
        // JPEG (FF D8 FF), PNG (89 50 4E 47), or WEBP (RIFF....WEBP)
        bytes.Length >= 12 && (
            (bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF) ||
            (bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47) ||
            (bytes[0] == 'R' && bytes[1] == 'I' && bytes[2] == 'F' && bytes[3] == 'F' &&
             bytes[8] == 'W' && bytes[9] == 'E' && bytes[10] == 'B' && bytes[11] == 'P'));

    private static byte[]? ReadAllBytesShared(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.Read | FileShare.Delete, bufferSize: 32 * 1024, FileOptions.SequentialScan);
        var length = stream.Length;
        if (length is < 16 or > MaxEntryBytes) return null;
        var bytes = new byte[(int)length];
        stream.ReadExactly(bytes);
        return bytes;
    }

    private static bool TryDelete(string path)
    {
        try
        {
            if (!File.Exists(path)) return true;
            File.Delete(path);
            return !File.Exists(path);
        }
        catch { return false; }
    }
}
