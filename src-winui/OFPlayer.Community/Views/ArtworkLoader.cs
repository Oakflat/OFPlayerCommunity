using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using OFPlayer.WinUI.Core.Catalog;
using OFPlayer_WinUI.Services;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Graphics.Imaging;

namespace OFPlayer_WinUI.Views;

/// <summary>D1: shared artwork loader (data URI or local file) used by the shell views.</summary>
internal static class ArtworkLoader
{
    private sealed class RequestState
    {
        public string? Key;
        public int Revision;
        public Task Pending = Task.CompletedTask;
        public CancellationTokenSource? Cancellation;
    }

    private sealed class CachedBitmap
    {
        public required BitmapImage Bitmap { get; init; }
        public required LinkedListNode<(string, int, long)> Node { get; init; }
        public required long EstimatedBytes { get; init; }
    }

    private const int MaxArtworkBytes = 32 * 1024 * 1024;
    private const int MaxCachedBitmaps = 512;
    private const long MaxCachedPixelBytes = 96L * 1024 * 1024;
    private const int MaxDiskThumbnailWidth = 384;
    private const int DiskThumbnailMinSourceBytes = 64 * 1024;
    private static readonly SemaphoreSlim Preparations = new(8);
    private static readonly SemaphoreSlim ThumbnailWriters = new(2);
    private static readonly Lazy<CardThumbnailDiskCache?> DiskThumbnails = new(() =>
    {
        try
        {
            var root = ApplicationDataPaths.Root;
            return string.IsNullOrWhiteSpace(root) ? null : new CardThumbnailDiskCache(root);
        }
        catch { return null; }
    });
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Image, RequestState> Requests = new();

    // UI-thread-only byte-budgeted LRU decoded thumbnail cache + last validated file stamps.
    // Returning to a virtualized card assigns its bitmap synchronously with zero monogram flash.
    private static readonly Dictionary<(string, int, long), CachedBitmap> Bitmaps = new();
    private static readonly LinkedList<(string, int, long)> BitmapLru = new();
    private static readonly Dictionary<string, long> LastKnownStamps = new(StringComparer.OrdinalIgnoreCase);
    private static double lastRasterizationScale = 1.0;
    private static long cachedPixelBytes;

    internal static void TrimCache()
    {
        Bitmaps.Clear();
        BitmapLru.Clear();
        LastKnownStamps.Clear();
        cachedPixelBytes = 0;
    }

    private static bool TryGetCachedBitmap(string key, int width, out BitmapImage bitmap)
    {
        if (key.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            return TryGetLru((key, width, 0), out bitmap);
        if (LastKnownStamps.TryGetValue(key, out var stamp))
            return TryGetLru((key, width, stamp), out bitmap);
        bitmap = null!;
        return false;
    }

    private static bool TryGetLru((string, int, long) key, out BitmapImage bitmap)
    {
        if (Bitmaps.TryGetValue(key, out var entry))
        {
            if (entry.Node.Previous is not null)
            {
                BitmapLru.Remove(entry.Node);
                BitmapLru.AddFirst(entry.Node);
            }
            bitmap = entry.Bitmap;
            return true;
        }
        bitmap = null!;
        return false;
    }

    private static void Remember((string, int, long) key, BitmapImage bitmap, int fallbackWidth)
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("ArtworkLoader.Remember");
        if (Bitmaps.ContainsKey(key)) return;

        var pw = bitmap.PixelWidth > 0 ? bitmap.PixelWidth : fallbackWidth;
        var ph = bitmap.PixelHeight > 0 ? bitmap.PixelHeight : fallbackWidth;
        var bytes = Math.Max(64L * 1024L, (long)pw * ph * 4L);
        if (bytes > MaxCachedPixelBytes / 2) return;

        while (BitmapLru.Count >= MaxCachedBitmaps || (cachedPixelBytes + bytes > MaxCachedPixelBytes && BitmapLru.Count > 0))
        {
            var oldest = BitmapLru.Last!.Value;
            BitmapLru.RemoveLast();
            if (Bitmaps.Remove(oldest, out var evicted))
                cachedPixelBytes = Math.Max(0, cachedPixelBytes - evicted.EstimatedBytes);
        }

        var node = BitmapLru.AddFirst(key);
        Bitmaps[key] = new CachedBitmap { Bitmap = bitmap, Node = node, EstimatedBytes = bytes };
        cachedPixelBytes += bytes;
    }

    /// <summary>Assigns an already-decoded bitmap synchronously with zero allocations or blanking.</summary>
    public static bool TryApplyCached(Image target, string? artwork)
    {
        var key = string.IsNullOrWhiteSpace(artwork) ? null : artwork;
        if (key is null) return false;
        var state = Requests.GetOrCreateValue(target);
        if (state.Key == key && target.Source is not null)
        {
            if (target.XamlRoot is not null) Motion.ResetOpacity(target);
            return true;
        }
        if (!TryGetCachedBitmap(key, DecodeWidth(target), out var cached)) return false;
        state.Cancellation?.Cancel();
        state.Cancellation?.Dispose();
        state.Cancellation = null;
        state.Key = key;
        state.Revision++;
        if (target.XamlRoot is not null) Motion.ResetOpacity(target);
        target.Source = cached;
        state.Pending = Task.CompletedTask;
        return true;
    }

    // Called on the UI thread. Progress ticks reuse the existing source, and
    // recycled rows cannot receive the result of an earlier artwork request.
    public static Task ApplyAsync(Image target, string? artwork)
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("ArtworkLoader.ApplyAsync");
        var state = Requests.GetOrCreateValue(target);
        var key = string.IsNullOrWhiteSpace(artwork) ? null : artwork;
        // Only short-circuit when the bitmap is already displayed or a load is actively running;
        // never stay stuck on a null Source (monogram fallback) if an earlier attempt failed/aborted.
        if (state.Key == key && (key is null || target.Source is not null || !state.Pending.IsCompleted))
            return state.Pending;
        state.Cancellation?.Cancel();
        state.Cancellation?.Dispose();
        state.Key = key;
        var revision = ++state.Revision;
        if (key is null)
        {
            state.Cancellation = null;
            target.Source = null;
            return state.Pending = Task.CompletedTask;
        }
        if (TryGetCachedBitmap(key, DecodeWidth(target), out var cached))
        {
            state.Cancellation = null;
            if (target.XamlRoot is not null) Motion.ResetOpacity(target);
            target.Source = cached;
            return state.Pending = Task.CompletedTask;
        }
        state.Cancellation = new CancellationTokenSource();
        target.Source = null;
        state.Pending = LoadAsync(target, key, state, revision, state.Cancellation.Token);
        return state.Pending;
    }

    private static async Task LoadAsync(Image target, string? artwork, RequestState state, int revision, CancellationToken cancellation)
    {
        using var __perf = OFPlayer.WinUI.Core.Diagnostics.PerformanceTrace.Begin("ArtworkLoader.LoadAsync");
        try
        {
            if (string.IsNullOrWhiteSpace(artwork))
            {
                target.Source = null;
                return;
            }

            var width = DecodeWidth(target);
            var isData = artwork.StartsWith("data:", StringComparison.OrdinalIgnoreCase);
            long stamp = 0;
            if (!isData)
            {
                var fileStamp = await Task.Run(() => TryGetFileStamp(artwork), cancellation);
                if (fileStamp is null)
                {
                    LastKnownStamps.Remove(artwork);
                    if (state.Revision == revision)
                    {
                        state.Key = null;
                        target.Source = null;
                    }
                    return;
                }
                stamp = fileStamp.Value;
                LastKnownStamps[artwork] = stamp;
            }
            if (cancellation.IsCancellationRequested || state.Revision != revision) return;
            var cacheKey = (artwork, width, stamp);
            if (TryGetLru(cacheKey, out var cached))
            {
                if (state.Revision != revision) return;
                if (target.XamlRoot is not null) Motion.ResetOpacity(target);
                target.Source = cached;
                return;
            }

            await Preparations.WaitAsync(cancellation);
            try
            {
                var useDiskThumb = !isData && width <= MaxDiskThumbnailWidth && IsImmutable(artwork);
                var diskCache = useDiskThumb ? DiskThumbnails.Value : null;
                var diskKey = diskCache?.KeyFor(artwork, width, stamp);
                byte[]? cachedThumb = null;
                if (diskCache is not null && diskKey is not null)
                    cachedThumb = await Task.Run(() => diskCache.TryRead(diskKey), cancellation);

                BitmapImage? bitmap = null;
                if (cachedThumb is not null)
                {
                    try { bitmap = await DecodeBitmapAsync(cachedThumb, width, cancellation); }
                    catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { throw; }
                    catch
                    {
                        if (diskCache is not null && diskKey is not null)
                            _ = Task.Run(() => diskCache.Remove(diskKey));
                    }
                }
                if (cancellation.IsCancellationRequested || state.Revision != revision) return;

                if (bitmap is null)
                {
                    var bytes = isData
                        ? await Task.Run(() => DecodeDataUri(artwork, cancellation), cancellation)
                        : await ReadFileAsync(artwork, cancellation);
                    if (cancellation.IsCancellationRequested || state.Revision != revision) return;
                    if (diskCache is not null && diskKey is not null && bytes.Length >= DiskThumbnailMinSourceBytes)
                        QueueDiskThumbnailEncode(diskCache, diskKey, bytes, width);
                    bitmap = await DecodeBitmapAsync(bytes, width, cancellation);
                }
                if (cancellation.IsCancellationRequested || state.Revision != revision) return;
                Remember(cacheKey, bitmap, width);
                // Card/row thumbnails and disk-cache hits appear crisply without an opacity-0 white flash.
                if (target.XamlRoot is not null)
                {
                    if (cachedThumb is not null || width <= MaxDiskThumbnailWidth) Motion.ResetOpacity(target);
                    else Motion.FadeIn(target, 120);
                }
                target.Source = bitmap;
            }
            finally { Preparations.Release(); }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            if (state.Revision == revision && target.Source is null) state.Key = null;
        }
        catch (Exception error)
        {
            OFPlayer_WinUI.Services.PreviewLog.Write(
                $"artwork load failed: {error.GetType().Name}: {error.Message}");
            if (state.Revision == revision)
            {
                state.Key = null;
                target.Source = null;
            }
        }
    }

    /// <summary>The encoded bytes behind an artwork reference (data URI or local file), within the same size limit.</summary>
    internal static async Task<byte[]> ReadBytesAsync(string artwork, CancellationToken cancellation) =>
        artwork.StartsWith("data:", StringComparison.OrdinalIgnoreCase)
            ? await Task.Run(() => DecodeDataUri(artwork, cancellation), cancellation)
            : await ReadFileAsync(artwork, cancellation);

    private static byte[] DecodeDataUri(string uri, CancellationToken cancellation)
    {
        var comma = uri.IndexOf(',');
        if (comma < 0 || !uri[..comma].Contains(";base64", StringComparison.OrdinalIgnoreCase))
            throw new FormatException("Artwork data URI must be base64 encoded");
        var encoded = uri.AsSpan(comma + 1);
        var upperBound = ((long)encoded.Length + 3) / 4 * 3;
        if (upperBound > MaxArtworkBytes) throw new InvalidDataException("Artwork exceeds the size limit");
        cancellation.ThrowIfCancellationRequested();
        var bytes = new byte[(int)upperBound];
        if (!Convert.TryFromBase64Chars(encoded, bytes, out var written))
            throw new FormatException("Invalid artwork base64");
        if (written != bytes.Length) Array.Resize(ref bytes, written);
        return bytes;
    }

    private static async Task<byte[]> ReadFileAsync(string path, CancellationToken cancellation)
    {
        return await Task.Run(async () =>
        {
            await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite,
                bufferSize: 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            var length = file.Length;
            if (length < 0 || length > MaxArtworkBytes) throw new InvalidDataException("Artwork exceeds the size limit");
            var bytes = new byte[(int)length];
            await file.ReadExactlyAsync(bytes, cancellation);
            return bytes;
        }, cancellation);
    }

    private static async Task<BitmapImage> DecodeBitmapAsync(byte[] bytes, int width, CancellationToken cancellation)
    {
        using var stream = new Windows.Storage.Streams.InMemoryRandomAccessStream();
        await stream.WriteAsync(bytes.AsBuffer());
        cancellation.ThrowIfCancellationRequested();
        stream.Seek(0);
        var bitmap = new BitmapImage { DecodePixelWidth = width };
        await bitmap.SetSourceAsync(stream);
        return bitmap;
    }

    private static long? TryGetFileStamp(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists) return null;
            // Deterministic across restarts (unlike HashCode.Combine's per-process seed).
            return unchecked(info.LastWriteTimeUtc.Ticks ^ (info.Length * 1_099_511_628_211L));
        }
        catch { return null; }
    }

    private static void QueueDiskThumbnailEncode(CardThumbnailDiskCache cache, string key, byte[] sourceBytes, int targetWidth)
    {
        if (!ThumbnailWriters.Wait(0)) return;
        _ = Task.Run(async () =>
        {
            try
            {
                using var input = new Windows.Storage.Streams.InMemoryRandomAccessStream();
                await input.WriteAsync(sourceBytes.AsBuffer());
                input.Seek(0);
                var decoder = await BitmapDecoder.CreateAsync(input);
                var srcW = decoder.PixelWidth;
                var srcH = decoder.PixelHeight;
                if (srcW == 0 || srcH == 0) return;
                var scale = Math.Min(1.0, (double)targetWidth / Math.Max(srcW, srcH));
                var scaledW = Math.Max(1u, (uint)Math.Round(srcW * scale));
                var scaledH = Math.Max(1u, (uint)Math.Round(srcH * scale));
                var swapsAxes = decoder.OrientedPixelWidth == srcH && decoder.OrientedPixelHeight == srcW && srcW != srcH;
                var outW = swapsAxes ? scaledH : scaledW;
                var outH = swapsAxes ? scaledW : scaledH;
                var transform = new BitmapTransform
                {
                    ScaledWidth = scaledW,
                    ScaledHeight = scaledH,
                    InterpolationMode = BitmapInterpolationMode.Fant,
                };
                var pixelData = await decoder.GetPixelDataAsync(
                    BitmapPixelFormat.Bgra8,
                    BitmapAlphaMode.Premultiplied,
                    transform,
                    ExifOrientationMode.RespectExifOrientation,
                    ColorManagementMode.DoNotColorManage);
                var pixels = pixelData.DetachPixelData();
                if ((long)outW * outH * 4 != pixels.Length) return;
                var preserveAlpha = HasTransparency(pixels);
                using var output = new Windows.Storage.Streams.InMemoryRandomAccessStream();
                var encoder = preserveAlpha
                    ? await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, output)
                    : await BitmapEncoder.CreateAsync(BitmapEncoder.JpegEncoderId, output,
                        new BitmapPropertySet { ["ImageQuality"] = new BitmapTypedValue(0.90f, Windows.Foundation.PropertyType.Single) });
                encoder.SetPixelData(BitmapPixelFormat.Bgra8, preserveAlpha ? BitmapAlphaMode.Premultiplied : BitmapAlphaMode.Ignore,
                    outW, outH, 96, 96, pixels);
                await encoder.FlushAsync();
                var encoded = new byte[output.Size];
                output.Seek(0);
                await output.ReadAsync(encoded.AsBuffer(), (uint)encoded.Length, Windows.Storage.Streams.InputStreamOptions.None);
                cache.Save(key, encoded);
            }
            catch { }
            finally { ThumbnailWriters.Release(); }
        });
    }

    private static bool HasTransparency(byte[] bgraPixels)
    {
        for (var i = 3; i < bgraPixels.Length; i += 4)
        {
            if (bgraPixels[i] < 255) return true;
        }
        return false;
    }

    private static bool IsImmutable(string artwork) => artwork.StartsWith("data:", StringComparison.OrdinalIgnoreCase) ||
        artwork.Replace('\\', '/').Split('/').Any(part => part is "track-artwork" or "artwork" or "cloud-thumbnails" or "scraper-artwork" or "peer-artwork");

    private static int DecodeWidth(Image target)
    {
        if (target.XamlRoot is { } root && root.RasterizationScale > 0)
            lastRasterizationScale = root.RasterizationScale;
        var scale = target.XamlRoot?.RasterizationScale ?? lastRasterizationScale;
        var logical = !double.IsNaN(target.Width) && target.Width > 0 ? target.Width : target.ActualWidth;
        return (int)Math.Clamp(Math.Ceiling(Math.Max(logical, 64) * scale), 128, 1024);
    }
}
