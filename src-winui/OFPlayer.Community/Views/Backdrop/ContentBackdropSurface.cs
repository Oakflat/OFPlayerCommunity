using System.Diagnostics;
using System.Numerics;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using OFPlayer_WinUI.Services;

namespace OFPlayer_WinUI.Views.Backdrop;

/// <summary>The personal backdrop, composed in XAML so the pixels can participate in playback bar Acrylic.</summary>
public sealed class ContentBackdropSurface : Grid
{
    private sealed class Picture(BackdropImage image, int referenceWidth, float radius) : IDisposable
    {
        private readonly BackdropBlur blur = new();
        private BackdropTexture? source, rendered;
        private float renderedRadius = -1;

        public float Radius { get; set; } = radius;

        public Vector2 Placement(double width, double height) =>
            BackdropDevice.Placement(image.Width, image.Height, width, height, fill: true);

        public BackdropTexture GetTexture(BackdropDevice gpu)
        {
            source ??= gpu.Upload(image);
            if (rendered is null || MathF.Abs(renderedRadius - Radius) > 0.001f)
            {
                var sigma = Radius <= 0 ? 0f : MathF.Sqrt(Radius * (Radius + 1f)) * image.Width / Math.Min(referenceWidth, image.Width);
                rendered = blur.Render(gpu, source, sigma);
                renderedRadius = Radius;
            }
            return rendered;
        }

        public void Dispose()
        {
            blur.Dispose();
            source?.Dispose();
            source = rendered = null;
        }
    }

    private readonly ImageBrush brush = new() { Stretch = Stretch.Fill };
    private readonly DispatcherQueueTimer resizeTimer;
    private XamlRoot? root;
    private BackdropDevice? gpu;
    private BackdropImageSurface? surface;
    private BackdropTexture? target;
    private Picture? previous, current, pending;
    private long fadeStart;
    private double corner = 12;
    private bool dark, scheduled, layoutAnimating, sizeDirty;

    internal event Action? FrameReady;
    internal event Action? RenderFailed;

    public ContentBackdropSurface()
    {
        Background = brush;
        resizeTimer = DispatcherQueue.CreateTimer();
        resizeTimer.IsRepeating = false;
        resizeTimer.Interval = TimeSpan.FromMilliseconds(75);
        resizeTimer.Tick += (_, _) =>
        {
            if (layoutAnimating || !sizeDirty) return;
            sizeDirty = false;
            Invalidate();
        };

        Loaded += (_, _) =>
        {
            root = XamlRoot;
            if (root is not null) root.Changed += RootChanged;
            CompositionTarget.SurfaceContentsLost += SurfaceContentsLost;
            Invalidate();
        };
        Unloaded += (_, _) =>
        {
            resizeTimer.Stop();
            if (root is not null) root.Changed -= RootChanged;
            root = null;
            CompositionTarget.SurfaceContentsLost -= SurfaceContentsLost;
            Clear();
        };
        SizeChanged += (_, _) => OnSurfaceSizeChanged();
    }

    internal void SetLayoutAnimating(bool animating)
    {
        if (layoutAnimating == animating) return;
        layoutAnimating = animating;
        if (animating)
        {
            resizeTimer.Stop();
            return;
        }

        if (sizeDirty)
        {
            sizeDirty = false;
            Invalidate();
        }
    }

    private void OnSurfaceSizeChanged()
    {
        if (current is null) return;
        // First frame (no published GPU surface yet) draws immediately.
        if (surface is null || brush.ImageSource is null)
        {
            Invalidate();
            return;
        }

        // While sidebar width or window drag is animating, let DWM stretch the existing GPU
        // SurfaceImageSource at native refresh rate (0ms VRAM realloc / Flush), then re-crisp once settled.
        sizeDirty = true;
        if (layoutAnimating) return;
        resizeTimer.Stop();
        resizeTimer.Start();
    }

    internal void Show(BackdropImage image, int referenceWidth, float radius, bool darkMode)
    {
        var next = new Picture(image, referenceWidth, radius);
        dark = darkMode;
        if (previous is not null)
        {
            pending?.Dispose();
            pending = next;
        }
        else Advance(next);
        Invalidate();
    }

    internal void UpdateAppearance(float? radius, bool darkMode)
    {
        var newest = pending ?? current;
        if (dark == darkMode && (radius is null || (newest is not null && MathF.Abs(newest.Radius - radius.Value) <= 0.001f))) return;
        dark = darkMode;
        if (radius is float value && newest is not null) newest.Radius = value;
        Invalidate();
    }

    internal void CancelPending()
    {
        pending?.Dispose();
        pending = null;
    }

    internal void SetCornerRadius(double radius)
    {
        if (radius == corner) return;
        corner = radius;
        Invalidate();
    }

    private void RootChanged(XamlRoot sender, XamlRootChangedEventArgs args)
    {
        if (!sender.IsHostVisible) ReleaseDevice();
        Invalidate();
    }

    private void SurfaceContentsLost(object? sender, object args)
    {
        ReleaseDevice();
        Invalidate();
    }

    private void Advance(Picture next)
    {
        previous = current;
        current = next;
        fadeStart = Stopwatch.GetTimestamp();
    }

    private void Invalidate()
    {
        if (scheduled || current is null || root?.IsHostVisible != true || ActualWidth <= 0 || ActualHeight <= 0) return;
        scheduled = true;
        CompositionTarget.Rendering += Render;
    }

    private void Render(object? sender, object args)
    {
        Unschedule();
        if (current is null || root?.IsHostVisible != true || ActualWidth <= 0 || ActualHeight <= 0) return;
        var mix = 1f;
        if (previous is not null)
        {
            var time = Stopwatch.GetElapsedTime(fadeStart).TotalMilliseconds / Motion.SlowMs;
            if (time >= 1)
            {
                previous.Dispose();
                previous = null;
                if (pending is { } next)
                {
                    pending = null;
                    Advance(next);
                    mix = 0;
                }
            }
            else mix = Ease((float)time);
        }

        try
        {
            try { Draw(mix); }
            catch (Exception error) when (BackdropInterop.IsDeviceLost(error))
            {
                ReleaseDevice();
                Draw(mix);
            }
        }
        catch (Exception error)
        {
            PreviewLog.Write($"content backdrop render failed: {error.Message}");
            Clear();
            RenderFailed?.Invoke();
            return;
        }
        if (previous is not null) Invalidate();
    }

    private void Draw(float mix)
    {
        var scale = root!.RasterizationScale;
        var width = Math.Max(1, (int)Math.Round(ActualWidth * scale));
        var height = Math.Max(1, (int)Math.Round(ActualHeight * scale));
        gpu ??= new BackdropDevice();
        if (target?.Width != width || target.Height != height || surface is null)
        {
            brush.ImageSource = null;
            surface?.Dispose();
            surface = null;
            target?.Dispose();
            target = gpu.CreateTexture(width, height, sample: false);
            surface = new(gpu, width, height, opaque: false);
        }

        var input = current!.GetTexture(gpu);
        var old = previous?.GetTexture(gpu);
        var mapping = current.Placement(ActualWidth, ActualHeight);
        var oldMapping = previous?.Placement(ActualWidth, ActualHeight) ?? Vector2.One;
        var radius = (float)Math.Min(corner * scale, Math.Min(width, height));
        gpu.Composite(input, target.Target, width, height, mapping, old, oldMapping, mix, radius, dark);
        surface.Publish(gpu, target);
        if (brush.ImageSource != surface.Source)
        {
            brush.ImageSource = surface.Source;
            FrameReady?.Invoke();
        }
    }

    private static float Ease(float elapsed)
    {
        // Invert the X coordinate of the same cubic Bezier used by Motion.FadeIn.
        var (low, high) = (0f, 1f);
        var points = Motion.Decelerate;
        for (var i = 0; i < 12; i++)
        {
            var t = (low + high) / 2;
            if (Bezier(t, points.X, points.Z) < elapsed) low = t;
            else high = t;
        }
        return Bezier((low + high) / 2, points.Y, points.W);

        static float Bezier(float t, float p1, float p2) =>
            3 * (1 - t) * t * ((1 - t) * p1 + t * p2) + t * t * t;
    }

    private void Unschedule()
    {
        if (!scheduled) return;
        CompositionTarget.Rendering -= Render;
        scheduled = false;
    }

    private void ReleaseDevice()
    {
        brush.ImageSource = null;
        surface?.Dispose();
        surface = null;
        target?.Dispose();
        target = null;
        previous?.Dispose();
        current?.Dispose();
        gpu?.Dispose();
        gpu = null;
    }

    internal void Clear()
    {
        resizeTimer.Stop();
        sizeDirty = false;
        Unschedule();
        ReleaseDevice();
        CancelPending();
        current = previous = null;
    }
}
