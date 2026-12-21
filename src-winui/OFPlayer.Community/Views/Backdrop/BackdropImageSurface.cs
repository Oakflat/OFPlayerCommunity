using Microsoft.UI.Xaml.Media.Imaging;
using WinRT;
using static OFPlayer_WinUI.Views.Immersive.D3D11Interop;

namespace OFPlayer_WinUI.Views.Backdrop;

/// <summary>Publishes a GPU render target into the compositor, including atlas offsets and premultiplied alpha.</summary>
internal sealed class BackdropImageSurface : IDisposable
{
    private nint native;

    public int Width { get; }
    public int Height { get; }
    public SurfaceImageSource Source { get; }

    public BackdropImageSurface(BackdropDevice gpu, int width, int height, bool opaque)
    {
        Width = width;
        Height = height;
        Source = new SurfaceImageSource(width, height, opaque);
        native = BackdropInterop.Query((IWinRTObject)Source, BackdropInterop.SurfaceImageSourceNative);
        nint dxgi = 0;
        try
        {
            dxgi = BackdropInterop.Query(gpu.Device, IidDxgiDevice);
            ThrowIfFailed(Vt<BackdropInterop.SetDevice>(native, 3)(native, dxgi), "SurfaceImageSource.SetDevice");
        }
        catch
        {
            Dispose();
            throw;
        }
        finally { SafeRelease(ref dxgi); }
    }

    public void Publish(BackdropDevice gpu, BackdropTexture frame)
    {
        nint surface = 0;
        var update = new BackdropInterop.Rect(0, 0, Width, Height);
        ThrowIfFailed(Vt<BackdropInterop.BeginDraw>(native, 4)(native, update, out surface, out var offset),
            "SurfaceImageSource.BeginDraw");
        int result;
        try { gpu.CopyToSurface(frame, surface, offset); }
        finally
        {
            SafeRelease(ref surface);
            result = Vt<BackdropInterop.NoArgsResult>(native, 5)(native);
        }
        ThrowIfFailed(result, "SurfaceImageSource.EndDraw");
        gpu.CheckDevice();
    }

    public void Dispose()
    {
        if (native == 0) return;
        Vt<BackdropInterop.SetDevice>(native, 3)(native, 0);
        SafeRelease(ref native);
    }
}
