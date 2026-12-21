using Microsoft.UI.Xaml.Controls;
using WinRT;
using static OFPlayer_WinUI.Views.Immersive.D3D11Interop;

namespace OFPlayer_WinUI.Views.Backdrop;

/// <summary>Presents the opaque video stage through a DPI-aware composition swap chain.</summary>
internal sealed class BackdropSwapChain(SwapChainPanel panel) : IDisposable
{
    private nint chain, chain2, panelNative, target;
    private int width, height;
    private double scaleX, scaleY;

    public int Width => width;
    public int Height => height;
    public nint Target => target;

    public bool Prepare(BackdropDevice gpu)
    {
        var x = panel.CompositionScaleX;
        var y = panel.CompositionScaleY;
        int w = (int)Math.Ceiling(panel.ActualWidth * x), h = (int)Math.Ceiling(panel.ActualHeight * y);
        if (w <= 0 || h <= 0 || !panel.IsLoaded) return false;
        if (target != 0 && w == width && h == height && x == scaleX && y == scaleY) return true;

        if (chain == 0)
        {
            Create(gpu, w, h);
        }
        else if (w != width || h != height)
        {
            SafeRelease(ref target);
            ThrowIfFailed(Vt<ResizeBuffersFn>(chain, 13)(chain, 0, (uint)w, (uint)h, 0, 0), "ResizeBuffers");
        }

        var transform = new DxgiMatrix3x2F { M11 = (float)(1 / x), M22 = (float)(1 / y) };
        ThrowIfFailed(Vt<SetMatrixTransformFn>(chain2, 34)(chain2, ref transform), "SetMatrixTransform");
        if (target == 0)
        {
            var iid = IidD3D11Texture2D;
            ThrowIfFailed(Vt<GetBufferFn>(chain, 9)(chain, 0, ref iid, out var buffer), "GetBuffer");
            try { target = gpu.CreateTarget(buffer); }
            finally { SafeRelease(ref buffer); }
        }
        (width, height, scaleX, scaleY) = (w, h, x, y);
        return true;
    }

    private void Create(BackdropDevice gpu, int width, int height)
    {
        nint dxgi = 0, adapter = 0, factory = 0;
        try
        {
            dxgi = BackdropInterop.Query(gpu.Device, IidDxgiDevice);
            ThrowIfFailed(Vt<GetAdapterFn>(dxgi, 7)(dxgi, out adapter), "GetAdapter");
            var iid = IidDxgiFactory2;
            ThrowIfFailed(Vt<GetParentFn>(adapter, 6)(adapter, ref iid, out factory), "GetParent");
            var desc = new DxgiSwapChainDesc1
            {
                Width = (uint)width, Height = (uint)height, Format = DxgiFormatB8G8R8A8Unorm,
                SampleDesc = new() { Count = 1 }, BufferCount = 2,
                BufferUsage = DxgiUsageRenderTargetOutput, SwapEffect = DxgiSwapEffectFlipSequential,
                Scaling = DxgiScalingStretch, AlphaMode = 1, // DXGI_ALPHA_MODE_PREMULTIPLIED
            };
            ThrowIfFailed(Vt<CreateSwapChainForCompositionFn>(factory, 24)(factory, gpu.Device, ref desc, 0, out chain),
                "CreateSwapChainForComposition");
            chain2 = BackdropInterop.Query(chain, IidDxgiSwapChain2);
            panelNative = BackdropInterop.Query((IWinRTObject)panel, IidSwapChainPanelNative);
            ThrowIfFailed(Vt<SetSwapChainFn>(panelNative, 3)(panelNative, chain), "SetSwapChain");
        }
        finally
        {
            SafeRelease(ref factory);
            SafeRelease(ref adapter);
            SafeRelease(ref dxgi);
        }
    }

    public void Present() => ThrowIfFailed(Vt<PresentFn>(chain, 8)(chain, 0, 0), "Present");

    public void Dispose()
    {
        if (panelNative != 0) Vt<SetSwapChainFn>(panelNative, 3)(panelNative, 0);
        SafeRelease(ref target);
        SafeRelease(ref chain2);
        SafeRelease(ref chain);
        SafeRelease(ref panelNative);
    }
}
