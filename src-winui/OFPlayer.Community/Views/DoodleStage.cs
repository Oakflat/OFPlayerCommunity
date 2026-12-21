using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using OFPlayer.WinUI.Core.MusicTools.Doodles;

namespace OFPlayer_WinUI.Views;

/// <summary>
/// Shows a doodle scene from ofplayer.org's kit on whole device pixels, in the app theme's palette.
/// A looping stage plays while it is on screen; a hover stage rests on its poster until made active.
/// Without Windows animation effects every stage shows its poster. The scene draws its own paper.
/// </summary>
internal sealed partial class DoodleStage : Grid
{
    private const double FrameRate = 30;
    // Stretch.None would show one bitmap pixel per DIP; filling a box of device pixels ÷ scale shows one per device pixel.
    private readonly Image image = new() { Stretch = Stretch.Fill, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
    private readonly DoodleCanvas canvas = new();
    private readonly Stopwatch clock = new();
    private DispatcherQueueTimer? timer;
    private WriteableBitmap? bitmap;
    private DoodleScene? scene;
    private bool active;
    private bool suspended;
    private bool inViewport = true;
    private long lastFrame = -1;

    public DoodleStage()
    {
        IsHitTestVisible = false;
        Children.Add(image);
        SizeChanged += (_, _) => Restage();
        ActualThemeChanged += (_, _) => Redraw();
        Loaded += (_, _) =>
        {
            if (XamlRoot is not null) XamlRoot.Changed += XamlRootChanged;
            Restage();
        };
        Unloaded += (_, _) =>
        {
            if (XamlRoot is not null) XamlRoot.Changed -= XamlRootChanged;
            Stop();
        };
        EffectiveViewportChanged += (_, args) =>
        {
            var visible = args.EffectiveViewport.Width > 0 && args.EffectiveViewport.Height > 0;
            if (visible == inViewport) return;
            inViewport = visible;
            Refresh();
        };
    }

    /// <summary>Device-independent pixels per unit, the website's sprite cell; 0 fits the core to the stage.</summary>
    public double Cell { get; set; }

    /// <summary>Where on the stage the core goes, in DIPs; empty for all of it. The paper still covers the stage.</summary>
    public Windows.Foundation.Rect CoreArea
    {
        get => coreArea;
        set
        {
            if (coreArea == value) return;
            coreArea = value;
            Restage();
        }
    }
    private Windows.Foundation.Rect coreArea = Windows.Foundation.Rect.Empty;

    /// <summary>Draws the paper without its dot grid, for a picture on a paper-coloured sticker.</summary>
    public bool Plain
    {
        get => !canvas.Dots;
        set { canvas.Dots = !value; Redraw(); }
    }

    /// <summary>Loops on its own (demos) rather than only while <see cref="Active"/> (card pictures).</summary>
    public bool Loops { get; set; }

    public DoodleScene? Scene
    {
        get => scene;
        set
        {
            if (ReferenceEquals(scene, value)) return;
            scene = value;
            clock.Restart();
            lastFrame = -1;
            Restage();
        }
    }

    /// <summary>Plays a hover stage from its first frame; inactive, it returns to its poster.</summary>
    public bool Active
    {
        get => active;
        set
        {
            if (active == value) return;
            active = value;
            clock.Restart();
            lastFrame = -1;
            Refresh();
        }
    }

    /// <summary>Set while the page or panel holding the stage is hidden.</summary>
    public bool Suspended
    {
        get => suspended;
        set
        {
            if (suspended == value) return;
            suspended = value;
            if (!value) clock.Restart();
            Refresh();
        }
    }

    private bool Moving => scene is not null && (Loops || active) && !suspended && inViewport && IsLoaded && Motion.Enabled &&
        XamlRoot?.IsHostVisible != false && bitmap is not null;

    private void XamlRootChanged(XamlRoot sender, XamlRootChangedEventArgs args) => Restage();

    private void Restage()
    {
        if (scene is null || XamlRoot is null || ActualWidth < 1 || ActualHeight < 1) { Stop(); return; }
        var scale = XamlRoot.RasterizationScale;
        var width = Math.Max(1, (int)Math.Round(ActualWidth * scale));
        var height = Math.Max(1, (int)Math.Round(ActualHeight * scale));
        var area = coreArea.IsEmpty || coreArea.Width <= 0 || coreArea.Height <= 0 ? new Windows.Foundation.Rect(0, 0, ActualWidth, ActualHeight) : coreArea;
        var (left, top) = ((int)Math.Round(area.X * scale), (int)Math.Round(area.Y * scale));
        var (areaWidth, areaHeight) = (Math.Max(1, (int)Math.Round(area.Width * scale)), Math.Max(1, (int)Math.Round(area.Height * scale)));
        var (unit, x, y) = Cell > 0
            ? Centered(areaWidth, areaHeight, Math.Max(1, (int)Math.Round(Cell * scale)))
            : DoodleCanvas.Fit(areaWidth, areaHeight, scene.CoreWidth, scene.CoreHeight);
        (x, y) = (x + left, y + top);
        if (bitmap is null || bitmap.PixelWidth != width || bitmap.PixelHeight != height)
        {
            bitmap = new WriteableBitmap(width, height);
            image.Source = bitmap;
        }
        // One bitmap pixel per device pixel, whatever the display scale.
        image.Width = width / scale;
        image.Height = height / scale;
        canvas.SetStage(width, height, unit, x, y);
        lastFrame = -1;
        Redraw();
        Refresh();

        (int, int, int) Centered(int w, int h, int u) => (u, (w - scene.CoreWidth * u) / 2, (h - scene.CoreHeight * u) / 2);
    }

    private void Refresh()
    {
        if (Moving)
        {
            if (timer is null)
            {
                timer = DispatcherQueue.CreateTimer();
                timer.Interval = TimeSpan.FromSeconds(1 / FrameRate);
                timer.IsRepeating = true;
                timer.Tick += (_, _) => Tick();
            }
            if (!timer.IsRunning) timer.Start();
        }
        else
        {
            Stop();
            Redraw();
        }
    }

    private void Stop() => timer?.Stop();

    // The stage takes its size from layout only. Measured by its picture, a stage that was once
    // wider would keep that width after its container shrinks.
    protected override Windows.Foundation.Size MeasureOverride(Windows.Foundation.Size availableSize)
    {
        image.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
        return new Windows.Foundation.Size(0, 0);
    }

    protected override Windows.Foundation.Size ArrangeOverride(Windows.Foundation.Size finalSize)
    {
        image.Arrange(new Windows.Foundation.Rect(0, 0, image.DesiredSize.Width, image.DesiredSize.Height));
        return finalSize;
    }

    private void Tick()
    {
        if (!Moving) { Refresh(); return; }
        var frame = (long)Math.Floor(clock.Elapsed.TotalSeconds * FrameRate);
        if (frame == lastFrame) return;
        lastFrame = frame;
        Draw(frame / FrameRate % scene!.Duration);
    }

    // The still: the poster, or the current frame while it moves.
    private void Redraw()
    {
        if (scene is null || bitmap is null) return;
        Draw(Moving ? clock.Elapsed.TotalSeconds % scene.Duration : scene.Poster);
    }

    private void Draw(double t)
    {
        if (scene is null || bitmap is null) return;
        canvas.Palette = ActualTheme == ElementTheme.Dark ? DoodlePalette.Dark : DoodlePalette.Light;
        scene.Render(canvas, t);
        // Scenes paint opaque paper first, so straight and premultiplied alpha agree.
        using (var stream = bitmap.PixelBuffer.AsStream())
            stream.Write(MemoryMarshal.AsBytes(canvas.Pixels.AsSpan()));
        bitmap.Invalidate();
    }
}
