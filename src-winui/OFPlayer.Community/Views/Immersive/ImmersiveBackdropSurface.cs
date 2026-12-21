using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using OFPlayer.WinUI.Core.Immersive;
using OFPlayer_WinUI.Services;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using WinRT;
using static OFPlayer_WinUI.Views.Immersive.D3D11Interop;

namespace OFPlayer_WinUI.Views.Immersive;

/// <summary>
/// Pure GPU Direct3D 11 + <see cref="SwapChainPanel"/> flowing mesh backdrop running on a
/// dedicated background render thread completely decoupled from the WinUI UI thread.
/// Zero <see cref="CompositionTarget.Rendering"/> hooks, zero UI-thread D3D stalls, and
/// 0% CPU/GPU usage when hidden or paused-settled.
/// </summary>
internal sealed class ImmersiveBackdropSurface : Grid, IDisposable
{
    private readonly SwapChainPanel swapChainPanel = new() { IsHitTestVisible = false };
    private readonly Image fallbackImage = new() { Stretch = Stretch.UniformToFill, IsHitTestVisible = false, Visibility = Visibility.Collapsed };
    private readonly ImmersiveBackdropD3D d3d = new();
    private readonly Dictionary<string, byte[]> fieldCache = new(StringComparer.Ordinal);
    private readonly Queue<string> fieldCacheOrder = new();
    private readonly byte[] emptyField = ImmersiveBackdropField.EmptyField();

    private readonly object renderLock = new();
    private readonly ManualResetEventSlim wakeEvent = new(false);
    private readonly DispatcherQueue dispatcher;
    private Thread? renderThread;
    private nint panelNative;

    // Cross-thread state guarded by renderLock:
    private bool presentationVisible, playing, motionEnabled = true, useFallback, disposed, stopRenderThread;
    private int targetPxW, targetPxH;
    private double targetDipW, targetDipH;
    private bool renderDirty = true;
    private int bindGeneration;
    private byte[]? fromField, toField;
    private long fromVersion, toVersion, versionCounter;
    private double fadeStartMs = -1;
    private bool hasActiveFade;

    // UI-thread state:
    private string? activeArtworkSource;
    private int artworkToken;
    private CancellationTokenSource? artworkCts;
    private WriteableBitmap? fallbackBitmap;
    private long fallbackShownVersion = -1;

    public ImmersiveBackdropSurface()
    {
        dispatcher = DispatcherQueue;
        Background = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 11, 11, 15));
        IsHitTestVisible = false;
        Children.Add(swapChainPanel);
        Children.Add(fallbackImage);

        swapChainPanel.SizeChanged += (_, _) => UpdateSurfaceSize();
        swapChainPanel.CompositionScaleChanged += (_, _) => UpdateSurfaceSize();
        SizeChanged += (_, _) => UpdateSurfaceSize();
        Loaded += (_, _) => UpdateSurfaceSize();
    }

    public void SetPresentationState(bool visible, bool isPlaying)
    {
        if (disposed) return;
        var motion = Motion.Enabled;
        lock (renderLock)
        {
            presentationVisible = visible;
            playing = isPlaying;
            motionEnabled = motion;
            if (!visible || !motion)
            {
                if (hasActiveFade)
                {
                    fromField = toField;
                    fromVersion = toVersion;
                    hasActiveFade = false;
                    fadeStartMs = -1;
                }
            }
            if (visible) renderDirty = true;
        }

        if (visible)
        {
            EnsurePanelNative();
            UpdateSurfaceSize();
            EnsureRenderThread();
            wakeEvent.Set();
        }
    }

    /// <summary>
    /// Releases the D3D11 device, composition swap chain, and background GPU render thread
    /// while the immersive overlay is idle or in tray; reinitializes on demand in &lt;15ms
    /// from precompiled DXBC on next entry.
    /// </summary>
    public void ReleaseGpuResources(bool clearFieldCache)
    {
        if (disposed || presentationVisible) return;
        Thread? threadToJoin;
        lock (renderLock)
        {
            if (presentationVisible) return;
            stopRenderThread = true;
            bindGeneration++;
            threadToJoin = renderThread;
            renderThread = null;
        }

        if (panelNative != 0)
        {
            try { Vt<SetSwapChainFn>(panelNative, 3)(panelNative, 0); } catch { }
        }

        if (threadToJoin is not null)
        {
            wakeEvent.Set();
            threadToJoin.Join(400);
        }

        if (clearFieldCache)
        {
            fieldCache.Clear();
            fieldCacheOrder.Clear();
            fallbackBitmap = null;
            fallbackShownVersion = -1;
            fallbackImage.Source = null;
        }
    }

    public void SetPlaying(bool isPlaying)
    {
        if (disposed) return;
        lock (renderLock)
        {
            if (playing == isPlaying) return;
            playing = isPlaying;
            motionEnabled = Motion.Enabled;
            if (presentationVisible) renderDirty = true;
        }
        if (presentationVisible) wakeEvent.Set();
    }

    public void UpdateArtwork(string? source)
    {
        if (disposed) return;
        var key = string.IsNullOrWhiteSpace(source) ? null : source;
        if (string.Equals(key, activeArtworkSource, StringComparison.Ordinal)) return;
        activeArtworkSource = key;

        artworkCts?.Cancel();
        artworkCts?.Dispose();
        artworkCts = null;
        var token = ++artworkToken;

        if (key is null) { ApplyField(null); return; }
        if (fieldCache.TryGetValue(key, out var cached)) { ApplyField(cached); return; }

        var cts = new CancellationTokenSource();
        artworkCts = cts;
        _ = LoadArtworkFieldAsync(key, token, cts.Token);
    }

    private async Task LoadArtworkFieldAsync(string source, int token, CancellationToken cancellation)
    {
        try
        {
            var bytes = await ArtworkLoader.ReadBytesAsync(source, cancellation);
            var bgra = await DecodeCenterSquareBgraAsync(bytes, cancellation);
            var field = await Task.Run(() => ImmersiveBackdropField.RenderFieldBgra(bgra), cancellation);
            if (disposed || cancellation.IsCancellationRequested || token != artworkToken) return;

            if (!fieldCache.ContainsKey(source))
            {
                while (fieldCacheOrder.Count >= 8) fieldCache.Remove(fieldCacheOrder.Dequeue());
                fieldCache[source] = field;
                fieldCacheOrder.Enqueue(source);
            }
            ApplyField(field);
        }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            if (disposed || token != artworkToken) return;
            PreviewLog.Write($"immersive backdrop decode failed: {error.GetType().Name}: {error.Message}");
            ApplyField(null);
        }
    }

    private static async Task<byte[]> DecodeCenterSquareBgraAsync(byte[] bytes, CancellationToken cancellation)
    {
        using var stream = new InMemoryRandomAccessStream();
        await stream.WriteAsync(bytes.AsBuffer());
        cancellation.ThrowIfCancellationRequested();
        stream.Seek(0);

        var decoder = await BitmapDecoder.CreateAsync(stream);
        var w = decoder.PixelWidth;
        var h = decoder.PixelHeight;
        if (w == 0 || h == 0) throw new InvalidDataException("Empty artwork");

        const uint side = ImmersiveBackdropField.Side;
        var scale = (double)side / Math.Min(w, h);
        var scaledW = Math.Max(side, (uint)Math.Round(w * scale));
        var scaledH = Math.Max(side, (uint)Math.Round(h * scale));
        var transform = new BitmapTransform
        {
            ScaledWidth = scaledW,
            ScaledHeight = scaledH,
            InterpolationMode = BitmapInterpolationMode.Fant,
            Bounds = new BitmapBounds
            {
                X = (scaledW - side) / 2,
                Y = (scaledH - side) / 2,
                Width = side,
                Height = side,
            },
        };

        var data = await decoder.GetPixelDataAsync(
            BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight, transform,
            ExifOrientationMode.RespectExifOrientation, ColorManagementMode.ColorManageToSRgb);
        return data.DetachPixelData();
    }

    private void ApplyField(byte[]? next)
    {
        var animate = presentationVisible && Motion.Enabled;
        var fallbackNeeded = false;
        byte[]? fallbackPixels = null;
        long fallbackVer = 0;

        lock (renderLock)
        {
            var nextData = next ?? emptyField;
            var nextVer = ++versionCounter;
            if (animate && toField is not null)
            {
                fromField = toField;
                fromVersion = toVersion;
                toField = nextData;
                toVersion = nextVer;
                fadeStartMs = Stopwatch.GetElapsedTime(0, Stopwatch.GetTimestamp()).TotalMilliseconds;
                hasActiveFade = true;
            }
            else
            {
                fromField = nextData;
                fromVersion = nextVer;
                toField = nextData;
                toVersion = nextVer;
                fadeStartMs = -1;
                hasActiveFade = false;
            }
            renderDirty = true;
            fallbackNeeded = useFallback;
            fallbackPixels = next;
            fallbackVer = nextVer;
        }

        if (fallbackNeeded) RenderFallbackBitmap(fallbackPixels, fallbackVer);
        else wakeEvent.Set();
    }

    private void EnsurePanelNative()
    {
        if (panelNative != 0 || disposed) return;
        try
        {
            var ptr = ((IWinRTObject)swapChainPanel).NativeObject.ThisPtr;
            var iid = IidSwapChainPanelNative;
            ThrowIfFailed(Marshal.QueryInterface(ptr, in iid, out panelNative), "QI ISwapChainPanelNative");
        }
        catch (Exception error)
        {
            PreviewLog.Write($"immersive SwapChainPanel QI failed: {error.GetType().Name}: {error.Message}");
            EnableFallbackModeOnUiThread();
        }
    }

    private void UpdateSurfaceSize()
    {
        if (disposed) return;
        var dipW = swapChainPanel.ActualWidth;
        var dipH = swapChainPanel.ActualHeight;
        if (dipW <= 0 || dipH <= 0) return;

        var dpiScale = Math.Max(swapChainPanel.CompositionScaleX, swapChainPanel.CompositionScaleY);
        var (pxW, pxH) = ImmersiveBackdropFlow.ComputeRenderSize(dipW, dipH, dpiScale > 0 ? dpiScale : 1.0);
        if (pxW <= 0 || pxH <= 0) return;

        bool visibleNow;
        lock (renderLock)
        {
            targetPxW = pxW;
            targetPxH = pxH;
            targetDipW = dipW;
            targetDipH = dipH;
            renderDirty = true;
            visibleNow = presentationVisible;
        }

        // Only allocate D3D11 device/swap chain on demand when the immersive surface is visible.
        if (!visibleNow) return;
        EnsurePanelNative();
        EnsureRenderThread();
        wakeEvent.Set();
    }

    private void EnsureRenderThread()
    {
        if (useFallback || disposed) return;
        lock (renderLock)
        {
            if (renderThread is not null) return;
            stopRenderThread = false;
            renderThread = new Thread(RenderThreadMain)
            {
                Name = "OFPlayer.ImmersiveBackdropGPU",
                IsBackground = true,
            };
            renderThread.Start();
        }
    }

    private void RenderThreadMain()
    {
        var clock = new ImmersiveFlowClock();
        var lastTick = Stopwatch.GetTimestamp();

        while (true)
        {
            bool visible, isPlaying, motion, dirty, activeFade;
            int pxW, pxH;
            double dipW, dipH, fadeStart;
            byte[]? fFrom, fTo;
            long vFrom, vTo;

            lock (renderLock)
            {
                if (disposed || useFallback || stopRenderThread) break;
                visible = presentationVisible;
                isPlaying = playing;
                motion = motionEnabled;
                pxW = targetPxW;
                pxH = targetPxH;
                dipW = targetDipW;
                dipH = targetDipH;
                dirty = renderDirty;
                fFrom = fromField;
                vFrom = fromVersion;
                fTo = toField;
                vTo = toVersion;
                fadeStart = fadeStartMs;
                activeFade = hasActiveFade;
            }

            if (pxW <= 0 || pxH <= 0 || !visible)
            {
                wakeEvent.Reset();
                lock (renderLock)
                {
                    if (disposed || useFallback || stopRenderThread ||
                        (targetPxW > 0 && targetPxH > 0 && presentationVisible))
                        continue;
                }
                wakeEvent.Wait();
                lastTick = Stopwatch.GetTimestamp();
                continue;
            }

            var nowTick = Stopwatch.GetTimestamp();
            var dtSec = Math.Clamp(Stopwatch.GetElapsedTime(lastTick, nowTick).TotalSeconds, 0, 0.1);
            lastTick = nowTick;

            var flowing = visible && motion && clock.Advance(dtSec, isPlaying);
            var mix = 1f;
            if (activeFade)
            {
                var nowMs = Stopwatch.GetElapsedTime(0, nowTick).TotalMilliseconds;
                var frac = (nowMs - fadeStart) / ImmersiveBackdropFlow.CrossfadeMs;
                if (frac >= 1.0 || !visible || !motion)
                {
                    mix = 1f;
                    activeFade = false;
                    lock (renderLock)
                    {
                        if (toVersion == vTo)
                        {
                            fromField = toField;
                            fromVersion = toVersion;
                            hasActiveFade = false;
                            fadeStartMs = -1;
                        }
                    }
                }
                else
                {
                    mix = (float)Math.Clamp(frac, 0.0, 1.0);
                }
            }

            if (!dirty && !flowing && !activeFade && d3d.IsReady)
            {
                wakeEvent.Reset();
                lock (renderLock) { if (renderDirty || (presentationVisible && playing && motionEnabled) || hasActiveFade || disposed || stopRenderThread) continue; }
                wakeEvent.Wait();
                lastTick = Stopwatch.GetTimestamp();
                continue;
            }

            if (!d3d.EnsureInitialized(pxW, pxH, dipW, dipH, out var created))
            {
                lock (renderLock) { useFallback = true; }
                dispatcher.TryEnqueue(EnableFallbackModeOnUiThread);
                break;
            }

            if (created)
            {
                var scPtr = d3d.SwapChainPtr;
                int gen;
                lock (renderLock) { gen = ++bindGeneration; }
                var boundSignal = new ManualResetEventSlim(false);
                if (dispatcher.TryEnqueue(() =>
                {
                    try { BindSwapChainOnUiThread(scPtr, gen); }
                    finally { boundSignal.Set(); }
                }))
                {
                    boundSignal.Wait(1000);
                }
                boundSignal.Dispose();
            }

            lock (renderLock) { renderDirty = false; }
            d3d.WaitForNextFrame(100);
            var continuous = flowing || activeFade;
            if (!d3d.Render(fFrom, vFrom, fTo, vTo, mix, clock.Seconds, vsync: continuous, out var deviceLost))
            {
                if (deviceLost)
                {
                    lock (renderLock) { renderDirty = true; }
                    continue;
                }
                lock (renderLock) { useFallback = true; }
                dispatcher.TryEnqueue(EnableFallbackModeOnUiThread);
                break;
            }
        }

        d3d.Dispose();
    }

    private void BindSwapChainOnUiThread(nint swapChainPtr, int generation)
    {
        if (disposed || panelNative == 0 || generation != bindGeneration) return;
        try { Vt<SetSwapChainFn>(panelNative, 3)(panelNative, swapChainPtr); }
        catch (Exception error)
        {
            PreviewLog.Write($"immersive SetSwapChain failed: {error.GetType().Name}: {error.Message}");
            EnableFallbackModeOnUiThread();
        }
    }

    private void EnableFallbackModeOnUiThread()
    {
        if (disposed) return;
        byte[]? current;
        long ver;
        lock (renderLock)
        {
            useFallback = true;
            current = toField;
            ver = toVersion;
        }
        swapChainPanel.Visibility = Visibility.Collapsed;
        fallbackImage.Visibility = Visibility.Visible;
        RenderFallbackBitmap(current, ver);
    }

    private void RenderFallbackBitmap(byte[]? field, long ver)
    {
        if (disposed) return;
        if (field is null) { fallbackImage.Source = null; return; }
        if (fallbackShownVersion == ver && fallbackBitmap is not null) return;
        fallbackShownVersion = ver;

        fallbackBitmap ??= new WriteableBitmap(ImmersiveBackdropField.Side, ImmersiveBackdropField.Side);
        var bgra = new byte[field.Length];
        for (var i = 0; i < field.Length; i += 4)
        {
            bgra[i] = field[i + 2];
            bgra[i + 1] = field[i + 1];
            bgra[i + 2] = field[i];
            bgra[i + 3] = 255;
        }
        using var stream = fallbackBitmap.PixelBuffer.AsStream();
        stream.Write(bgra, 0, bgra.Length);
        fallbackBitmap.Invalidate();
        fallbackImage.Source = fallbackBitmap;
    }

    public void Dispose()
    {
        Thread? threadToJoin;
        lock (renderLock)
        {
            if (disposed) return;
            disposed = true;
            stopRenderThread = true;
            bindGeneration++;
            threadToJoin = renderThread;
            renderThread = null;
        }

        artworkCts?.Cancel();
        artworkCts?.Dispose();
        artworkCts = null;

        if (panelNative != 0)
        {
            try { Vt<SetSwapChainFn>(panelNative, 3)(panelNative, 0); } catch { }
            SafeRelease(ref panelNative);
        }

        wakeEvent.Set();
        threadToJoin?.Join(500);
        wakeEvent.Dispose();
    }
}
