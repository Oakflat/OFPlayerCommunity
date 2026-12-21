using System.Runtime.InteropServices;
using OFPlayer.WinUI.Core.Immersive;
using OFPlayer_WinUI.Services;
using static OFPlayer_WinUI.Views.Immersive.D3D11Interop;

namespace OFPlayer_WinUI.Views.Immersive;

/// <summary>
/// Pure GPU Direct3D 11 fluid backdrop pipeline owned exclusively by the dedicated background
/// render thread. Both 16×16 fluid mesh warping (VS) and 900ms dual-texture crossfade + anti-banding
/// dither (PS) execute on the GPU from offline-compiled DXBC bytecode (zero <c>d3dcompiler_47.dll</c>).
/// </summary>
internal sealed class ImmersiveBackdropD3D : IDisposable
{
    private readonly float[] bareClearColor = [15f / 255f, 17f / 255f, 21f / 255f, 1f];
    private readonly nint[] boundVertexBuffers = new nint[1];
    private readonly uint[] vertexStrides = [8u];
    private readonly uint[] vertexOffsets = [0u];
    private readonly nint[] boundSrvs = new nint[2];

    private nint device, context, swapChain, swapChain2, rtv, frameLatencyHandle;
    private nint uvBuffer, indexBuffer, constBuffer;
    private nint fieldFromTex, fieldFromSrv, fieldToTex, fieldToSrv;
    private nint vertexShader, pixelShader, inputLayout;
    private nint blendState, rasterizerState, samplerState;
    private int renderWidth, renderHeight;
    private double lastDipWidth, lastDipHeight;
    private long uploadedFromVersion = -1;
    private long uploadedToVersion = -1;
    private bool ready;

    // Cached hot-path COM vtable delegates (zero per-frame marshaling allocations).
    private SetRenderTargetsFn? fnSetRtv;
    private SetViewportsFn? fnSetViewports;
    private ClearRtvFn? fnClearRtv;
    private SetInputLayoutFn? fnSetLayout;
    private SetTopologyFn? fnSetTopology;
    private SetVertexBuffersFn? fnSetVb;
    private SetIndexBufferFn? fnSetIb;
    private SetShaderFn? fnSetVs;
    private SetShaderFn? fnSetPs;
    private SetConstBuffersFn? fnSetVsCb;
    private SetConstBuffersFn? fnSetPsCb;
    private SetSrvsArrayFn? fnSetPsSrvs;
    private SetSamplersFn? fnSetPsSamplers;
    private SetRasterizerStateFn? fnSetRast;
    private SetBlendStateFn? fnSetBlend;
    private DrawIndexedFn? fnDrawIndexed;
    private MapFn? fnMap;
    private UnmapFn? fnUnmap;
    private UpdateSubresourceFn? fnUpdateSubresource;
    private PresentFn? fnPresent;

    public bool IsReady => ready;
    public nint SwapChainPtr => swapChain;

    public bool EnsureInitialized(int pxW, int pxH, double dipW, double dipH, out bool swapChainCreated)
    {
        swapChainCreated = false;
        if (!ready)
        {
            if (!TryInitialize(pxW, pxH, dipW, dipH)) return false;
            swapChainCreated = true;
            return true;
        }

        if (pxW != renderWidth || pxH != renderHeight || Math.Abs(dipW - lastDipWidth) > 0.5 || Math.Abs(dipH - lastDipHeight) > 0.5)
            return ResizeSwapChain(pxW, pxH, dipW, dipH);
        return true;
    }

    public void WaitForNextFrame(uint timeoutMs)
    {
        if (ready && frameLatencyHandle != 0)
            WaitForSingleObjectEx(frameLatencyHandle, timeoutMs, false);
    }

    public bool Render(byte[]? fromField, long fromVersion, byte[]? toField, long toVersion, float mix, double flowSeconds, bool vsync, out bool deviceLost)
    {
        deviceLost = false;
        if (!ready || rtv == 0 || renderWidth <= 0 || renderHeight <= 0) return true;

        try
        {
            var hasContent = fromField is not null || toField is not null;
            if (hasContent)
            {
                if (fromField is not null && uploadedFromVersion != fromVersion)
                {
                    UploadTexture(fieldFromTex, fromField);
                    uploadedFromVersion = fromVersion;
                }
                if (toField is not null && uploadedToVersion != toVersion)
                {
                    UploadTexture(fieldToTex, toField);
                    uploadedToVersion = toVersion;
                }
            }

            fnSetRtv!(context, 1, ref rtv, 0);
            var vp = new D3D11Viewport { Width = renderWidth, Height = renderHeight, MaxDepth = 1f };
            fnSetViewports!(context, 1, ref vp);

            if (!hasContent)
            {
                fnClearRtv!(context, rtv, bareClearColor);
            }
            else
            {
                fnSetLayout!(context, inputLayout);
                fnSetTopology!(context, PrimitiveTopologyTriangleList);
                boundVertexBuffers[0] = uvBuffer;
                fnSetVb!(context, 0, 1, boundVertexBuffers, vertexStrides, vertexOffsets);
                fnSetIb!(context, indexBuffer, DxgiFormatR16Uint, 0);
                fnSetVs!(context, vertexShader, 0, 0);
                fnSetPs!(context, pixelShader, 0, 0);
                fnSetVsCb!(context, 0, 1, ref constBuffer);
                fnSetPsCb!(context, 0, 1, ref constBuffer);
                boundSrvs[0] = fieldFromSrv;
                boundSrvs[1] = fieldToSrv;
                fnSetPsSrvs!(context, 0, 2, boundSrvs);
                fnSetPsSamplers!(context, 0, 1, ref samplerState);
                fnSetRast!(context, rasterizerState);

                var layers = ImmersiveBackdropFlow.Layers;
                for (var i = 0; i < layers.Count; i++)
                {
                    var layer = layers[i];
                    var layerParams = BuildLayerParams(layer, renderWidth, renderHeight, flowSeconds, mix, i * 31f);
                    UploadConstantBuffer(ref layerParams);
                    fnSetBlend!(context, layer.Alpha < 1f ? blendState : 0, 0, 0xFFFFFFFF);
                    fnDrawIndexed!(context, ImmersiveBackdropFlow.IndexCount, 0, 0);
                }
            }

            var hr = fnPresent!(swapChain, vsync ? 1u : 0u, 0);
            if (hr is DxgiErrorDeviceRemoved or DxgiErrorDeviceReset)
            {
                PreviewLog.Write($"immersive D3D11 device lost (0x{hr:X8}), recreating");
                Dispose();
                deviceLost = true;
                return false;
            }
            return true;
        }
        catch (Exception error)
        {
            PreviewLog.Write($"immersive D3D11 render failed: {error.GetType().Name}: {error.Message}");
            Dispose();
            return false;
        }
    }

    private static LayerParams BuildLayerParams(BackdropLayer layer, int width, int height, double seconds, float mix, float seed)
    {
        var reach = ImmersiveBackdropFlow.Reach(layer, width, height);
        var phase = layer.Phase;
        var breath = 1.0 + 0.03 * Math.Sin(Math.Tau * seconds / 41.0 + phase);
        var angle = Math.Tau * (layer.StartTurn + seconds / layer.TurnSeconds);
        var (sine, cosine) = Math.SinCos(angle);
        var centerX = width * 0.5 + reach * 0.03 * Math.Sin(Math.Tau * seconds / 37.0 + phase);
        var centerY = height * 0.5 + reach * 0.03 * Math.Cos(Math.Tau * seconds / 29.0 + phase);
        return new LayerParams
        {
            Width = width,
            Height = height,
            Alpha = layer.Alpha,
            Seed = seed,
            CenterX = (float)centerX,
            CenterY = (float)centerY,
            Reach = (float)reach,
            Breath = (float)breath,
            Sine = (float)sine,
            Cosine = (float)cosine,
            SwellX = (float)(Math.Tau * seconds / 19.0 + phase),
            SwellY = (float)(Math.Tau * seconds / 23.0 + phase * 0.6),
            RippleX = (float)(-Math.Tau * seconds / 13.0 + phase * 1.7),
            RippleY = (float)(Math.Tau * seconds / 17.0 + phase * 2.3),
            Mix = Math.Clamp(mix, 0f, 1f),
            Pad = 0f,
        };
    }

    private bool TryInitialize(int pxW, int pxH, double dipW, double dipH)
    {
        nint dxgiDevice = 0, adapter = 0, factory = 0;
        try
        {
            uint[] levels = [0xb000, 0xa100, 0xa000];
            var hr = D3D11CreateDevice(0, DriverTypeHardware, 0, D3D11CreateDeviceBgraSupport, levels, (uint)levels.Length, D3D11SdkVersion, out device, out _, out context);
            if (hr < 0)
                ThrowIfFailed(D3D11CreateDevice(0, DriverTypeWarp, 0, D3D11CreateDeviceBgraSupport, levels, (uint)levels.Length, D3D11SdkVersion, out device, out _, out context), "D3D11CreateDevice(WARP)");

            var iidDxgi = IidDxgiDevice;
            ThrowIfFailed(Marshal.QueryInterface(device, in iidDxgi, out dxgiDevice), "QI IDXGIDevice");
            ThrowIfFailed(Vt<GetAdapterFn>(dxgiDevice, 7)(dxgiDevice, out adapter), "GetAdapter");
            var iidFactory = IidDxgiFactory2;
            ThrowIfFailed(Vt<GetParentFn>(adapter, 6)(adapter, ref iidFactory, out factory), "GetParent(IDXGIFactory2)");

            var scDesc = new DxgiSwapChainDesc1
            {
                Width = (uint)pxW,
                Height = (uint)pxH,
                Format = DxgiFormatB8G8R8A8Unorm,
                SampleDesc = new DxgiSampleDesc { Count = 1, Quality = 0 },
                BufferUsage = DxgiUsageRenderTargetOutput,
                BufferCount = 2,
                Scaling = DxgiScalingStretch,
                SwapEffect = DxgiSwapEffectFlipSequential,
                AlphaMode = DxgiAlphaModeIgnore,
                Flags = DxgiSwapChainFlagFrameLatencyWaitableObject,
            };
            ThrowIfFailed(Vt<CreateSwapChainForCompositionFn>(factory, 24)(factory, device, ref scDesc, 0, out swapChain), "CreateSwapChainForComposition");
            var iidSc2 = IidDxgiSwapChain2;
            ThrowIfFailed(Marshal.QueryInterface(swapChain, in iidSc2, out swapChain2), "QI IDXGISwapChain2");
            ThrowIfFailed(Vt<SetMaximumFrameLatencyFn>(swapChain2, 31)(swapChain2, 1), "SetMaximumFrameLatency");
            frameLatencyHandle = Vt<GetFrameLatencyWaitableObjectFn>(swapChain2, 33)(swapChain2);

            CreatePipelineResources();
            CacheDelegates();

            renderWidth = pxW;
            renderHeight = pxH;
            lastDipWidth = dipW;
            lastDipHeight = dipH;
            CreateRenderTargetView();
            ApplySwapChainScale(dipW, dipH, pxW, pxH);

            uploadedFromVersion = -1;
            uploadedToVersion = -1;
            ready = true;
            PreviewLog.Write($"immersive D3D11 GPU backdrop ready (precompiled DXBC, off-UI thread): {pxW}x{pxH}");
            return true;
        }
        catch (Exception error)
        {
            PreviewLog.Write($"immersive D3D11 init failed, using static fallback: {error.GetType().Name}: {error.Message}");
            Dispose();
            return false;
        }
        finally
        {
            SafeRelease(ref factory);
            SafeRelease(ref adapter);
            SafeRelease(ref dxgiDevice);
        }
    }

    private void CacheDelegates()
    {
        fnSetRtv = Vt<SetRenderTargetsFn>(context, 33);
        fnSetViewports = Vt<SetViewportsFn>(context, 44);
        fnClearRtv = Vt<ClearRtvFn>(context, 50);
        fnSetLayout = Vt<SetInputLayoutFn>(context, 17);
        fnSetTopology = Vt<SetTopologyFn>(context, 24);
        fnSetVb = Vt<SetVertexBuffersFn>(context, 18);
        fnSetIb = Vt<SetIndexBufferFn>(context, 19);
        fnSetVs = Vt<SetShaderFn>(context, 11);
        fnSetPs = Vt<SetShaderFn>(context, 9);
        fnSetVsCb = Vt<SetConstBuffersFn>(context, 7);
        fnSetPsCb = Vt<SetConstBuffersFn>(context, 16);
        fnSetPsSrvs = Vt<SetSrvsArrayFn>(context, 8);
        fnSetPsSamplers = Vt<SetSamplersFn>(context, 10);
        fnSetRast = Vt<SetRasterizerStateFn>(context, 43);
        fnSetBlend = Vt<SetBlendStateFn>(context, 35);
        fnDrawIndexed = Vt<DrawIndexedFn>(context, 12);
        fnMap = Vt<MapFn>(context, 14);
        fnUnmap = Vt<UnmapFn>(context, 15);
        fnUpdateSubresource = Vt<UpdateSubresourceFn>(context, 48);
        fnPresent = Vt<PresentFn>(swapChain, 8);
    }

    private void CreatePipelineResources()
    {
        var vsBytes = ImmersiveBackdropShaders.VertexShader;
        var psBytes = ImmersiveBackdropShaders.PixelShader;
        var vsPin = GCHandle.Alloc(vsBytes, GCHandleType.Pinned);
        var psPin = GCHandle.Alloc(psBytes, GCHandleType.Pinned);
        var uvName = Marshal.StringToHGlobalAnsi("TEXCOORD");
        try
        {
            var vsPtr = vsPin.AddrOfPinnedObject();
            var vsSize = (nuint)vsBytes.Length;
            var psPtr = psPin.AddrOfPinnedObject();
            var psSize = (nuint)psBytes.Length;
            ThrowIfFailed(Vt<CreateVertexShaderFn>(device, 12)(device, vsPtr, vsSize, 0, out vertexShader), "CreateVertexShader");
            ThrowIfFailed(Vt<CreatePixelShaderFn>(device, 15)(device, psPtr, psSize, 0, out pixelShader), "CreatePixelShader");

            D3D11InputElementDesc[] elements = [new() { SemanticName = uvName, SemanticIndex = 0, Format = DxgiFormatR32G32Float, InputSlot = 0, AlignedByteOffset = 0 }];
            ThrowIfFailed(Vt<CreateInputLayoutFn>(device, 11)(device, elements, 1, vsPtr, vsSize, out inputLayout), "CreateInputLayout");
        }
        finally
        {
            Marshal.FreeHGlobal(uvName);
            psPin.Free();
            vsPin.Free();
        }

        uvBuffer = CreateImmutableBuffer(ImmersiveBackdropFlow.CreateStaticUvs(), BindVertexBuffer);
        indexBuffer = CreateImmutableBuffer(ImmersiveBackdropFlow.CreateIndices(), BindIndexBuffer);

        var cbDesc = new D3D11BufferDesc { ByteWidth = (uint)Marshal.SizeOf<LayerParams>(), Usage = UsageDynamic, BindFlags = BindConstantBuffer, CpuAccessFlags = CpuAccessWrite };
        ThrowIfFailed(Vt<CreateBufferFn>(device, 3)(device, ref cbDesc, 0, out constBuffer), "CreateBuffer(cb)");

        var empty = ImmersiveBackdropField.EmptyField();
        CreateFieldTexture(empty, out fieldFromTex, out fieldFromSrv);
        CreateFieldTexture(empty, out fieldToTex, out fieldToSrv);

        var blendDesc = new D3D11BlendDesc
        {
            RT0 = new D3D11RenderTargetBlendDesc
            {
                BlendEnable = 1,
                SrcBlend = 5, DestBlend = 6, BlendOp = 1,
                SrcBlendAlpha = 2, DestBlendAlpha = 1, BlendOpAlpha = 1,
                RenderTargetWriteMask = 0xF,
            },
        };
        ThrowIfFailed(Vt<CreateBlendStateFn>(device, 20)(device, ref blendDesc, out blendState), "CreateBlendState");

        var rastDesc = new D3D11RasterizerDesc { FillMode = 3, CullMode = 1, DepthClipEnable = 1 };
        ThrowIfFailed(Vt<CreateRasterizerStateFn>(device, 22)(device, ref rastDesc, out rasterizerState), "CreateRasterizerState");

        var sampDesc = new D3D11SamplerDesc
        {
            Filter = 0x15, AddressU = 3, AddressV = 3, AddressW = 3,
            ComparisonFunc = 1, MaxLOD = float.MaxValue,
        };
        ThrowIfFailed(Vt<CreateSamplerStateFn>(device, 23)(device, ref sampDesc, out samplerState), "CreateSamplerState");
    }

    private void CreateFieldTexture(byte[] initial, out nint tex, out nint srv)
    {
        var texDesc = new D3D11Texture2DDesc
        {
            Width = ImmersiveBackdropField.Side,
            Height = ImmersiveBackdropField.Side,
            MipLevels = 1,
            ArraySize = 1,
            Format = DxgiFormatR8G8B8A8Unorm,
            SampleDesc = new DxgiSampleDesc { Count = 1, Quality = 0 },
            Usage = UsageDefault,
            BindFlags = BindShaderResource,
        };
        var texPin = GCHandle.Alloc(initial, GCHandleType.Pinned);
        var initMem = Marshal.AllocHGlobal(Marshal.SizeOf<D3D11SubresourceData>());
        try
        {
            Marshal.StructureToPtr(new D3D11SubresourceData { SysMem = texPin.AddrOfPinnedObject(), SysMemPitch = ImmersiveBackdropField.Side * 4 }, initMem, false);
            ThrowIfFailed(Vt<CreateTexture2DFn>(device, 5)(device, ref texDesc, initMem, out tex), "CreateTexture2D");
        }
        finally
        {
            Marshal.FreeHGlobal(initMem);
            texPin.Free();
        }
        ThrowIfFailed(Vt<CreateSrvFn>(device, 7)(device, tex, 0, out srv), "CreateShaderResourceView");
    }

    private nint CreateImmutableBuffer<T>(T[] data, uint bindFlags) where T : struct
    {
        var desc = new D3D11BufferDesc { ByteWidth = (uint)(data.Length * Marshal.SizeOf<T>()), Usage = UsageImmutable, BindFlags = bindFlags };
        var pin = GCHandle.Alloc(data, GCHandleType.Pinned);
        var initMem = Marshal.AllocHGlobal(Marshal.SizeOf<D3D11SubresourceData>());
        try
        {
            Marshal.StructureToPtr(new D3D11SubresourceData { SysMem = pin.AddrOfPinnedObject() }, initMem, false);
            ThrowIfFailed(Vt<CreateBufferFn>(device, 3)(device, ref desc, initMem, out var buffer), "CreateImmutableBuffer");
            return buffer;
        }
        finally
        {
            Marshal.FreeHGlobal(initMem);
            pin.Free();
        }
    }

    private void CreateRenderTargetView()
    {
        SafeRelease(ref rtv);
        var iidTex = IidD3D11Texture2D;
        ThrowIfFailed(Vt<GetBufferFn>(swapChain, 9)(swapChain, 0, ref iidTex, out var backBuffer), "GetBuffer(0)");
        try { ThrowIfFailed(Vt<CreateRtvFn>(device, 9)(device, backBuffer, 0, out rtv), "CreateRenderTargetView"); }
        finally { SafeRelease(ref backBuffer); }
    }

    private bool ResizeSwapChain(int pxW, int pxH, double dipW, double dipH)
    {
        try
        {
            if (pxW != renderWidth || pxH != renderHeight)
            {
                nint nullRtv = 0;
                fnSetRtv!(context, 1, ref nullRtv, 0);
                SafeRelease(ref rtv);
                ThrowIfFailed(Vt<ResizeBuffersFn>(swapChain, 13)(swapChain, 2, (uint)pxW, (uint)pxH, DxgiFormatB8G8R8A8Unorm, DxgiSwapChainFlagFrameLatencyWaitableObject), "ResizeBuffers");
                renderWidth = pxW;
                renderHeight = pxH;
                CreateRenderTargetView();
            }

            lastDipWidth = dipW;
            lastDipHeight = dipH;
            ApplySwapChainScale(dipW, dipH, pxW, pxH);
            return true;
        }
        catch (Exception error)
        {
            PreviewLog.Write($"immersive D3D11 resize failed: {error.GetType().Name}: {error.Message}");
            Dispose();
            return false;
        }
    }

    private void ApplySwapChainScale(double dipW, double dipH, int pxW, int pxH)
    {
        if (swapChain2 == 0 || pxW <= 0 || pxH <= 0) return;
        // Overscan by 1 DIP so fractional DPI (125%/150%/175%) never exposes a 1px edge seam.
        var matrix = new DxgiMatrix3x2F { M11 = (float)((dipW + 1.0) / pxW), M22 = (float)((dipH + 1.0) / pxH) };
        ThrowIfFailed(Vt<SetMatrixTransformFn>(swapChain2, 34)(swapChain2, ref matrix), "SetMatrixTransform");
    }

    private void UploadTexture(nint texture, byte[] pixels)
    {
        var pin = GCHandle.Alloc(pixels, GCHandleType.Pinned);
        try { fnUpdateSubresource!(context, texture, 0, 0, pin.AddrOfPinnedObject(), ImmersiveBackdropField.Side * 4, 0); }
        finally { pin.Free(); }
    }

    private void UploadConstantBuffer(ref LayerParams value)
    {
        ThrowIfFailed(fnMap!(context, constBuffer, 0, MapWriteDiscard, 0, out var mapped), "Map constant buffer");
        try { Marshal.StructureToPtr(value, mapped.Data, false); }
        finally { fnUnmap!(context, constBuffer, 0); }
    }

    public void Dispose()
    {
        ready = false;
        if (frameLatencyHandle != 0)
        {
            try { CloseHandle(frameLatencyHandle); } catch { }
            frameLatencyHandle = 0;
        }
        SafeRelease(ref rtv);
        SafeRelease(ref swapChain2);
        SafeRelease(ref swapChain);
        SafeRelease(ref samplerState);
        SafeRelease(ref rasterizerState);
        SafeRelease(ref blendState);
        SafeRelease(ref fieldToSrv);
        SafeRelease(ref fieldToTex);
        SafeRelease(ref fieldFromSrv);
        SafeRelease(ref fieldFromTex);
        SafeRelease(ref inputLayout);
        SafeRelease(ref pixelShader);
        SafeRelease(ref vertexShader);
        SafeRelease(ref constBuffer);
        SafeRelease(ref indexBuffer);
        SafeRelease(ref uvBuffer);
        SafeRelease(ref context);
        SafeRelease(ref device);
        renderWidth = renderHeight = 0;
    }
}
