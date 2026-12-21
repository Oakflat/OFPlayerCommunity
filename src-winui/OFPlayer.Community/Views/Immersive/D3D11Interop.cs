using System.Runtime.InteropServices;

namespace OFPlayer_WinUI.Views.Immersive;

/// <summary>
/// Minimal, zero-dependency, safe-C# COM vtable and P/Invoke bindings for Direct3D 11,
/// DXGI 1.3 waitable composition swap chains, and WinUI 3 <c>ISwapChainPanelNative</c>.
/// Shaders are precompiled offline into DXBC, so <c>d3dcompiler_47.dll</c> is never loaded.
/// Every IID, flag, and vtable slot is verified against Windows SDK 10.0.26100.0 and WinAppSDK 1.8.
/// </summary>
internal static class D3D11Interop
{
    public static readonly Guid IidSwapChainPanelNative = new("63aad0b8-7c24-40ff-85a8-640d944cc325");
    public static readonly Guid IidDxgiDevice = new("54ec77fa-1377-44e6-8c32-88fd5f44c84c");
    public static readonly Guid IidDxgiFactory2 = new("50c83a1c-e072-4c48-87b0-3630fa36a6d0");
    public static readonly Guid IidDxgiSwapChain2 = new("a8be2ac4-199f-4946-b331-79599fb98de7");
    public static readonly Guid IidD3D11Texture2D = new("6f15aaf2-d208-4e89-9ab4-489535d34f9c");

    public const uint D3D11SdkVersion = 7;
    public const uint D3D11CreateDeviceBgraSupport = 0x20;
    public const int DriverTypeHardware = 1;
    public const int DriverTypeWarp = 5;

    public const uint DxgiFormatR8G8B8A8Unorm = 28;
    public const uint DxgiFormatB8G8R8A8Unorm = 87;
    public const uint DxgiFormatR32G32Float = 16;
    public const uint DxgiFormatR16Uint = 57;
    public const uint DxgiUsageRenderTargetOutput = 0x20;
    public const uint DxgiScalingStretch = 0;
    public const uint DxgiSwapEffectFlipSequential = 3;
    public const uint DxgiAlphaModeIgnore = 3;
    public const uint DxgiSwapChainFlagFrameLatencyWaitableObject = 0x40;

    public const uint UsageDefault = 0;
    public const uint UsageImmutable = 1;
    public const uint UsageDynamic = 2;
    public const uint BindVertexBuffer = 0x1;
    public const uint BindIndexBuffer = 0x2;
    public const uint BindConstantBuffer = 0x4;
    public const uint BindShaderResource = 0x8;
    public const uint CpuAccessWrite = 0x10000;
    public const uint MapWriteDiscard = 4;
    public const uint PrimitiveTopologyTriangleList = 4;

    public const int DxgiErrorDeviceRemoved = unchecked((int)0x887A0005);
    public const int DxgiErrorDeviceReset = unchecked((int)0x887A0007);

    [StructLayout(LayoutKind.Sequential)]
    public struct DxgiSampleDesc { public uint Count, Quality; }

    [StructLayout(LayoutKind.Sequential)]
    public struct DxgiSwapChainDesc1
    {
        public uint Width, Height, Format;
        public int Stereo;
        public DxgiSampleDesc SampleDesc;
        public uint BufferUsage, BufferCount, Scaling, SwapEffect, AlphaMode, Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct DxgiMatrix3x2F { public float M11, M12, M21, M22, M31, M32; }

    [StructLayout(LayoutKind.Sequential)]
    public struct D3D11BufferDesc
    {
        public uint ByteWidth, Usage, BindFlags, CpuAccessFlags, MiscFlags, StructureByteStride;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct D3D11Texture2DDesc
    {
        public uint Width, Height, MipLevels, ArraySize, Format;
        public DxgiSampleDesc SampleDesc;
        public uint Usage, BindFlags, CpuAccessFlags, MiscFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct D3D11SubresourceData
    {
        public nint SysMem;
        public uint SysMemPitch, SysMemSlicePitch;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct D3D11InputElementDesc
    {
        public nint SemanticName;
        public uint SemanticIndex, Format, InputSlot, AlignedByteOffset, InputSlotClass, InstanceDataStepRate;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct D3D11RenderTargetBlendDesc
    {
        public int BlendEnable;
        public uint SrcBlend, DestBlend, BlendOp, SrcBlendAlpha, DestBlendAlpha, BlendOpAlpha;
        public byte RenderTargetWriteMask;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct D3D11BlendDesc
    {
        public int AlphaToCoverageEnable, IndependentBlendEnable;
        public D3D11RenderTargetBlendDesc RT0, RT1, RT2, RT3, RT4, RT5, RT6, RT7;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct D3D11RasterizerDesc
    {
        public uint FillMode, CullMode;
        public int FrontCounterClockwise, DepthBias;
        public float DepthBiasClamp, SlopeScaledDepthBias;
        public int DepthClipEnable, ScissorEnable, MultisampleEnable, AntialiasedLineEnable;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct D3D11SamplerDesc
    {
        public uint Filter, AddressU, AddressV, AddressW;
        public float MipLODBias;
        public uint MaxAnisotropy, ComparisonFunc;
        public float Border0, Border1, Border2, Border3, MinLOD, MaxLOD;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct D3D11Viewport { public float TopLeftX, TopLeftY, Width, Height, MinDepth, MaxDepth; }

    [StructLayout(LayoutKind.Sequential)]
    public struct D3D11MappedSubresource { public nint Data; public uint RowPitch, DepthPitch; }

    /// <summary>64-byte aligned GPU constant buffer for HLSL fluid mesh + dual-texture crossfade.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct LayerParams
    {
        public float Width, Height, Alpha, Seed;
        public float CenterX, CenterY, Reach, Breath;
        public float Sine, Cosine, SwellX, SwellY;
        public float RippleX, RippleY, Mix, Pad;
    }

    // ---- Native entrypoints ----

    [DllImport("d3d11.dll")]
    public static extern int D3D11CreateDevice(
        nint adapter, int driverType, nint software, uint flags,
        [In] uint[]? featureLevels, uint featureLevelCount, uint sdkVersion,
        out nint device, out uint featureLevel, out nint immediateContext);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern uint WaitForSingleObjectEx(nint handle, uint milliseconds, [MarshalAs(UnmanagedType.Bool)] bool alertable);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool CloseHandle(nint handle);

    // ---- COM vtable delegates ----

    [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate uint ReleaseFn(nint self);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate int SetSwapChainFn(nint self, nint swapChain);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate int GetAdapterFn(nint self, out nint adapter);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate int GetParentFn(nint self, ref Guid riid, out nint parent);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate int CreateSwapChainForCompositionFn(nint self, nint device, ref DxgiSwapChainDesc1 desc, nint restrictOutput, out nint swapChain);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate int PresentFn(nint self, uint syncInterval, uint flags);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate int GetBufferFn(nint self, uint buffer, ref Guid riid, out nint surface);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate int ResizeBuffersFn(nint self, uint bufferCount, uint width, uint height, uint format, uint flags);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate int SetMaximumFrameLatencyFn(nint self, uint maxLatency);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate nint GetFrameLatencyWaitableObjectFn(nint self);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate int SetMatrixTransformFn(nint self, ref DxgiMatrix3x2F matrix);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate int CreateBufferFn(nint self, ref D3D11BufferDesc desc, nint initData, out nint buffer);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate int CreateTexture2DFn(nint self, ref D3D11Texture2DDesc desc, nint initData, out nint texture);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate int CreateSrvFn(nint self, nint resource, nint desc, out nint srv);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate int CreateRtvFn(nint self, nint resource, nint desc, out nint rtv);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate int CreateInputLayoutFn(nint self, [In] D3D11InputElementDesc[] elements, uint count, nint bytecode, nuint bytecodeLen, out nint layout);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate int CreateVertexShaderFn(nint self, nint bytecode, nuint bytecodeLen, nint linkage, out nint vs);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate int CreatePixelShaderFn(nint self, nint bytecode, nuint bytecodeLen, nint linkage, out nint ps);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate int CreateBlendStateFn(nint self, ref D3D11BlendDesc desc, out nint state);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate int CreateRasterizerStateFn(nint self, ref D3D11RasterizerDesc desc, out nint state);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate int CreateSamplerStateFn(nint self, ref D3D11SamplerDesc desc, out nint state);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate void SetConstBuffersFn(nint self, uint startSlot, uint numBuffers, ref nint buffer);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate void SetSrvsArrayFn(nint self, uint startSlot, uint numViews, [In] nint[] srvs);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate void SetSamplersFn(nint self, uint startSlot, uint numSamplers, ref nint sampler);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate void SetShaderFn(nint self, nint shader, nint classInstances, uint numClassInstances);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate void DrawIndexedFn(nint self, uint indexCount, uint startIndexLocation, int baseVertexLocation);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate int MapFn(nint self, nint resource, uint subresource, uint mapType, uint mapFlags, out D3D11MappedSubresource mapped);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate void UnmapFn(nint self, nint resource, uint subresource);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate void SetInputLayoutFn(nint self, nint layout);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate void SetVertexBuffersFn(nint self, uint startSlot, uint numBuffers, [In] nint[] buffers, [In] uint[] strides, [In] uint[] offsets);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate void SetIndexBufferFn(nint self, nint buffer, uint format, uint offset);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate void SetTopologyFn(nint self, uint topology);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate void SetRenderTargetsFn(nint self, uint numViews, ref nint rtv, nint dsv);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate void SetBlendStateFn(nint self, nint blendState, nint blendFactor, uint sampleMask);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate void SetRasterizerStateFn(nint self, nint state);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate void SetViewportsFn(nint self, uint numViewports, ref D3D11Viewport viewport);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate void UpdateSubresourceFn(nint self, nint dstResource, uint dstSubresource, nint dstBox, nint srcData, uint srcRowPitch, uint srcDepthPitch);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)] public delegate void ClearRtvFn(nint self, nint rtv, [In] float[] rgba);

    public static T Vt<T>(nint comPtr, int slot) where T : Delegate
    {
        var vtable = Marshal.ReadIntPtr(comPtr);
        var fnPtr = Marshal.ReadIntPtr(vtable, slot * nint.Size);
        return Marshal.GetDelegateForFunctionPointer<T>(fnPtr);
    }

    public static void SafeRelease(ref nint comPtr)
    {
        if (comPtr == 0) return;
        try { Vt<ReleaseFn>(comPtr, 2)(comPtr); }
        finally { comPtr = 0; }
    }

    public static void ThrowIfFailed(int hr, string operation)
    {
        if (hr < 0) throw new COMException($"{operation} failed (0x{hr:X8})", hr);
    }
}
