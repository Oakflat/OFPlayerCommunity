using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml.Media.Imaging;
using OFPlayer.WinUI.Core.Playback;
using OFPlayer_WinUI.Services;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace OFPlayer_WinUI.Views.Capsule;

/// <summary>
/// Loads capsule disc artwork into a WinUI BitmapImage and extracts the 24x24 dominant
/// vivid cover color via WIC without touching WebView2 or a browser canvas.
/// </summary>
internal sealed class CapsuleArtworkHelper
{
    private const int MaxAccentCacheEntries = 32;
    private const int DiscDecodePixels = 96;
    private const uint AccentSampleSize = 24;

    private readonly Dictionary<string, CapsuleRgb?> accentCache = new(StringComparer.Ordinal);
    private string currentSource = string.Empty;
    private int loadRevision;
    private int accentRevision;
    private CancellationTokenSource? loadCts;

    public BitmapImage? CurrentBitmap { get; private set; }
    public CapsuleRgb? CurrentAccent { get; private set; }

    public event Action<BitmapImage?>? BitmapChanged;
    public event Action<CapsuleRgb?>? AccentChanged;

    public void UpdateArtwork(string? source, bool needsAccent)
    {
        var normalized = string.IsNullOrWhiteSpace(source) ? string.Empty : source.Trim();
        if (string.Equals(normalized, currentSource, StringComparison.Ordinal))
        {
            UpdateAccentNeed(needsAccent);
            return;
        }

        currentSource = normalized;
        loadCts?.Cancel();
        loadCts?.Dispose();
        loadCts = null;
        var revision = ++loadRevision;
        var accRev = ++accentRevision;

        if (normalized.Length == 0)
        {
            CurrentBitmap = null;
            CurrentAccent = null;
            BitmapChanged?.Invoke(null);
            AccentChanged?.Invoke(null);
            return;
        }

        var hasCachedAccent = accentCache.TryGetValue(normalized, out var cachedAccent);
        if (!needsAccent)
        {
            CurrentAccent = null;
            AccentChanged?.Invoke(null);
        }
        else if (hasCachedAccent)
        {
            CurrentAccent = cachedAccent;
            AccentChanged?.Invoke(cachedAccent);
        }

        var cts = loadCts = new CancellationTokenSource();
        _ = LoadAsync(normalized, needsAccent && !hasCachedAccent, revision, accRev, cts.Token);
    }

    public void UpdateAccentNeed(bool needsAccent)
    {
        var accRev = ++accentRevision;
        if (!needsAccent || currentSource.Length == 0)
        {
            if (CurrentAccent is not null)
            {
                CurrentAccent = null;
                AccentChanged?.Invoke(null);
            }
            return;
        }

        if (accentCache.TryGetValue(currentSource, out var cached))
        {
            if (CurrentAccent != cached)
            {
                CurrentAccent = cached;
                AccentChanged?.Invoke(cached);
            }
            return;
        }

        var source = currentSource;
        var cts = loadCts ??= new CancellationTokenSource();
        _ = ExtractAccentOnlyAsync(source, accRev, cts.Token);
    }

    public void Dispose()
    {
        loadRevision++;
        accentRevision++;
        loadCts?.Cancel();
        loadCts?.Dispose();
        loadCts = null;
        CurrentBitmap = null;
        CurrentAccent = null;
    }

    private async Task LoadAsync(string source, bool computeAccent, int revision, int accRev, CancellationToken ct)
    {
        try
        {
            var bytes = await ArtworkLoader.ReadBytesAsync(source, ct);
            if (ct.IsCancellationRequested || revision != loadRevision) return;

            using var stream = new InMemoryRandomAccessStream();
            await stream.WriteAsync(bytes.AsBuffer()).AsTask(ct);
            if (ct.IsCancellationRequested || revision != loadRevision) return;

            stream.Seek(0);
            var bitmap = new BitmapImage { DecodePixelWidth = DiscDecodePixels };
            await bitmap.SetSourceAsync(stream).AsTask(ct);
            if (ct.IsCancellationRequested || revision != loadRevision) return;

            CurrentBitmap = bitmap;
            BitmapChanged?.Invoke(bitmap);

            if (computeAccent && accRev == accentRevision)
            {
                var accent = await DecodeDominantAccentAsync(bytes, ct);
                if (ct.IsCancellationRequested || revision != loadRevision) return;
                RememberAccent(source, accent);
                if (accRev == accentRevision)
                {
                    CurrentAccent = accent;
                    AccentChanged?.Invoke(accent);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception error)
        {
            PreviewLog.Write($"capsule native artwork load failed: {error.GetType().Name}: {error.Message}");
            if (revision == loadRevision)
            {
                CurrentBitmap = null;
                BitmapChanged?.Invoke(null);
                if (accRev == accentRevision && CurrentAccent is not null)
                {
                    CurrentAccent = null;
                    AccentChanged?.Invoke(null);
                }
            }
        }
    }

    private async Task ExtractAccentOnlyAsync(string source, int accRev, CancellationToken ct)
    {
        try
        {
            var bytes = await ArtworkLoader.ReadBytesAsync(source, ct);
            if (ct.IsCancellationRequested || accRev != accentRevision) return;
            var accent = await DecodeDominantAccentAsync(bytes, ct);
            if (ct.IsCancellationRequested || accRev != accentRevision) return;
            RememberAccent(source, accent);
            CurrentAccent = accent;
            AccentChanged?.Invoke(accent);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception error)
        {
            PreviewLog.Write($"capsule native artwork accent failed: {error.GetType().Name}: {error.Message}");
            if (accRev == accentRevision)
            {
                CurrentAccent = null;
                AccentChanged?.Invoke(null);
            }
        }
    }

    private static Task<CapsuleRgb?> DecodeDominantAccentAsync(byte[] bytes, CancellationToken ct) =>
        Task.Run(async () =>
        {
            ct.ThrowIfCancellationRequested();
            using var stream = new InMemoryRandomAccessStream();
            await stream.WriteAsync(bytes.AsBuffer()).AsTask(ct);
            stream.Seek(0);
            var decoder = await BitmapDecoder.CreateAsync(stream).AsTask(ct);
            var transform = new BitmapTransform
            {
                ScaledWidth = AccentSampleSize,
                ScaledHeight = AccentSampleSize,
                InterpolationMode = BitmapInterpolationMode.Linear,
            };
            var data = await decoder.GetPixelDataAsync(
                BitmapPixelFormat.Bgra8,
                BitmapAlphaMode.Straight,
                transform,
                ExifOrientationMode.IgnoreExifOrientation,
                ColorManagementMode.DoNotColorManage).AsTask(ct);
            return CapsuleTheme.PickArtworkAccentBgra(data.DetachPixelData());
        }, ct);

    private void RememberAccent(string source, CapsuleRgb? accent)
    {
        if (accentCache.Count >= MaxAccentCacheEntries) accentCache.Clear();
        accentCache[source] = accent;
    }
}
