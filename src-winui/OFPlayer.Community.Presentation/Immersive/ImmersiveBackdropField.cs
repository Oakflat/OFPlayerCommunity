namespace OFPlayer.WinUI.Core.Immersive;

/// <summary>Builds the blurred, opaque RGBA texture used by the immersive backdrop.</summary>
public static class ImmersiveBackdropField
{
    public const int Side = 128;
    public const int ByteLength = Side * Side * 4;
    public static ReadOnlySpan<byte> BareGroundRgba => [15, 17, 21, 255];

    private const double BlurShare = 0.04;
    private const double Saturation = 1.2;
    private const double ScrimAlpha = 0.58;
    private const double Knee = 88;
    private const double Rolloff = 0.35;
    private static readonly float[] Kernel = CreateGaussian(BlurShare * Side);

    public static byte[] EmptyField()
    {
        var field = new byte[ByteLength];
        for (var at = 0; at < field.Length; at += 4)
            BareGroundRgba.CopyTo(field.AsSpan(at, 4));
        return field;
    }

    /// <summary>Renders 128 × 128 straight-alpha RGBA8 pixels.</summary>
    public static byte[] RenderFieldRgba(ReadOnlySpan<byte> rgba) => Render(rgba, 0, 2);

    /// <summary>Renders 128 × 128 WIC BGRA8 straight-alpha pixels into RGBA8.</summary>
    public static byte[] RenderFieldBgra(ReadOnlySpan<byte> bgra) => Render(bgra, 2, 0);

    private static byte[] Render(ReadOnlySpan<byte> cover, int redOffset, int blueOffset)
    {
        if (cover.Length != ByteLength)
            throw new ArgumentException($"Cover must be {Side} × {Side} pixels.", nameof(cover));

        const int count = Side * Side;
        var red = new float[count];
        var green = new float[count];
        var blue = new float[count];
        for (var i = 0; i < count; i++)
        {
            var at = i * 4;
            var alpha = cover[at + 3] / 255.0;
            red[i] = (float)(cover[at + redOffset] * alpha + 11 * (1 - alpha));
            green[i] = (float)(cover[at + 1] * alpha + 11 * (1 - alpha));
            blue[i] = (float)(cover[at + blueOffset] * alpha + 15 * (1 - alpha));
        }

        var scratch = new float[count];
        foreach (var channel in new[] { red, green, blue })
        {
            Blur(channel, scratch, 1, Side);
            Blur(scratch, channel, Side, 1);
        }

        var field = new byte[ByteLength];
        for (var i = 0; i < count; i++)
        {
            var gray = 0.213 * red[i] + 0.715 * green[i] + 0.072 * blue[i];
            Finish(
                Math.Clamp(gray + (red[i] - gray) * Saturation, 0, 255),
                Math.Clamp(gray + (green[i] - gray) * Saturation, 0, 255),
                Math.Clamp(gray + (blue[i] - gray) * Saturation, 0, 255),
                field,
                i * 4);
        }
        return field;
    }

    public static void MixFields(ReadOnlySpan<byte> from, ReadOnlySpan<byte> to, double fraction, Span<byte> into)
    {
        from = from[..into.Length];
        to = to[..into.Length];
        if (double.IsNaN(fraction))
        {
            into.Clear();
            return;
        }

        var t = (int)Math.Round(Math.Clamp(fraction, 0, 1) * 256, MidpointRounding.AwayFromZero);
        var s = 256 - t;
        for (var i = 0; i < into.Length; i++)
            into[i] = (byte)((from[i] * s + to[i] * t) >> 8);
    }

    private static float[] CreateGaussian(double sigma)
    {
        var radius = (int)Math.Ceiling(sigma * 3);
        var kernel = new float[radius * 2 + 1];
        var sum = 0.0;
        for (var i = 0; i < kernel.Length; i++)
        {
            var distance = (i - radius) / sigma;
            kernel[i] = (float)Math.Exp(-0.5 * (distance * distance));
            sum += kernel[i];
        }
        for (var i = 0; i < kernel.Length; i++)
            kernel[i] = (float)(kernel[i] / sum);
        return kernel;
    }

    private static void Blur(float[] source, float[] target, int step, int lineStep)
    {
        var radius = Kernel.Length / 2;
        for (var line = 0; line < Side; line++)
        {
            var start = line * lineStep;
            for (var at = 0; at < Side; at++)
            {
                // The web arrays store single-precision values but accumulate in doubles.
                var sum = 0.0;
                for (var k = 0; k < Kernel.Length; k++)
                {
                    var from = Math.Clamp(at + k - radius, 0, Side - 1);
                    sum += (double)source[start + from * step] * Kernel[k];
                }
                target[start + at * step] = (float)sum;
            }
        }
    }

    private static void Finish(double red, double green, double blue, Span<byte> field, int at)
    {
        red = red * (1 - ScrimAlpha) + 18 * ScrimAlpha;
        green = green * (1 - ScrimAlpha) + 22 * ScrimAlpha;
        blue = blue * (1 - ScrimAlpha) + 26 * ScrimAlpha;
        var light = 0.2126 * red + 0.7152 * green + 0.0722 * blue;
        if (light > Knee)
        {
            var scale = (Knee + (light - Knee) * Rolloff) / light;
            red *= scale;
            green *= scale;
            blue *= scale;
        }
        field[at] = ToClampedByte(red);
        field[at + 1] = ToClampedByte(green);
        field[at + 2] = ToClampedByte(blue);
        field[at + 3] = 255;
    }

    private static byte ToClampedByte(double value) =>
        (byte)Math.Clamp((int)Math.Round(value, MidpointRounding.ToEven), 0, 255);
}
