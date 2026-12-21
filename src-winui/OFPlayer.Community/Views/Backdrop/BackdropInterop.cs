using System.Runtime.InteropServices;
using WinRT;
using static OFPlayer_WinUI.Views.Immersive.D3D11Interop;

namespace OFPlayer_WinUI.Views.Backdrop;

internal static class BackdropInterop
{
    // WinAppSDK 1.8: microsoft.ui.xaml.media.dxinterop.h (IUnknown + SetDevice/BeginDraw/EndDraw).
    internal static readonly Guid SurfaceImageSourceNative = new("e4cecd6c-f14b-4f46-83c3-8bbda27c6504");
    internal static readonly Guid DxgiSurface = new("cafcb56c-6ac3-4889-bf47-9e23bbd260ec");
    internal static readonly Guid D3D11Multithread = new("9b7e4e00-342c-4106-a19f-4f2704f689f0");

    [StructLayout(LayoutKind.Sequential)]
    internal readonly record struct Rect(int Left, int Top, int Right, int Bottom);
    [StructLayout(LayoutKind.Sequential)]
    internal readonly record struct Point(int X, int Y);

    // Windows SDK: um/windows.graphics.directx.direct3d11.interop.h.
    [DllImport("d3d11.dll", ExactSpelling = true)]
    internal static extern int CreateDirect3D11SurfaceFromDXGISurface(nint surface, out nint inspectable);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    internal delegate int SetDevice(nint self, nint device);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    internal delegate int BeginDraw(nint self, Rect update, out nint surface, out Point offset);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    internal delegate int NoArgsResult(nint self);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    internal delegate void NoArgs(nint self);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    internal delegate int SetMultithreadProtected(nint self, int enable);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    internal delegate void Draw(nint self, uint count, uint start);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    internal delegate void CopyRegion(nint self, nint target, uint targetSubresource, uint x, uint y, uint z,
        nint source, uint sourceSubresource, nint sourceBox);

    internal static nint Query(nint pointer, in Guid iid)
    {
        ThrowIfFailed(Marshal.QueryInterface(pointer, in iid, out var result), $"QueryInterface({iid})");
        return result;
    }

    internal static nint Query(IWinRTObject source, in Guid iid)
    {
        var pointer = Query(source.NativeObject.ThisPtr, in iid);
        GC.KeepAlive(source);
        return pointer;
    }

    internal static bool IsDeviceLost(Exception error) =>
        error.HResult is DxgiErrorDeviceRemoved or DxgiErrorDeviceReset or unchecked((int)0x887A0006)
            or unchecked((int)0x8899000C); // D2DERR_RECREATE_TARGET, from XAML surface updates.
}
