using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Dispatching;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace OFPlayer_WinUI.Services;

/// <summary>
/// Supplies the active track's album cover to Windows DWM for the taskbar hover preview
/// (<c>WM_DWMSENDICONICTHUMBNAIL</c>), falling back to the live window thumbnail when idle
/// or when a track has no artwork.
/// </summary>
internal sealed class TaskbarCoverPreview : IDisposable
{
    internal const uint WmDwmSendIconicThumbnail = 0x0323;
    internal const uint WmDwmSendIconicLivePreviewBitmap = 0x0326;
    private const int DwmwaForceIconicRepresentation = 7;
    private const int DwmwaHasIconicBitmap = 10;
    private const int MaxDecodedEdge = 384;

    private sealed record DecodedCover(byte[] BgraPixels, int Width, int Height);

    private readonly nint hwnd;
    private readonly DispatcherQueue dispatcher;
    private CancellationTokenSource? loadCancel;
    private int generation;
    private string? requestedSource;
    private DecodedCover? cover;
    private bool iconicEnabled;
    private bool disposed;

    public TaskbarCoverPreview(nint hwnd, DispatcherQueue dispatcher)
    {
        this.hwnd = hwnd;
        this.dispatcher = dispatcher;
    }

    public void SetArtwork(string? source)
    {
        if (disposed) return;
        var normalized = string.IsNullOrWhiteSpace(source) ? null
            : source.StartsWith("data:", StringComparison.OrdinalIgnoreCase) ? source
            : Path.GetFullPath(source);
        if (requestedSource == normalized) return;
        requestedSource = normalized;

        loadCancel?.Cancel();
        loadCancel?.Dispose();
        loadCancel = null;
        var current = ++generation;

        if (normalized is null)
        {
            cover = null;
            SetIconicEnabled(false);
            return;
        }

        var cancel = loadCancel = new CancellationTokenSource();
        _ = LoadCoverAsync(normalized, current, cancel.Token);
    }

    public void ReapplyIfReady()
    {
        if (disposed || cover is null) return;
        SetIconicEnabled(true, force: true);
        DwmInvalidateIconicBitmaps(hwnd);
    }

    public bool HandleThumbnailRequest(nint lParam)
    {
        if (disposed || cover is not { } current) return false;
        var maxW = (int)(((ulong)lParam >> 16) & 0xFFFF);
        var maxH = (int)((ulong)lParam & 0xFFFF);
        if (maxW <= 0 || maxH <= 0) return false;

        var (targetW, targetH) = FitSize(current.Width, current.Height, maxW, maxH);
        var bitmap = CreateResampledDib(current, targetW, targetH);
        if (bitmap == 0) return false;
        try
        {
            var hr = DwmSetIconicThumbnail(hwnd, bitmap, 0);
            PreviewLog.Write($"taskbar cover: thumbnail {targetW}x{targetH} (max {maxW}x{maxH}, hr=0x{hr:X8})");
            return hr >= 0;
        }
        finally { DeleteObject(bitmap); }
    }

    public bool HandleLivePreviewRequest()
    {
        if (disposed || cover is not { } current) return false;
        if (!GetClientRect(hwnd, out var rect)) return false;
        var clientW = rect.Right - rect.Left;
        var clientH = rect.Bottom - rect.Top;
        if (clientW <= 0 || clientH <= 0) return false;

        var cap = Math.Min(Math.Min(clientW, clientH), 420);
        var (targetW, targetH) = FitSize(current.Width, current.Height, cap, cap);
        var bitmap = CreateResampledDib(current, targetW, targetH);
        if (bitmap == 0) return false;
        try
        {
            var offset = new NativePoint((clientW - targetW) / 2, (clientH - targetH) / 2);
            var hr = DwmSetIconicLivePreviewBitmap(hwnd, bitmap, ref offset, 0);
            return hr >= 0;
        }
        finally { DeleteObject(bitmap); }
    }

    private async Task LoadCoverAsync(string source, int expectedGeneration, CancellationToken cancel)
    {
        try
        {
            var bytes = await Views.ArtworkLoader.ReadBytesAsync(source, cancel);
            if (cancel.IsCancellationRequested || disposed) return;
            var decoded = await DecodeCoverAsync(bytes, cancel);
            if (cancel.IsCancellationRequested || disposed) return;

            dispatcher.TryEnqueue(() =>
            {
                if (disposed || generation != expectedGeneration) return;
                cover = decoded;
                SetIconicEnabled(true);
                DwmInvalidateIconicBitmaps(hwnd);
                PreviewLog.Write($"taskbar cover: ready {decoded.Width}x{decoded.Height}");
            });
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
        catch (Exception error)
        {
            PreviewLog.Write($"taskbar cover decode failed: {error.GetType().Name}");
            dispatcher.TryEnqueue(() =>
            {
                if (disposed || generation != expectedGeneration) return;
                cover = null;
                SetIconicEnabled(false);
            });
        }
    }

    private static async Task<DecodedCover> DecodeCoverAsync(byte[] bytes, CancellationToken cancel)
    {
        using var stream = new InMemoryRandomAccessStream();
        await stream.WriteAsync(bytes.AsBuffer());
        cancel.ThrowIfCancellationRequested();
        stream.Seek(0);
        var decoder = await BitmapDecoder.CreateAsync(stream);
        cancel.ThrowIfCancellationRequested();

        var srcW = (int)decoder.OrientedPixelWidth;
        var srcH = (int)decoder.OrientedPixelHeight;
        var (dstW, dstH) = FitSize(srcW, srcH, MaxDecodedEdge, MaxDecodedEdge);
        var transform = new BitmapTransform
        {
            ScaledWidth = (uint)dstW,
            ScaledHeight = (uint)dstH,
            InterpolationMode = BitmapInterpolationMode.Fant,
        };
        var pixelData = await decoder.GetPixelDataAsync(
            BitmapPixelFormat.Bgra8,
            BitmapAlphaMode.Premultiplied,
            transform,
            ExifOrientationMode.RespectExifOrientation,
            ColorManagementMode.DoNotColorManage);
        cancel.ThrowIfCancellationRequested();
        return new DecodedCover(pixelData.DetachPixelData(), dstW, dstH);
    }

    private void SetIconicEnabled(bool enabled, bool force = false)
    {
        if (!force && iconicEnabled == enabled) return;
        iconicEnabled = enabled;
        var flag = enabled ? 1 : 0;
        DwmSetWindowAttribute(hwnd, DwmwaForceIconicRepresentation, ref flag, sizeof(int));
        DwmSetWindowAttribute(hwnd, DwmwaHasIconicBitmap, ref flag, sizeof(int));
    }

    private static (int Width, int Height) FitSize(int srcW, int srcH, int maxW, int maxH)
    {
        if (srcW <= 0 || srcH <= 0) return (Math.Max(1, maxW), Math.Max(1, maxH));
        var scale = Math.Min((double)maxW / srcW, (double)maxH / srcH);
        var w = Math.Clamp((int)Math.Round(srcW * scale), 1, Math.Max(1, maxW));
        var h = Math.Clamp((int)Math.Round(srcH * scale), 1, Math.Max(1, maxH));
        return (w, h);
    }

    private static nint CreateResampledDib(DecodedCover source, int targetW, int targetH)
    {
        var header = new BitmapInfoHeader
        {
            Size = (uint)Marshal.SizeOf<BitmapInfoHeader>(),
            Width = targetW,
            Height = -targetH, // top-down DIB
            Planes = 1,
            BitCount = 32,
        };
        var bitmap = CreateDIBSection(0, ref header, 0, out var bits, 0, 0);
        if (bitmap == 0 || bits == 0) return 0;

        var dst = new byte[targetW * targetH * 4];
        var src = source.BgraPixels;
        var srcW = source.Width;
        var srcH = source.Height;
        var scaleX = (double)srcW / targetW;
        var scaleY = (double)srcH / targetH;

        for (var y = 0; y < targetH; y++)
        {
            var sy = (y + 0.5) * scaleY - 0.5;
            var y0 = Math.Clamp((int)Math.Floor(sy), 0, srcH - 1);
            var y1 = Math.Min(y0 + 1, srcH - 1);
            var fy = Math.Clamp(sy - y0, 0.0, 1.0);
            var invFy = 1.0 - fy;
            var row0 = y0 * srcW * 4;
            var row1 = y1 * srcW * 4;
            var dstRow = y * targetW * 4;

            for (var x = 0; x < targetW; x++)
            {
                var sx = (x + 0.5) * scaleX - 0.5;
                var x0 = Math.Clamp((int)Math.Floor(sx), 0, srcW - 1);
                var x1 = Math.Min(x0 + 1, srcW - 1);
                var fx = Math.Clamp(sx - x0, 0.0, 1.0);
                var invFx = 1.0 - fx;

                var w00 = invFx * invFy;
                var w10 = fx * invFy;
                var w01 = invFx * fy;
                var w11 = fx * fy;

                var i00 = row0 + x0 * 4;
                var i10 = row0 + x1 * 4;
                var i01 = row1 + x0 * 4;
                var i11 = row1 + x1 * 4;
                var o = dstRow + x * 4;

                dst[o] = (byte)(src[i00] * w00 + src[i10] * w10 + src[i01] * w01 + src[i11] * w11);
                dst[o + 1] = (byte)(src[i00 + 1] * w00 + src[i10 + 1] * w10 + src[i01 + 1] * w01 + src[i11 + 1] * w11);
                dst[o + 2] = (byte)(src[i00 + 2] * w00 + src[i10 + 2] * w10 + src[i01 + 2] * w01 + src[i11 + 2] * w11);
                dst[o + 3] = 255;
            }
        }

        Marshal.Copy(dst, 0, bits, dst.Length);
        return bitmap;
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        loadCancel?.Cancel();
        loadCancel?.Dispose();
        loadCancel = null;
        cover = null;
        if (iconicEnabled) SetIconicEnabled(false, force: true);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfoHeader
    {
        public uint Size;
        public int Width, Height;
        public ushort Planes, BitCount;
        public uint Compression, ImageSize;
        public int XPelsPerMeter, YPelsPerMeter;
        public uint ColorsUsed, ColorsImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct NativePoint(int x, int y) { public readonly int X = x, Y = y; }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint hwnd, int attribute, ref int value, int size);
    [DllImport("dwmapi.dll")]
    private static extern int DwmSetIconicThumbnail(nint hwnd, nint bitmap, uint flags);
    [DllImport("dwmapi.dll")]
    private static extern int DwmSetIconicLivePreviewBitmap(nint hwnd, nint bitmap, ref NativePoint offset, uint flags);
    [DllImport("dwmapi.dll")]
    private static extern int DwmInvalidateIconicBitmaps(nint hwnd);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetClientRect(nint hwnd, out NativeRect rect);
    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern nint CreateDIBSection(nint dc, ref BitmapInfoHeader info, uint usage, out nint bits, nint section, uint offset);
    [DllImport("gdi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(nint handle);
}
