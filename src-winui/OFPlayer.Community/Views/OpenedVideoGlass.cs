using System.Numerics;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using OFPlayer_WinUI.Views.Backdrop;
using Windows.Foundation;
using Windows.Graphics.DirectX.Direct3D11;
using Windows.Media.Playback;
using WinRT;
using static OFPlayer_WinUI.Views.Immersive.D3D11Interop;

namespace OFPlayer_WinUI.Views;

/// <summary>Presents frames from the owning MediaPlayer and frosts the same texture for the stage chrome.</summary>
internal sealed class OpenedVideoGlass(SwapChainPanel panel) : IDisposable
{
    private static readonly Vector4 Stage = new(11f / 255, 11f / 255, 15f / 255, 1);
    private readonly BackdropSwapChain swapChain = new(panel);
    private readonly BackdropBlur blur = new();
    private BackdropDevice? gpu;
    private BackdropImage? poster;
    private BackdropTexture? video, posterTexture, subtitles, sample, output;
    private IDirect3DSurface? videoSurface, subtitleSurface;
    private BackdropImageSurface? light, strong;
    private bool fullSize, hasSubtitles;

    public bool HasFrame { get; private set; }
    public SurfaceImageSource? Light => light?.Source;
    public SurfaceImageSource? Strong => strong?.Source;
    public bool HasPicture => HasFrame || poster is not null;

    private BackdropDevice Device => gpu ??= new BackdropDevice();

    public void Start() => _ = Device;

    public void UsePoster(BackdropImage image)
    {
        poster = image;
        posterTexture?.Dispose();
        posterTexture = null;
    }

    public bool CopyFrame(MediaPlayer player, int width, int height, bool fill, bool newFrame)
    {
        if (!swapChain.Prepare(Device)) return false;
        var scale = Math.Min((double)swapChain.Width / width, (double)swapChain.Height / height);
        if (fill) scale = Math.Max((double)swapChain.Width / width, (double)swapChain.Height / height);
        var copyWidth = fullSize ? width : Math.Min(width, Math.Max(1, (int)Math.Ceiling(width * scale / 32) * 32));
        var copyHeight = Math.Max(1, (int)Math.Round(height * (double)copyWidth / width));
        if (!newFrame && HasFrame && video?.Width == copyWidth && video.Height == copyHeight) return false;
        PrepareFrame(copyWidth, copyHeight);
        try { player.CopyFrameToVideoSurface(videoSurface!, new Rect(0, 0, copyWidth, copyHeight)); }
        catch (ArgumentException) when (copyWidth != width || copyHeight != height)
        {
            fullSize = true;
            PrepareFrame(width, height);
            player.CopyFrameToVideoSurface(videoSurface!, new Rect(0, 0, width, height));
        }
        HasFrame = true;
        return true;
    }

    private void PrepareFrame(int width, int height)
    {
        if (video?.Width == width && video.Height == height && videoSurface is not null) return;
        ReleaseFrame();
        video = Device.CreateTexture(width, height);
        videoSurface = WrapSurface(video);
    }

    private static IDirect3DSurface WrapSurface(BackdropTexture texture)
    {
        var dxgi = BackdropInterop.Query(texture.Resource, BackdropInterop.DxgiSurface);
        nint inspectable = 0;
        try
        {
            ThrowIfFailed(BackdropInterop.CreateDirect3D11SurfaceFromDXGISurface(dxgi, out inspectable),
                "CreateDirect3D11SurfaceFromDXGISurface");
            return MarshalInterface<IDirect3DSurface>.FromAbi(inspectable);
        }
        finally
        {
            SafeRelease(ref inspectable);
            SafeRelease(ref dxgi);
        }
    }

    public void RefreshSubtitles(MediaPlayer player)
    {
        hasSubtitles = false;
        if (video is null) return;
        if (subtitles?.Width != video.Width || subtitles.Height != video.Height || subtitleSurface is null)
        {
            ReleaseSubtitles();
            subtitles = Device.CreateTexture(video.Width, video.Height);
            subtitleSurface = WrapSurface(subtitles);
        }
        Device.Clear(subtitles);
        hasSubtitles = player.RenderSubtitlesToSurface(subtitleSurface);
    }

    public void Present(double width, double height, bool fill)
    {
        if (!HasFrame || width <= 0 || height <= 0 || !swapChain.Prepare(Device)) return;
        var mapping = BackdropDevice.Placement(video!, width, height, fill);
        Device.Composite(video!, swapChain.Target, swapChain.Width, swapChain.Height, mapping,
            hasSubtitles ? subtitles : null, opaque: true, matte: Stage, overlay: hasSubtitles);
        swapChain.Present();
    }

    public bool Render(double viewportWidth, double viewportHeight, bool fill)
    {
        if (!HasPicture || viewportWidth < 1 || viewportHeight < 1) return false;
        var input = HasFrame ? video! : posterTexture ??= Device.Upload(poster!);
        const int width = 160;
        var height = Math.Clamp((int)Math.Round(width * viewportHeight / viewportWidth), 8, 360);
        if (sample?.Height != height || output is null || light is null || strong is null)
        {
            ReleaseGlass();
            sample = Device.CreateTexture(width, height, highPrecision: true);
            output = Device.CreateTexture(width, height, sample: false);
            light = new(Device, width, height, opaque: true);
            strong = new(Device, width, height, opaque: true);
        }

        var mapping = BackdropDevice.Placement(input, viewportWidth, viewportHeight, fill);
        Device.Composite(input, sample.Target, width, height, mapping, opaque: true, matte: Stage);
        var blurred = blur.Render(Device, sample, MathF.Sqrt(30)); // Equivalent variance to three radius-5 box passes.
        DrawGlass(light, 0.44f, 98f / 255);
        DrawGlass(strong, 0.62f, 78f / 255);
        return true;

        void DrawGlass(BackdropImageSurface surface, float tint, float cap)
        {
            Device.Composite(blurred, output.Target, width, height, Vector2.One, opaque: true, tint: tint, cap: cap);
            surface.Publish(Device, output);
        }
    }

    public void ReleaseGlass()
    {
        light?.Dispose();
        strong?.Dispose();
        light = strong = null;
        output?.Dispose();
        sample?.Dispose();
        output = sample = null;
        blur.Dispose();
    }

    private void ReleaseSubtitles()
    {
        subtitleSurface?.Dispose();
        subtitleSurface = null;
        subtitles?.Dispose();
        subtitles = null;
        hasSubtitles = false;
    }

    private void ReleaseFrame()
    {
        ReleaseSubtitles();
        videoSurface?.Dispose();
        videoSurface = null;
        video?.Dispose();
        video = null;
        HasFrame = false;
    }

    public void ReleaseDevice()
    {
        swapChain.Dispose();
        ReleaseGlass();
        ReleaseFrame();
        posterTexture?.Dispose();
        posterTexture = null;
        gpu?.Dispose();
        gpu = null;
    }

    public void Dispose()
    {
        ReleaseDevice();
        poster = null;
        fullSize = false;
    }
}
