namespace OFPlayer_WinUI.Views.Backdrop;

/// <summary>Reusable high-precision prefiltered downsample and alias-free separable Gaussian passes.</summary>
internal sealed class BackdropBlur : IDisposable
{
    // Exact standard deviation of the unit-spaced 9-tap bilinear Gaussian kernel in Backdrop.hlsl.
    private const float SinglePassSigma = 1.6894f;
    private const float TwoPassSigma = 2.3892f;
    // Variance contributed by the 4-tap bilinear 2x tent downsample ([1, 3, 3, 1] / 8).
    private const float DownsampleVariance = 0.75f;

    private readonly List<BackdropTexture> downsample = [];
    private BackdropTexture? horizontal, vertical;

    public BackdropTexture Render(BackdropDevice gpu, BackdropTexture source, float sigma)
    {
        if (sigma <= 0)
        {
            Dispose();
            return source;
        }

        // Prefiltered 2x downsampling keeps the remaining Gaussian tap spacing <= 1.0 texel
        // so bilinear taps never separate into comb-filter / fluted-glass stripes.
        int width = source.Width, height = source.Height, level = 0;
        var reduction = 1f;
        var targetVariance = sigma * sigma;
        var accumVariance = 0f;
        var input = source;

        while (Math.Max(width, height) > 64)
        {
            var remaining = MathF.Sqrt(MathF.Max(0f, targetVariance - accumVariance));
            if (remaining / reduction <= TwoPassSigma) break;

            var nextW = Math.Max(1, width / 2);
            var nextH = Math.Max(1, height / 2);
            if (nextW == width && nextH == height) break;

            if (level == downsample.Count) downsample.Add(gpu.CreateTexture(nextW, nextH, highPrecision: true));
            var next = downsample[level];
            if (next.Width != nextW || next.Height != nextH)
            {
                next.Dispose();
                downsample[level] = next = gpu.CreateTexture(nextW, nextH, highPrecision: true);
            }
            gpu.Downsample(input, next);
            accumVariance += DownsampleVariance * reduction * reduction;
            input = next;
            width = nextW;
            height = nextH;
            level++;
            reduction *= 2f;
        }
        while (downsample.Count > level)
        {
            downsample[^1].Dispose();
            downsample.RemoveAt(downsample.Count - 1);
        }

        var localSigma = MathF.Sqrt(MathF.Max(0f, targetVariance - accumVariance)) / reduction;
        if (localSigma <= 0.05f) return input;

        // Guarantee step <= 1.0 texel even at large radii on the minimum mip floor.
        var rounds = Math.Clamp((int)MathF.Ceiling((localSigma * localSigma) / (SinglePassSigma * SinglePassSigma)), 2, 10);
        var step = MathF.Min(1f, localSigma / (SinglePassSigma * MathF.Sqrt(rounds)));

        if (horizontal?.Width != width || horizontal.Height != height || vertical is null)
        {
            horizontal?.Dispose();
            vertical?.Dispose();
            vertical = null;
            horizontal = gpu.CreateTexture(width, height, highPrecision: true);
            vertical = gpu.CreateTexture(width, height, highPrecision: true);
        }

        var current = input;
        for (var r = 0; r < rounds; r++)
        {
            gpu.Blur(current, horizontal, step / width, 0);
            gpu.Blur(horizontal, vertical, 0, step / height);
            current = vertical;
        }
        return vertical;
    }

    public void Dispose()
    {
        foreach (var texture in downsample) texture.Dispose();
        downsample.Clear();
        horizontal?.Dispose();
        vertical?.Dispose();
        horizontal = vertical = null;
    }
}
