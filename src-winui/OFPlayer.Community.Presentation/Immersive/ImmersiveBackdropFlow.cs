namespace OFPlayer.WinUI.Core.Immersive;

public readonly record struct BackdropLayer(double TurnSeconds, double StartTurn, double Scale, double Phase, float Alpha);

public static class ImmersiveBackdropFlow
{
    public const int Cells = 16;
    public const int GridStride = Cells + 1;
    public const int VertexCount = GridStride * GridStride;
    public const int FloatsCount = VertexCount * 2;
    public const int IndexCount = Cells * Cells * 6;
    public const int MaxRenderPixels = 1_000_000;
    public const double CrossfadeMs = 900.0;

    public static IReadOnlyList<BackdropLayer> Layers { get; } = Array.AsReadOnly<BackdropLayer>([
        new(120, 0, 1, 0, 1f),
        new(-80, 0.31, 1.25, 2.4, 0.4f),
    ]);

    private const double Swell = 0.075;
    private const double Ripple = 0.035;
    private const double Breath = 0.03;
    private const double Wander = 0.03;
    private const double Cover = 0.77;

    public static double Reach(BackdropLayer layer, double width, double height) =>
        double.Hypot(width, height) / 2 / Cover * layer.Scale;

    public static void ComputeVertices(BackdropLayer layer, double width, double height, double seconds, Span<float> outXy)
    {
        outXy = outXy[..FloatsCount];
        var reach = Reach(layer, width, height);
        var phase = layer.Phase;
        var breath = 1 + Breath * Math.Sin(Math.Tau * seconds / 41 + phase);
        var angle = Math.Tau * (layer.StartTurn + seconds / layer.TurnSeconds);
        var (sine, cosine) = Math.SinCos(angle);
        var centerX = width / 2 + reach * Wander * Math.Sin(Math.Tau * seconds / 37 + phase);
        var centerY = height / 2 + reach * Wander * Math.Cos(Math.Tau * seconds / 29 + phase);
        var swellX = Math.Tau * seconds / 19 + phase;
        var swellY = Math.Tau * seconds / 23 + phase * 0.6;
        var rippleX = -Math.Tau * seconds / 13 + phase * 1.7;
        var rippleY = Math.Tau * seconds / 17 + phase * 2.3;
        var i = 0;
        for (var row = 0; row < GridStride; row++)
        {
            var v = row * 2.0 / Cells - 1;
            for (var column = 0; column < GridStride; column++)
            {
                var u = column * 2.0 / Cells - 1;
                var x = u * breath +
                    Swell * Math.Sin(Math.PI * (0.9 * v + 0.6 * u) + swellX) +
                    Ripple * Math.Sin(Math.PI * (1.7 * v - 0.4 * u) + rippleX);
                var y = v * breath +
                    Swell * Math.Cos(Math.PI * (0.8 * u - 0.5 * v) + swellY) +
                    Ripple * Math.Sin(Math.PI * (1.5 * u + 0.7 * v) + rippleY);
                outXy[i++] = (float)(centerX + (x * cosine - y * sine) * reach);
                outXy[i++] = (float)(centerY + (x * sine + y * cosine) * reach);
            }
        }
    }

    public static float[] CreateStaticUvs()
    {
        var uv = new float[FloatsCount];
        var i = 0;
        for (var row = 0; row < GridStride; row++)
        {
            for (var column = 0; column < GridStride; column++)
            {
                uv[i++] = (float)column / Cells;
                uv[i++] = (float)row / Cells;
            }
        }
        return uv;
    }

    public static ushort[] CreateIndices()
    {
        var indices = new ushort[IndexCount];
        var i = 0;
        for (var row = 0; row < Cells; row++)
        {
            for (var column = 0; column < Cells; column++)
            {
                var corner = row * GridStride + column;
                indices[i++] = (ushort)corner;
                indices[i++] = (ushort)(corner + 1);
                indices[i++] = (ushort)(corner + GridStride);
                indices[i++] = (ushort)(corner + 1);
                indices[i++] = (ushort)(corner + GridStride + 1);
                indices[i++] = (ushort)(corner + GridStride);
            }
        }
        return indices;
    }

    /// <summary>Returns physical pixel dimensions, or zero dimensions for an unavailable viewport.</summary>
    public static (int Width, int Height) ComputeRenderSize(double dipWidth, double dipHeight, double dpiScale)
    {
        if (!double.IsFinite(dipWidth) || !double.IsFinite(dipHeight) || dipWidth <= 0 || dipHeight <= 0)
            return (0, 0);
        if (!double.IsFinite(dpiScale) || dpiScale <= 0)
            dpiScale = 1;

        var area = dipWidth * dipHeight;
        var pixelLimitScale = double.IsPositiveInfinity(area)
            ? Math.Sqrt(MaxRenderPixels) / Math.Sqrt(dipWidth) / Math.Sqrt(dipHeight)
            : Math.Sqrt(MaxRenderPixels / area);
        var scale = Math.Min(dpiScale, pixelLimitScale);
        var width = ToPixels(dipWidth * scale);
        var height = ToPixels(dipHeight * scale);

        // Rounding each dimension independently can put the rounded area over the limit.
        if ((long)width * height > MaxRenderPixels)
        {
            if (width >= height)
                width = MaxRenderPixels / height;
            else
                height = MaxRenderPixels / width;
        }
        return (width, height);
    }

    private static int ToPixels(double size) =>
        (int)Math.Clamp(Math.Round(size, MidpointRounding.AwayFromZero), 1, MaxRenderPixels);
}

public sealed class ImmersiveFlowClock
{
    private const double EaseSeconds = 0.7;
    private const double Rest = 0.01;
    private double _pace;

    public double Seconds { get; private set; }

    public bool Advance(double elapsedSeconds, bool moving)
    {
        var step = Math.Clamp(elapsedSeconds, 0, 0.1);
        _pace += ((moving ? 1 : 0) - _pace) * (1 - Math.Exp(-step / EaseSeconds));
        if (!moving && _pace <= Rest)
            _pace = 0;
        Seconds += step * _pace;
        return moving || _pace > 0;
    }
}

/// <summary>Owns the displayed pixels and clock for one immersive backdrop.</summary>
public sealed class ImmersiveBackdropState
{
    private readonly byte[] _empty = ImmersiveBackdropField.EmptyField();
    private readonly byte[] _pixels = ImmersiveBackdropField.EmptyField();
    private readonly byte[] _mixed = new byte[ImmersiveBackdropField.ByteLength];
    private readonly ImmersiveFlowClock _clock = new();
    private byte[]? _target;
    private byte[]? _from;
    private double? _fadeStart;
    private double? _lastFrame;

    /// <summary>Borrowed pixels for upload. Consume synchronously and treat as read-only.</summary>
    public byte[]? CurrentField { get; private set; }
    public double FlowSeconds => _clock.Seconds;
    public long FieldVersion { get; private set; }

    /// <summary>Shows a field. Treat a submitted array as immutable while it is the target.</summary>
    public void Show(byte[]? field, bool animate)
    {
        if (field is not null && field.Length != ImmersiveBackdropField.ByteLength)
            throw new ArgumentException("Invalid backdrop field length.", nameof(field));

        if (!ReferenceEquals(field, _target))
        {
            _target = field;
            if (animate)
            {
                _from = (byte[])_pixels.Clone();
                _fadeStart = null;
            }
        }
        if (!animate)
            Settle();
    }

    public void Settle()
    {
        _from = null;
        _fadeStart = null;
        Present(_target ?? _empty, _target is not null);
    }

    public bool Frame(double timestampMs, bool flowing)
    {
        var elapsed = _lastFrame is { } last ? (timestampMs - last) / 1000 : 0;
        _lastFrame = timestampMs;
        if (_from is { } from)
        {
            _fadeStart ??= timestampMs;
            var fraction = (timestampMs - _fadeStart.Value) / ImmersiveBackdropFlow.CrossfadeMs;
            if (fraction < 1)
            {
                ImmersiveBackdropField.MixFields(from, _target ?? _empty, fraction, _mixed);
                Present(_mixed, hasField: true);
            }
            else
            {
                Settle();
            }
        }
        var moving = _clock.Advance(elapsed, flowing);
        return _from is not null || moving;
    }

    private void Present(byte[] pixels, bool hasField)
    {
        var pixelsChanged = !_pixels.AsSpan().SequenceEqual(pixels);
        if (pixelsChanged)
            pixels.CopyTo(_pixels, 0);
        if (pixelsChanged || hasField != (CurrentField is not null))
            FieldVersion++;
        CurrentField = hasField ? _pixels : null;
    }
}
