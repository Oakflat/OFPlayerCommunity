using System.Numerics;
using System.Runtime.InteropServices;
using static OFPlayer_WinUI.Views.Immersive.D3D11Interop;

namespace OFPlayer_WinUI.Views.Backdrop;

internal sealed record BackdropImage(byte[] Pixels, int Width, int Height);

/// <summary>A texture and its views, owned by a single UI-thread rendering pipeline.</summary>
internal sealed class BackdropTexture(int width, int height) : IDisposable
{
    public int Width { get; } = width;
    public int Height { get; } = height;
    public nint Resource, Sample, Target;

    public void Dispose()
    {
        SafeRelease(ref Target);
        SafeRelease(ref Sample);
        SafeRelease(ref Resource);
    }
}

/// <summary>Draws fullscreen D3D11 passes without allocating, reading back, or compiling shaders at runtime.</summary>
internal sealed class BackdropDevice : IDisposable
{
    private const uint BindRenderTarget = 0x20;
    private const uint FloatColorFormat = 10; // R16G16B16A16_FLOAT
    private static readonly uint[] FeatureLevels = [0xb000, 0xa100, 0xa000]; // D3D11, D3D10.1, D3D10
    private nint device, context, vertex, downsample, blur, composite, sampler, constants;
    private readonly nint[] textures = new nint[2];
    private readonly float[] data = new float[24];
    private GCHandle pinnedData;
    private readonly SetRenderTargetsFn targets;
    private readonly SetViewportsFn viewports;
    private readonly SetSrvsArrayFn resources;
    private readonly SetShaderFn pixelShader;
    private readonly UpdateSubresourceFn update;
    private readonly BackdropInterop.Draw draw;

    public nint Device => device;

    public BackdropDevice()
    {
        try
        {
            var result = CreateDevice(DriverTypeHardware);
            if (result < 0)
            {
                SafeRelease(ref context);
                SafeRelease(ref device);
                result = CreateDevice(DriverTypeWarp);
            }
            ThrowIfFailed(result, "D3D11CreateDevice");

            // Media Foundation and XAML may access the device from another thread.
            var multithread = BackdropInterop.Query(device, BackdropInterop.D3D11Multithread);
            try { Vt<BackdropInterop.SetMultithreadProtected>(multithread, 5)(multithread, 1); }
            finally { SafeRelease(ref multithread); }

            vertex = CreateShader(BackdropShaders.Fullscreen, isVertex: true);
            downsample = CreateShader(BackdropShaders.Downsample);
            blur = CreateShader(BackdropShaders.Blur);
            composite = CreateShader(BackdropShaders.Composite);
            var buffer = new D3D11BufferDesc { ByteWidth = (uint)(data.Length * sizeof(float)), BindFlags = BindConstantBuffer };
            ThrowIfFailed(Vt<CreateBufferFn>(device, 3)(device, ref buffer, 0, out constants), "CreateBuffer");
            var samplerDesc = new D3D11SamplerDesc
            {
                Filter = 0x15, // MIN_MAG_MIP_LINEAR
                AddressU = 3, AddressV = 3, AddressW = 3, // CLAMP
                ComparisonFunc = 1, MaxAnisotropy = 1, MaxLOD = float.MaxValue,
            };
            ThrowIfFailed(Vt<CreateSamplerStateFn>(device, 23)(device, ref samplerDesc, out sampler), "CreateSamplerState");

            targets = Vt<SetRenderTargetsFn>(context, 33);
            viewports = Vt<SetViewportsFn>(context, 44);
            resources = Vt<SetSrvsArrayFn>(context, 8);
            pixelShader = Vt<SetShaderFn>(context, 9);
            update = Vt<UpdateSubresourceFn>(context, 48);
            draw = Vt<BackdropInterop.Draw>(context, 13);
            Vt<SetTopologyFn>(context, 24)(context, PrimitiveTopologyTriangleList);
            Vt<SetShaderFn>(context, 11)(context, vertex, 0, 0);
            Vt<SetConstBuffersFn>(context, 16)(context, 0, 1, ref constants);
            Vt<SetSamplersFn>(context, 10)(context, 0, 1, ref sampler);
            pinnedData = GCHandle.Alloc(data, GCHandleType.Pinned);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private int CreateDevice(int driver) =>
        D3D11CreateDevice(0, driver, 0, D3D11CreateDeviceBgraSupport, FeatureLevels, (uint)FeatureLevels.Length, D3D11SdkVersion, out device, out _, out context);

    private nint CreateShader(ReadOnlySpan<byte> bytes, bool isVertex = false)
    {
        var handle = GCHandle.Alloc(bytes.ToArray(), GCHandleType.Pinned);
        try
        {
            var address = handle.AddrOfPinnedObject();
            var length = (nuint)bytes.Length;
            var result = isVertex
                ? Vt<CreateVertexShaderFn>(device, 12)(device, address, length, 0, out var shader)
                : Vt<CreatePixelShaderFn>(device, 15)(device, address, length, 0, out shader);
            ThrowIfFailed(result, "CreateShader");
            return shader;
        }
        finally { handle.Free(); }
    }

    public BackdropTexture CreateTexture(int width, int height, bool renderTarget = true, bool highPrecision = false,
        BackdropImage? image = null, bool sample = true)
    {
        var texture = new BackdropTexture(width, height);
        var desc = new D3D11Texture2DDesc
        {
            Width = (uint)width, Height = (uint)height, MipLevels = 1, ArraySize = 1,
            Format = highPrecision ? FloatColorFormat : DxgiFormatB8G8R8A8Unorm,
            SampleDesc = new() { Count = 1 },
            BindFlags = (sample ? BindShaderResource : 0) | (renderTarget ? BindRenderTarget : 0),
        };
        try
        {
            ThrowIfFailed(Vt<CreateTexture2DFn>(device, 5)(device, ref desc, 0, out texture.Resource), "CreateTexture2D");
            if (image is not null)
            {
                var bytes = GCHandle.Alloc(image.Pixels, GCHandleType.Pinned);
                try { update(context, texture.Resource, 0, 0, bytes.AddrOfPinnedObject(), (uint)width * 4, 0); }
                finally { bytes.Free(); }
            }
            if (sample)
                ThrowIfFailed(Vt<CreateSrvFn>(device, 7)(device, texture.Resource, 0, out texture.Sample), "CreateShaderResourceView");
            if (renderTarget) texture.Target = CreateTarget(texture.Resource);
            return texture;
        }
        catch
        {
            texture.Dispose();
            throw;
        }
    }

    public BackdropTexture Upload(BackdropImage image) => CreateTexture(image.Width, image.Height, renderTarget: false, image: image);

    internal nint CreateTarget(nint resource)
    {
        ThrowIfFailed(Vt<CreateRtvFn>(device, 9)(device, resource, 0, out var target), "CreateRenderTargetView");
        return target;
    }

    public void Clear(BackdropTexture target) => Vt<ClearRtvFn>(context, 50)(context, target.Target, [0, 0, 0, 0]);

    public void Downsample(BackdropTexture source, BackdropTexture target)
    {
        data[8] = 1f / source.Width;
        data[9] = 1f / source.Height;
        Render(downsample, source.Sample, 0, target.Target, target.Width, target.Height);
    }

    public void Blur(BackdropTexture source, BackdropTexture target, float stepX, float stepY)
    {
        data[8] = stepX;
        data[9] = stepY;
        Render(blur, source.Sample, 0, target.Target, target.Width, target.Height);
    }

    public void Composite(BackdropTexture current, nint target, int width, int height,
        Vector2 scale, BackdropTexture? previous = null, Vector2 previousScale = default,
        float transition = 1, float corner = 0, bool dark = false, bool opaque = false,
        float tint = 0, float cap = 1, Vector4 matte = default, bool overlay = false)
    {
        data[0] = scale.X;
        data[1] = scale.Y;
        data[2] = previousScale.X;
        data[3] = previousScale.Y;
        data[4] = corner;
        data[5] = transition;
        data[6] = dark ? 1 : 0;
        data[7] = opaque ? 1 : 0;
        data[10] = tint;
        data[11] = cap;
        data[12] = matte.X;
        data[13] = matte.Y;
        data[14] = matte.Z;
        data[15] = matte.W;
        data[16] = dark || tint > 0 ? 1 : 0;
        data[17] = overlay ? 1 : 0;
        Render(composite, current.Sample, previous?.Sample ?? 0, target, width, height);
    }

    public static Vector2 Placement(BackdropTexture image, double width, double height, bool fill) =>
        Placement(image.Width, image.Height, width, height, fill);

    public static Vector2 Placement(int imageWidth, int imageHeight, double width, double height, bool fill)
    {
        var sx = width / imageWidth;
        var sy = height / imageHeight;
        var scale = fill ? Math.Max(sx, sy) : Math.Min(sx, sy);
        return new((float)(sx / scale), (float)(sy / scale));
    }

    private void Render(nint shader, nint current, nint previous, nint target, int width, int height)
    {
        var viewport = new D3D11Viewport { Width = width, Height = height, MaxDepth = 1 };
        targets(context, 1, ref target, 0);
        viewports(context, 1, ref viewport);
        update(context, constants, 0, 0, pinnedData.AddrOfPinnedObject(), 0, 0);
        textures[0] = current;
        textures[1] = previous;
        resources(context, 0, 2, textures);
        pixelShader(context, shader, 0, 0);
        draw(context, 3, 0);
        // Unbind both sides before a following ping-pong pass or a swap-chain resize.
        textures[0] = textures[1] = target = 0;
        resources(context, 0, 2, textures);
        targets(context, 0, ref target, 0);
    }

    public void CopyToSurface(BackdropTexture source, nint surface, BackdropInterop.Point offset)
    {
        var texture = BackdropInterop.Query(surface, IidD3D11Texture2D);
        try
        {
            Vt<BackdropInterop.CopyRegion>(context, 46)(context, texture, 0, (uint)offset.X, (uint)offset.Y, 0,
                source.Resource, 0, 0);
            Vt<BackdropInterop.NoArgs>(context, 111)(context); // Flush before XAML submits EndDraw.
        }
        finally { SafeRelease(ref texture); }
    }

    public void CheckDevice() => ThrowIfFailed(Vt<BackdropInterop.NoArgsResult>(device, 39)(device), "GetDeviceRemovedReason");

    public void Dispose()
    {
        if (context != 0) Vt<BackdropInterop.NoArgs>(context, 110)(context); // ClearState
        SafeRelease(ref constants);
        SafeRelease(ref sampler);
        SafeRelease(ref composite);
        SafeRelease(ref blur);
        SafeRelease(ref downsample);
        SafeRelease(ref vertex);
        SafeRelease(ref context);
        SafeRelease(ref device);
        if (pinnedData.IsAllocated) pinnedData.Free();
    }
}

