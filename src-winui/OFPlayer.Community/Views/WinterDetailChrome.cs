using System.Globalization;
using System.Text;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Shapes;
using OFPlayer_WinUI.ViewModels;
using Windows.Foundation;
using Windows.UI;
using Path = Microsoft.UI.Xaml.Shapes.Path;

namespace OFPlayer_WinUI.Views;

/// <summary>
/// Shared lifecycle base for subtle seasonal winter micro-ornaments (snow caps, corner frost
/// filigree, and quiet falling snow specks). Automatically follows <see cref="MainViewModel.IsChristmasThemeActive"/>,
/// respects High Contrast, and never intercepts pointer or narrator input.
/// </summary>
public abstract partial class WinterOrnamentCanvas : Canvas
{
    protected static readonly Windows.UI.ViewManagement.AccessibilitySettings Accessibility = new();
    private MainViewModel? boundModel;
    private DispatcherQueueTimer? resizeRedrawTimer;
    private bool isLoaded;
    private bool suspended;

    protected WinterOrnamentCanvas()
    {
        IsHitTestVisible = false;
        AutomationProperties.SetAccessibilityView(this, AccessibilityView.Raw);
        Visibility = Visibility.Collapsed;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        ActualThemeChanged += (_, _) => { if (isLoaded && Visibility == Visibility.Visible) Redraw(); };
        SizeChanged += OnCanvasSizeChanged;
    }

    private void OnCanvasSizeChanged(object sender, SizeChangedEventArgs args)
    {
        if (!isLoaded || Visibility != Visibility.Visible) return;
        if (Children.Count == 0)
        {
            Redraw();
            return;
        }
        // Fast GPU transform/clip tracking while resizing (e.g. sidebar collapse/expand),
        // deferring full XAML path/storyboard reconstruction until size settles.
        OnResizing();
        if (resizeRedrawTimer is null)
        {
            resizeRedrawTimer = DispatcherQueue.CreateTimer();
            resizeRedrawTimer.IsRepeating = false;
            resizeRedrawTimer.Interval = TimeSpan.FromMilliseconds(110);
            resizeRedrawTimer.Tick += (_, _) => { if (isLoaded && Visibility == Visibility.Visible) Redraw(); };
        }
        resizeRedrawTimer.Stop();
        resizeRedrawTimer.Start();
    }

    protected virtual void OnResizing() { }

    public void SetSuspended(bool value)
    {
        if (suspended == value) return;
        suspended = value;
        if (isLoaded) RefreshActivation();
    }

    protected bool Dark => ActualTheme == ElementTheme.Dark;

    protected bool ShouldDisplay =>
        isLoaded && !suspended && !Accessibility.HighContrast && (boundModel ?? MainViewModel.Active)?.IsChristmasThemeActive == true;

    private void OnLoaded(object sender, RoutedEventArgs args)
    {
        isLoaded = true;
        AttachModel(MainViewModel.Active);
        RefreshActivation();
    }

    private void OnUnloaded(object sender, RoutedEventArgs args)
    {
        isLoaded = false;
        DetachModel();
        DetachParentInteraction();
        Deactivate();
    }

    protected void RefreshActivation()
    {
        var show = ShouldDisplay;
        Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (show)
        {
            Redraw();
            OnActivated();
        }
        else Deactivate();
    }

    private void Deactivate()
    {
        resizeRedrawTimer?.Stop();
        StopTransient();
        OnDeactivated();
    }

    protected abstract void Redraw();

    protected virtual void OnDeactivated() { }

    protected static Geometry ParsePath(string data) =>
        (Geometry)XamlBindingHelper.ConvertValue(typeof(Geometry), "F1 " + data);

    protected static Color Argb(byte a, byte r, byte g, byte b) => Color.FromArgb(a, r, g, b);

    /// <summary>A filled ornament shape authored through <see cref="WinterPathPen"/>.</summary>
    internal static Path FillPath(WinterPathPen pen, Brush fill) => new() { Data = ParsePath(pen.ToString()), Fill = fill };

    /// <summary>A round-capped, round-joined ornament stroke authored through <see cref="WinterPathPen"/>.</summary>
    internal static Path StrokePath(WinterPathPen pen, Color color, double thickness) => new()
    {
        Data = ParsePath(pen.ToString()),
        Stroke = new SolidColorBrush(color),
        StrokeThickness = thickness,
        StrokeStartLineCap = PenLineCap.Round,
        StrokeEndLineCap = PenLineCap.Round,
        StrokeLineJoin = PenLineJoin.Round,
    };
}

/// <summary>
/// A delicate sculpted snowbank ridge resting gently along the top edge of a button, search box,
/// segmented switch or playback bar. Uses soft glacier-blue underside shading so white snow reads
/// crisply on both light and dark Fluent surfaces.
/// </summary>
public sealed partial class WinterSnowCap : WinterOrnamentCanvas
{
    public double RidgeHeight { get; set; } = 5.5;
    public double CornerInset { get; set; } = 8;
    public int Seed { get; set; } = 1;
    public bool Arched { get; set; }

    private (double Width, double Height, bool Dark)? lastDrawn;
    private double drawnWidth;

    protected override void OnResizing()
    {
        if (drawnWidth > 0 && ActualWidth > 0)
            depthScale.ScaleX = ActualWidth / drawnWidth;
    }

    protected override void Redraw()
    {
        var width = ActualWidth > 0 ? ActualWidth : (double.IsNaN(Width) ? 0 : Width);
        var height = ActualHeight > 0 ? ActualHeight : (double.IsNaN(Height) ? RidgeHeight + 2 : Height);
        if (width < 12 || height < 2) return;

        var dark = Dark;
        var key = (Math.Round(width, 1), Math.Round(height, 1), dark);
        if (lastDrawn == key && Children.Count > 0)
        {
            depthScale.ScaleX = 1.0;
            return;
        }
        lastDrawn = key;
        drawnWidth = width;
        depthScale.ScaleX = 1.0;
        Children.Clear();

        var inset = Math.Min(CornerInset, width * 0.24);
        var span = width - inset * 2;
        if (span < 6) return;

        var maxPeak = Math.Min(RidgeHeight, height - 1);
        var baseline = height;
        var steps = Math.Clamp((int)Math.Ceiling(span / 4.0), 10, 140);
        var seed = Seed * 1.731;

        var topPoints = new Point[steps + 1];
        for (var i = 0; i <= steps; i++)
        {
            var t = (double)i / steps;
            var x = inset + t * span;
            // Taper smoothly to zero at both rounded corners.
            var envelope = Math.Pow(Math.Sin(t * Math.PI), Arched ? 0.58 : 0.34);
            var ripple = Arched
                ? 0.80 + 0.14 * Math.Sin(t * Math.PI * 3 + seed) + 0.06 * Math.Cos(t * Math.PI * 5 + seed * 1.7)
                : 0.62
                  + 0.21 * Math.Sin(x * 0.044 + seed)
                  + 0.11 * Math.Sin(x * 0.118 + seed * 2.13)
                  + 0.06 * Math.Cos(x * 0.275 + seed * 3.41);
            var y = baseline - Math.Max(0.2, maxPeak * envelope * Math.Clamp(ripple, 0.38, 1.0));
            topPoints[i] = new Point(x, y);
        }

        // Slight dip at the center of an arched cap makes circular buttons look naturally crowned.
        double BottomY(double t) => Arched
            ? baseline - Math.Sin(t * Math.PI) * Math.Min(2.8, maxPeak * 0.65)
            : baseline;

        // 1. Main snow ridge fill (cool ice-blue shadow underneath -> crisp snow white crest).
        // The whole ridge sits in a bottom-anchored host so playback can thicken it upward, unclipped.
        depthScale.CenterY = baseline;
        var host = new Canvas { Width = width, Height = height, IsHitTestVisible = false, RenderTransform = depthScale };
        var bodyPath = BuildClosedRidge(topPoints, inset, span, BottomY, offsetY: 0);
        var bodyBrush = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(0, 1),
        };
        if (dark)
        {
            bodyBrush.GradientStops.Add(new GradientStop { Color = Argb(228, 242, 248, 255), Offset = 0.0 });
            bodyBrush.GradientStops.Add(new GradientStop { Color = Argb(206, 198, 222, 244), Offset = 0.60 });
            bodyBrush.GradientStops.Add(new GradientStop { Color = Argb(176, 142, 180, 214), Offset = 1.0 });
        }
        else
        {
            bodyBrush.GradientStops.Add(new GradientStop { Color = Argb(246, 250, 253, 255), Offset = 0.0 });
            bodyBrush.GradientStops.Add(new GradientStop { Color = Argb(232, 214, 233, 248), Offset = 0.56 });
            bodyBrush.GradientStops.Add(new GradientStop { Color = Argb(220, 174, 207, 235), Offset = 1.0 });
        }
        var body = new Path
        {
            Data = ParsePath(bodyPath),
            Fill = bodyBrush,
        };
        host.Children.Add(body);

        // 2. Soft snow powder highlight along the upper crest.
        var crestPoints = new Point[topPoints.Length];
        for (var i = 0; i < topPoints.Length; i++)
        {
            var t = (double)i / steps;
            var drop = Math.Min(1.6, (BottomY(t) - topPoints[i].Y) * 0.45);
            crestPoints[i] = new Point(topPoints[i].X, topPoints[i].Y + drop);
        }
        var crestPath = BuildBand(topPoints, crestPoints);
        host.Children.Add(new Path
        {
            Data = ParsePath(crestPath),
            Fill = new SolidColorBrush(dark ? Argb(145, 255, 255, 255) : Argb(215, 255, 255, 255)),
        });

        // 3. Crisp whisper-thin upper frost rim so the organic contour stays unmistakable on pure white glass.
        var rimBuilder = new StringBuilder();
        for (var i = 0; i < topPoints.Length; i++)
        {
            rimBuilder.Append(i == 0 ? 'M' : 'L');
            rimBuilder.Append(Fmt(topPoints[i].X)).Append(' ').Append(Fmt(topPoints[i].Y));
        }
        host.Children.Add(new Path
        {
            Data = ParsePath(rimBuilder.ToString()),
            Stroke = new SolidColorBrush(dark ? Argb(135, 225, 241, 255) : Argb(150, 134, 180, 220)),
            StrokeThickness = 0.8,
            StrokeLineJoin = PenLineJoin.Round,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
        });
        Children.Add(host);
    }

    private static string BuildClosedRidge(Point[] top, double inset, double span, Func<double, double> bottomY, double offsetY)
    {
        var sb = new StringBuilder(top.Length * 14);
        sb.Append('M').Append(Fmt(inset)).Append(' ').Append(Fmt(bottomY(0)));
        for (var i = 0; i < top.Length; i++)
            sb.Append('L').Append(Fmt(top[i].X)).Append(' ').Append(Fmt(top[i].Y + offsetY));
        for (var i = top.Length - 1; i >= 0; i--)
        {
            var t = (double)i / (top.Length - 1);
            sb.Append('L').Append(Fmt(inset + t * span)).Append(' ').Append(Fmt(bottomY(t)));
        }
        sb.Append('Z');
        return sb.ToString();
    }

    private static string BuildBand(Point[] upper, Point[] lower)
    {
        var sb = new StringBuilder(upper.Length * 24);
        for (var i = 0; i < upper.Length; i++)
        {
            sb.Append(i == 0 ? 'M' : 'L').Append(Fmt(upper[i].X)).Append(' ').Append(Fmt(upper[i].Y));
        }
        for (var i = lower.Length - 1; i >= 0; i--)
        {
            sb.Append('L').Append(Fmt(lower[i].X)).Append(' ').Append(Fmt(lower[i].Y));
        }
        sb.Append('Z');
        return sb.ToString();
    }

    private static string Fmt(double v) => Math.Round(v, 2).ToString(CultureInfo.InvariantCulture);
}

/// <summary>
/// Whisper-thin crystalline ice dendrites tucked cleanly inside a container corner, fading out
/// softly before ever reaching interior text or buttons.
/// </summary>
public sealed partial class WinterCornerFrost : WinterOrnamentCanvas
{
    public string Placement { get; set; } = "TopRight";
    public double FrostScale { get; set; } = 1.0;

    private (double Width, double Height, bool Dark, string Placement)? lastDrawn;

    protected override void Redraw()
    {
        var width = ActualWidth > 0 ? ActualWidth : (double.IsNaN(Width) ? 68 : Width);
        var height = ActualHeight > 0 ? ActualHeight : (double.IsNaN(Height) ? 48 : Height);
        if (width < 12 || height < 12) return;

        var dark = Dark;
        var key = (Math.Round(width, 1), Math.Round(height, 1), dark, Placement);
        if (lastDrawn == key && Children.Count > 0) return;
        lastDrawn = key;
        Children.Clear();
        Clip = new RectangleGeometry { Rect = new Rect(0, 0, width, height) };

        var right = Placement.Contains("Right", StringComparison.OrdinalIgnoreCase);
        var bottom = Placement.Contains("Bottom", StringComparison.OrdinalIgnoreCase);
        var ox = right ? width : 0;
        var oy = bottom ? height : 0;
        var dx = right ? -1.0 : 1.0;
        var dy = bottom ? -1.0 : 1.0;
        var centerRel = new Point(right ? 1 : 0, bottom ? 1 : 0);

        // 1. Whisper-soft icy corner mist wash.
        var mistBrush = new RadialGradientBrush
        {
            MappingMode = BrushMappingMode.RelativeToBoundingBox,
            Center = centerRel,
            GradientOrigin = centerRel,
            RadiusX = 0.96,
            RadiusY = 0.96,
        };
        if (dark)
        {
            mistBrush.GradientStops.Add(new GradientStop { Color = Argb(38, 198, 228, 255), Offset = 0.0 });
            mistBrush.GradientStops.Add(new GradientStop { Color = Argb(14, 168, 210, 248), Offset = 0.48 });
            mistBrush.GradientStops.Add(new GradientStop { Color = Argb(0, 168, 210, 248), Offset = 1.0 });
        }
        else
        {
            mistBrush.GradientStops.Add(new GradientStop { Color = Argb(52, 140, 194, 238), Offset = 0.0 });
            mistBrush.GradientStops.Add(new GradientStop { Color = Argb(18, 162, 206, 242), Offset = 0.50 });
            mistBrush.GradientStops.Add(new GradientStop { Color = Argb(0, 162, 206, 242), Offset = 1.0 });
        }
        Children.Add(new Rectangle
        {
            Width = width,
            Height = height,
            Fill = mistBrush,
        });

        // 2. Procedural branching ice-crystal dendrites radiating gently from the corner.
        var stems = new StringBuilder(512);
        var barbs = new StringBuilder(1400);
        var glints = new StringBuilder(256);

        (double AngleDeg, double ReachFrac, int Branches)[] rays =
        [
            (7, 0.90, 4),
            (19, 0.72, 3),
            (32, 0.94, 4),
            (46, 0.70, 3),
            (60, 0.86, 4),
            (74, 0.74, 3),
            (84, 0.62, 2),
        ];

        var reachX = width * 0.92 * FrostScale;
        var reachY = height * 0.92 * FrostScale;

        foreach (var (angleDeg, reachFrac, branches) in rays)
        {
            var rad = angleDeg * Math.PI / 180.0;
            var vx = Math.Cos(rad) * dx;
            var vy = Math.Sin(rad) * dy;
            var len = Math.Min(
                Math.Abs(vx) > 0.05 ? reachX / Math.Abs(vx) : reachY,
                Math.Abs(vy) > 0.05 ? reachY / Math.Abs(vy) : reachX) * reachFrac;

            var ex = ox + vx * len;
            var ey = oy + vy * len;
            stems.Append('M').Append(Fmt(ox)).Append(' ').Append(Fmt(oy))
                .Append('L').Append(Fmt(ex)).Append(' ').Append(Fmt(ey));

            for (var b = 1; b <= branches; b++)
            {
                var frac = 0.22 + 0.62 * b / (branches + 0.4);
                var bx = ox + vx * len * frac;
                var by = oy + vy * len * frac;
                var barbLen = len * (0.28 - 0.14 * frac);
                foreach (var sign in new[] { -1.0, 1.0 })
                {
                    var brad = rad + sign * 0.68; // ~39° frost fern angle
                    var bvx = Math.Cos(brad) * dx;
                    var bvy = Math.Sin(brad) * dy;
                    var btx = bx + bvx * barbLen;
                    var bty = by + bvy * barbLen;
                    barbs.Append('M').Append(Fmt(bx)).Append(' ').Append(Fmt(by))
                        .Append('L').Append(Fmt(btx)).Append(' ').Append(Fmt(bty));

                    // Delicate micro-feathers on inner crystal branches for lace-like frost texture.
                    if (b <= 2 && barbLen > 5.5)
                    {
                        var mx = bx + bvx * barbLen * 0.52;
                        var my = by + bvy * barbLen * 0.52;
                        var twigLen = barbLen * 0.42;
                        var trad = brad + sign * 0.55;
                        barbs.Append('M').Append(Fmt(mx)).Append(' ').Append(Fmt(my))
                            .Append('L').Append(Fmt(mx + Math.Cos(trad) * dx * twigLen)).Append(' ')
                            .Append(Fmt(my + Math.Sin(trad) * dy * twigLen));
                    }
                }
            }

            // Tiny crystal pinpoint near the inner half of each ray.
            var gx = ox + vx * len * 0.34;
            var gy = oy + vy * len * 0.34;
            AddDot(glints, gx, gy, 0.85);
        }

        var strokeBrush = new RadialGradientBrush
        {
            MappingMode = BrushMappingMode.RelativeToBoundingBox,
            Center = centerRel,
            GradientOrigin = centerRel,
            RadiusX = 0.95,
            RadiusY = 0.95,
        };
        if (dark)
        {
            strokeBrush.GradientStops.Add(new GradientStop { Color = Argb(145, 212, 236, 255), Offset = 0.0 });
            strokeBrush.GradientStops.Add(new GradientStop { Color = Argb(76, 184, 218, 250), Offset = 0.55 });
            strokeBrush.GradientStops.Add(new GradientStop { Color = Argb(0, 184, 218, 250), Offset = 1.0 });
        }
        else
        {
            strokeBrush.GradientStops.Add(new GradientStop { Color = Argb(165, 108, 164, 214), Offset = 0.0 });
            strokeBrush.GradientStops.Add(new GradientStop { Color = Argb(82, 128, 180, 224), Offset = 0.55 });
            strokeBrush.GradientStops.Add(new GradientStop { Color = Argb(0, 128, 180, 224), Offset = 1.0 });
        }

        Children.Add(new Path
        {
            Data = ParsePath(stems.ToString()),
            Stroke = strokeBrush,
            StrokeThickness = 0.72,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
        });
        Children.Add(new Path
        {
            Data = ParsePath(barbs.ToString()),
            Stroke = strokeBrush,
            StrokeThickness = 0.52,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
        });
        Children.Add(new Path
        {
            Data = ParsePath(glints.ToString()),
            Fill = new SolidColorBrush(dark ? Argb(120, 232, 245, 255) : Argb(145, 255, 255, 255)),
        });
    }

    private static void AddDot(StringBuilder sb, double x, double y, double r)
    {
        sb.Append('M').Append(Fmt(x - r)).Append(' ').Append(Fmt(y))
            .Append('A').Append(Fmt(r)).Append(' ').Append(Fmt(r)).Append(" 0 1 0 ").Append(Fmt(x + r)).Append(' ').Append(Fmt(y))
            .Append('A').Append(Fmt(r)).Append(' ').Append(Fmt(r)).Append(" 0 1 0 ").Append(Fmt(x - r)).Append(' ').Append(Fmt(y)).Append('Z');
    }

    private static string Fmt(double v) => Math.Round(v, 2).ToString(CultureInfo.InvariantCulture);
}

/// <summary>
/// Whisper-sparse tiny ice-blue snow specks drifting gently across a narrow ambient strip
/// (such as the title bar or just above the playback bar). Stops immediately when hidden,
/// in tray, or when Windows reduces motion.
/// </summary>
public sealed partial class WinterSnowFlurry : WinterOrnamentCanvas
{
    public int Count { get; set; } = 14;
    public int Seed { get; set; } = 7;

    /// <summary>Snowfall pace and richness follow the playing state.</summary>
    public bool FollowsPlayback { get; set; }

    private readonly List<Storyboard> animations = [];
    private (double Width, double Height, bool Dark, bool MotionOn)? lastDrawn;

    protected override void OnResizing()
    {
        if (ActualWidth > 0 && ActualHeight > 0)
            Clip = new RectangleGeometry { Rect = new Rect(0, 0, ActualWidth, ActualHeight) };
    }

    protected override void Redraw()
    {
        var width = ActualWidth;
        var height = ActualHeight;
        if (width < 24 || height < 12) return;

        var dark = Dark;
        var motionOn = Motion.Enabled;
        var key = (Math.Round(width, 0), Math.Round(height, 0), dark, motionOn);
        if (lastDrawn == key && Children.Count > 0) return;
        lastDrawn = key;

        StopAnimations();
        Children.Clear();
        Clip = new RectangleGeometry { Rect = new Rect(0, 0, width, height) };

        var primaryBrush = new SolidColorBrush(dark ? Argb(255, 224, 240, 255) : Argb(255, 118, 176, 230));
        var softBrush = new SolidColorBrush(dark ? Argb(255, 255, 255, 255) : Argb(255, 155, 199, 238));

        var total = Math.Clamp(Count, 4, 24);
        var state = (uint)(Seed * 2654435761u + 17u);
        double NextUnit()
        {
            state ^= state << 13;
            state ^= state >> 17;
            state ^= state << 5;
            return (state & 0xFFFF) / 65535.0;
        }

        for (var i = 0; i < total; i++)
        {
            var xFrac = (i + 0.18 + NextUnit() * 0.64) / total;
            var diameter = 2.0 + NextUnit() * 1.6;
            var opacity = (dark ? 0.26 : 0.38) + NextUnit() * (dark ? 0.32 : 0.34);
            var startYFrac = NextUnit();
            var fallSec = 6.5 + NextUnit() * 6.5;
            var driftPx = (NextUnit() - 0.5) * 20;

            var move = new TranslateTransform();
            var flake = new Ellipse
            {
                Width = diameter,
                Height = diameter,
                Fill = (i % 3 == 0) ? primaryBrush : softBrush,
                Opacity = opacity,
                RenderTransform = move,
            };
            SetLeft(flake, width * xFrac);
            SetTop(flake, motionOn ? -4 : height * startYFrac);
            Children.Add(flake);

            if (!motionOn) continue;

            var fall = new DoubleAnimation
            {
                From = 0,
                To = height + 8,
                Duration = TimeSpan.FromSeconds(fallSec),
                RepeatBehavior = RepeatBehavior.Forever,
            };
            Storyboard.SetTarget(fall, move);
            Storyboard.SetTargetProperty(fall, nameof(TranslateTransform.Y));

            var drift = new DoubleAnimation
            {
                From = -driftPx,
                To = driftPx,
                Duration = TimeSpan.FromSeconds(fallSec * 0.55),
                AutoReverse = true,
                RepeatBehavior = RepeatBehavior.Forever,
                EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut },
            };
            Storyboard.SetTarget(drift, move);
            Storyboard.SetTargetProperty(drift, nameof(TranslateTransform.X));

            var board = new Storyboard { Children = { fall, drift } };
            board.Begin();
            board.Seek(TimeSpan.FromSeconds(startYFrac * fallSec));
            animations.Add(board);
        }

        if (FollowsPlayback) ApplyPlaybackMood(animate: false);
    }

    protected override void OnPlaybackStateChanged(bool isPlaying, bool trackChanged)
    {
        if (FollowsPlayback && ShouldDisplay) ApplyPlaybackMood(animate: true);
    }

    protected override void OnDeactivated()
    {
        StopAnimations();
        lastDrawn = null;
    }

    /// <summary>Snowfall follows the music: richer and gentler while paused, brisk and lighter while playing.</summary>
    private void ApplyPlaybackMood(bool animate)
    {
        var playing = IsPlayingNow;
        foreach (var board in animations) board.SpeedRatio = playing ? 1.12 : 0.84;
        var target = playing ? 0.82 : 1.0;
        if (!animate || !Motion.Enabled)
        {
            Opacity = target;
            return;
        }
        var fade = new DoubleAnimation
        {
            To = target,
            Duration = TimeSpan.FromMilliseconds(600),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseInOut },
        };
        Storyboard.SetTarget(fade, this);
        Storyboard.SetTargetProperty(fade, nameof(UIElement.Opacity));
        var mood = new Storyboard { Children = { fade } };
        mood.Begin();
        animations.Add(mood);
    }

    private void StopAnimations()
    {
        foreach (var board in animations) board.Stop();
        animations.Clear();
    }
}
