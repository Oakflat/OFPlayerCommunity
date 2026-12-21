using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Shapes;
using OFPlayer.WinUI.Core.Appearance;
using Windows.UI;
using Path = Microsoft.UI.Xaml.Shapes.Path;

namespace OFPlayer_WinUI.Views;

/// <summary>
/// The ofplayer.org home scene, drawn natively: the season's glows over the page
/// colour, the maple at the right (dressed with baubles and twinkling warm lights
/// at Christmas) and the wheat field along the bottom (with snow-capped firs in
/// December), the same tree and field as the website and installer (<see cref="SceneArt"/>).
/// A picture only: no input, nothing for Narrator, and in high contrast just the page colour.
/// </summary>
public sealed partial class SceneBackdrop : Grid
{
    // The installer's proportions (app.css): a 132 px field, the trunk running a
    // third of the way into it, the crown 40 px below the window's top edge and
    // the tree 132 px past the right edge at a 520 px tall tree.
    private const double ReferenceTreeHeight = 520;
    private const double ReferenceTreeOverhang = 132;
    // scene.js TREE_SWAY: degrees and milliseconds for the back and front layers.
    private static readonly (double From, double To, double Ms)[] TreeSway = [(-0.4, 0.5, 6800), (-0.9, 1.1, 4700)];
    // A breeze through the rows: back, mid and front lean a little, out of step.
    private static readonly (double Degrees, double Ms)[] RowSway = [(0.35, 6200), (0.5, 5300), (0.7, 4600)];
    // Deterministic subtle snowflakes for Christmas/Winter: (xFraction, radius, opacity, fallSeconds, driftPx, delayMs).
    private static readonly (double X, double Radius, double Opacity, double FallSeconds, double DriftPx, double DelayMs)[] Snowflakes =
    [
        (0.08, 2.0, 0.34, 15.5, 14, 0),
        (0.16, 2.6, 0.42, 13.0, -16, 1800),
        (0.24, 1.8, 0.28, 17.0, 12, 3400),
        (0.33, 2.4, 0.38, 14.2, -14, 900),
        (0.41, 2.0, 0.30, 16.4, 16, 4600),
        (0.49, 2.8, 0.44, 12.6, -12, 2200),
        (0.57, 1.9, 0.32, 16.0, 14, 5800),
        (0.64, 2.5, 0.40, 13.8, -18, 1200),
        (0.71, 2.1, 0.36, 15.0, 12, 3900),
        (0.77, 2.9, 0.48, 11.8, -14, 600),
        (0.83, 2.0, 0.34, 15.8, 16, 2900),
        (0.88, 2.6, 0.44, 13.2, -12, 5100),
        (0.93, 2.2, 0.38, 14.6, 10, 1500),
        (0.97, 1.8, 0.30, 16.8, -10, 4200),
    ];

    private static readonly Windows.UI.ViewManagement.AccessibilitySettings accessibility = new();
    private readonly SceneArt art = SceneArt.Embedded;
    private readonly Rectangle page = new();
    private readonly Grid glows = new();
    // A size-less canvas: the canopy spills past the maple's view box (the website's
    // overflow: visible), and anything with a size would clip it at its own edges.
    private readonly Canvas treeBox = new() { HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
    private readonly ScaleTransform treeScale = new();
    private readonly Canvas fieldHost = new() { VerticalAlignment = VerticalAlignment.Bottom };
    private readonly Canvas snowHost = new() { IsHitTestVisible = false };
    private readonly Rectangle mist = new() { VerticalAlignment = VerticalAlignment.Bottom };
    private readonly List<Storyboard> sway = [];
    private readonly List<Canvas> twinkleLayers = [];
    private readonly List<(Ellipse Dot, TranslateTransform Move, double X, double FallSeconds, double DriftPx, double DelayMs)> snowFlakeNodes = [];
    private Canvas? treeRoot;
    private readonly List<(Canvas Row, CompositeTransform Lean, MatrixTransform Left, MatrixTransform Right)> rows = [];
    private (SceneSeason Season, bool Dark, bool Overlay)? drawn;
    private SceneSeason? fixedSeason;
    private bool overlayMode;
    private double fieldHeight = 132, contentRight;

    public SceneBackdrop()
    {
        IsHitTestVisible = false;
        AutomationProperties.SetAccessibilityView(this, AccessibilityView.Raw);
        Children.Add(page);
        Children.Add(glows);
        Children.Add(treeBox);
        Children.Add(fieldHost);
        Children.Add(snowHost);
        Children.Add(mist);
        Loaded += (_, _) => { Redraw(); StartSway(); };
        Unloaded += (_, _) => StopSway();
        ActualThemeChanged += (_, _) => Redraw();
        SizeChanged += (_, _) => { Place(); if (snowFlakeNodes.Count > 0) StartSway(); };
        RegisterPropertyChangedCallback(VisibilityProperty, (_, _) =>
        {
            if (Visibility == Visibility.Visible) { Redraw(); StartSway(); }
            else StopSway();
        });
    }

    /// <summary>The field's height at rest, in DIP. Wide windows draw it larger so it reaches both edges.</summary>
    public double FieldHeight { get => fieldHeight; set { fieldHeight = value; Place(); } }

    /// <summary>Space kept clear above the crown (a title bar, for example).</summary>
    public double TopClearance { get; set; } = 88;

    /// <summary>The right edge of the text in front; the crown moves out of its way where it can.</summary>
    public double ContentRight { get => contentRight; set { contentRight = value; Place(); } }

    /// <summary>For still pictures or seasonal previews: fixes the season instead of following the date.</summary>
    public SceneSeason? Season
    {
        get => fixedSeason;
        set
        {
            if (fixedSeason == value) return;
            fixedSeason = value;
            if (IsLoaded && Visibility == Visibility.Visible) Redraw();
        }
    }

    /// <summary>
    /// When true, omits the opaque page fill, sky glows and heavy bottom mist so the snowy maple,
    /// warm lights and pine firs can layer delicately over a Cover or custom Image backdrop.
    /// </summary>
    public bool OverlayMode
    {
        get => overlayMode;
        set
        {
            if (overlayMode == value) return;
            overlayMode = value;
            if (IsLoaded && Visibility == Visibility.Visible) Redraw();
        }
    }

    /// <summary>The page colour behind the scene, also used for the field's mist.</summary>
    public static Color PageColor(bool dark) => dark ? Rgb(0x15, 0x19, 0x1B) : Rgb(0xFB, 0xFC, 0xFC);

    private bool Dark => ActualTheme == ElementTheme.Dark;

    private void Redraw()
    {
        if (Visibility != Visibility.Visible) return;
        var season = fixedSeason ?? SceneArt.SeasonFor(DateTime.Now);
        var dark = Dark;
        var overlay = overlayMode;
        var visible = !accessibility.HighContrast;
        page.Fill = new SolidColorBrush(!visible || overlay ? Microsoft.UI.Colors.Transparent : PageColor(dark));
        glows.Visibility = visible && !overlay ? Visibility.Visible : Visibility.Collapsed;
        mist.Visibility = visible && !overlay ? Visibility.Visible : Visibility.Collapsed;
        treeBox.Visibility = fieldHost.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        snowHost.Visibility = visible && Motion.Enabled && season is SceneSeason.Christmas or SceneSeason.Winter
            ? Visibility.Visible : Visibility.Collapsed;
        if (!visible) { StopSway(); return; }
        if (drawn == (season, dark, overlay)) { Place(); return; }

        drawn = (season, dark, overlay);
        twinkleLayers.Clear();
        var palette = art.Palette(season, dark);
        var look = art.Look(season);
        if (!overlay) DrawGlows(palette);
        else glows.Children.Clear();
        DrawTree(palette, season, dark);
        DrawField(palette, look, dark);
        DrawSnow(season, dark);
        if (!overlay)
        {
            var mistColor = PageColor(dark);
            // app.css masks the field with a fade to the bottom edge; over a plain page the
            // same picture is the page colour laid over it in the opposite amounts.
            mist.Fill = new LinearGradientBrush
            {
                StartPoint = new(0, 0), EndPoint = new(0, 1),
                GradientStops =
                {
                    new GradientStop { Color = WithAlpha(mistColor, 0), Offset = 0.58 },
                    new GradientStop { Color = WithAlpha(mistColor, 0.28), Offset = 0.78 },
                    new GradientStop { Color = WithAlpha(mistColor, 0.65), Offset = 0.92 },
                    new GradientStop { Color = WithAlpha(mistColor, 0.82), Offset = 1 },
                },
            };
        }
        else
        {
            mist.Fill = null;
        }
        Place();
        StartSway();
    }

    private void DrawGlows(ScenePalette palette)
    {
        glows.Children.Clear();
        // app.css .scene-sky: three soft ellipses, sized as fractions of the window.
        foreach (var (name, x, y, rx, ry, fade) in new[]
        {
            ("glow-c", 0.12, 0.18, 0.55, 0.45, 0.70),
            ("glow-a", 0.88, 0.30, 0.50, 0.55, 0.72),
            ("glow-b", 0.45, 1.00, 0.70, 0.40, 0.75),
        })
        {
            var color = Argb(palette[name]);
            glows.Children.Add(new Rectangle
            {
                Fill = new RadialGradientBrush
                {
                    MappingMode = BrushMappingMode.RelativeToBoundingBox,
                    Center = new(x, y), GradientOrigin = new(x, y), RadiusX = rx, RadiusY = ry,
                    GradientStops = { new GradientStop { Color = color, Offset = 0 }, new GradientStop { Color = WithAlpha(color, 0), Offset = fade } },
                },
            });
        }
    }

    private void DrawTree(ScenePalette palette, SceneSeason season, bool dark)
    {
        var tree = art.Tree;
        var root = new Canvas { Width = tree.Width, Height = tree.Height, Opacity = palette.TreeOpacity, RenderTransform = treeScale };
        var trunk = Argb(palette["trunk"]);
        Canvas Layer()
        {
            var layer = new Canvas { Width = tree.Width, Height = tree.Height };
            // Layers turn about the foot of the trunk, which is the tree's origin.
            layer.RenderTransform = new RotateTransform { CenterX = -tree.MinX, CenterY = -tree.MinY };
            root.Children.Add(layer);
            return layer;
        }
        Path Shape(Canvas layer, string data)
        {
            var path = new Path { Data = Geometry(data), RenderTransform = new TranslateTransform { X = -tree.MinX, Y = -tree.MinY } };
            layer.Children.Add(path);
            return path;
        }
        var back = Layer();
        Shape(back, tree.Bark).Fill = new SolidColorBrush(trunk);
        // Its own path: wound into the bark's, a joint would cut a hole where it overlaps.
        Shape(back, tree.Joints).Fill = new SolidColorBrush(trunk);
        var twigs = Shape(back, tree.Twigs);
        twigs.Stroke = new SolidColorBrush(trunk);
        twigs.StrokeThickness = 1.6;
        twigs.StrokeStartLineCap = twigs.StrokeEndLineCap = PenLineCap.Round;
        if (palette.TreeSnow > 0)
        {
            var snow = Shape(back, tree.Snow);
            snow.Fill = new SolidColorBrush(Argb(palette["branch-snow"]));
            snow.Opacity = palette.TreeSnow;
        }

        // Christmas baubles and 4 out-of-step warm light groups live inside the branch layer
        // so they sway smoothly in lockstep with the snowy boughs.
        if (season == SceneSeason.Christmas)
        {
            var ornaments = tree.Ornaments;
            if (ornaments.Strings.Length > 0)
            {
                var strings = Shape(back, ornaments.Strings);
                strings.Stroke = new SolidColorBrush(Argb(palette["ornament-string"]));
                strings.StrokeThickness = 0.85;
            }
            foreach (var bauble in ornaments.Baubles)
            {
                if (bauble.Data.Length == 0) continue;
                var ornamentPath = Shape(back, bauble.Data);
                ornamentPath.Fill = new SolidColorBrush(Argb(palette[$"ornament-{bauble.Color}"]));
            }
            if (ornaments.Shine.Length > 0)
            {
                var shine = Shape(back, ornaments.Shine);
                shine.Fill = new SolidColorBrush(Argb(palette["ornament-shine"]));
            }

            var lightColor = Argb(palette["light"]);
            var lightCoreColor = Argb(palette["light-core"]);
            var haloOpacity = dark ? 0.30 : 0.18;
            var glowOpacity = dark ? 0.56 : 0.40;
            foreach (var group in tree.Lights)
            {
                var twinkle = new Canvas { Width = tree.Width, Height = tree.Height };
                if (group.Halo.Length > 0)
                {
                    var halo = Shape(twinkle, group.Halo);
                    halo.Fill = new SolidColorBrush(lightColor);
                    halo.Opacity = haloOpacity;
                }
                if (group.Glow.Length > 0)
                {
                    var glow = Shape(twinkle, group.Glow);
                    glow.Fill = new SolidColorBrush(lightColor);
                    glow.Opacity = glowOpacity;
                }
                if (group.Core.Length > 0)
                {
                    var core = Shape(twinkle, group.Core);
                    core.Fill = new SolidColorBrush(lightCoreColor);
                }
                back.Children.Add(twinkle);
                twinkleLayers.Add(twinkle);
            }
        }

        var front = Layer();
        foreach (var (layer, parts) in new[] { (back, tree.Back), (front, tree.Front) })
        {
            if (palette.CanopyOpacity <= 0) break;
            foreach (var part in parts)
            {
                var canopy = Shape(layer, part.Data);
                canopy.Fill = new SolidColorBrush(Argb(palette[$"canopy-{part.Color}"]));
                canopy.Opacity = palette.CanopyOpacity;
            }
        }
        treeRoot = root;
        treeBox.Children.Clear();
        treeBox.Children.Add(root);
    }

    private void DrawField(ScenePalette palette, SceneLook look, bool dark)
    {
        fieldHost.Children.Clear();
        rows.Clear();
        var stalk = Argb(palette["stalk"]);
        var firColor = Argb(palette["fir"]);
        var firSnowColor = Argb(palette["fir-snow"]);
        var lightColor = Argb(palette["light"]);
        var lightCoreColor = Argb(palette["light-core"]);
        for (var index = 0; index < art.Rows.Count; index++)
        {
            var row = art.Rows[index];
            var shapes = art.Draw(row, look, withDrift: row.Grass.Length > 0);
            var firsLeft = look.Firs >= 0.005 ? art.DrawFirs(row.FirsLeft, look.Firs) : null;
            var firsRight = look.Firs >= 0.005 ? art.DrawFirs(row.FirsRight, look.Firs) : null;
            Canvas Half(SceneFirShapes? firs)
            {
                var half = new Canvas();
                void Fill(string data, string color)
                {
                    if (data.Length != 0) half.Children.Add(new Path { Data = Geometry(data), Fill = new SolidColorBrush(Argb(palette[color])) });
                }
                void Stroke(string data, Color color, double width)
                {
                    if (data.Length == 0) return;
                    half.Children.Add(new Path
                    {
                        Data = Geometry(data), Stroke = new SolidColorBrush(color), StrokeThickness = width,
                        StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round,
                    });
                }
                Stroke(shapes.Stems, stalk, shapes.StemWidth);
                foreach (var (color, data) in shapes.Ears) Fill(data, $"ear-{color}");
                Stroke(shapes.Awns, stalk, SceneArt.AwnWidth);
                Fill(shapes.Grass, "grass");
                foreach (var (color, data) in shapes.Flowers) Fill(data, $"flower-{color}");
                Fill(shapes.FlowerCenters, "flower-center");
                if (firs is not null)
                {
                    if (firs.Foliage.Length != 0)
                        half.Children.Add(new Path { Data = Geometry(firs.Foliage), Fill = new SolidColorBrush(firColor) });
                    if (firs.Snow.Length != 0)
                        half.Children.Add(new Path { Data = Geometry(firs.Snow), Fill = new SolidColorBrush(firSnowColor) });
                    if (firs.LightGlows.Length != 0 || firs.LightCores.Length != 0)
                    {
                        var firLights = new Canvas();
                        if (firs.LightGlows.Length != 0)
                            firLights.Children.Add(new Path
                            {
                                Data = Geometry(firs.LightGlows),
                                Fill = new SolidColorBrush(lightColor),
                                Opacity = dark ? 0.44 : 0.34,
                            });
                        if (firs.LightCores.Length != 0)
                            firLights.Children.Add(new Path
                            {
                                Data = Geometry(firs.LightCores),
                                Fill = new SolidColorBrush(lightCoreColor),
                            });
                        half.Children.Add(firLights);
                        twinkleLayers.Add(firLights);
                    }
                }
                Fill(shapes.Drift, "drift");
                Stroke(shapes.DriftEdge, Argb(palette["drift-edge"]), 1);
                return half;
            }
            var left = Half(firsLeft);
            var right = Half(firsRight);
            var leftTransform = new MatrixTransform();
            var rightTransform = new MatrixTransform();
            left.RenderTransform = leftTransform;
            right.RenderTransform = rightTransform;
            var lean = new CompositeTransform();
            var canvas = new Canvas { RenderTransform = lean, Opacity = index == 0 ? palette.FieldBackOpacity : 1 };
            canvas.Children.Add(left);
            canvas.Children.Add(right);
            fieldHost.Children.Add(canvas);
            rows.Add((canvas, lean, leftTransform, rightTransform));
        }
    }

    private void DrawSnow(SceneSeason season, bool dark)
    {
        snowHost.Children.Clear();
        snowFlakeNodes.Clear();
        if (season is not (SceneSeason.Christmas or SceneSeason.Winter)) return;

        var flakeColor = dark ? Rgb(0xE6, 0xEE, 0xF6) : Rgb(0xAE, 0xC2, 0xD6);
        var brush = new SolidColorBrush(flakeColor);
        foreach (var (x, radius, opacity, fallSeconds, driftPx, delayMs) in Snowflakes)
        {
            var move = new TranslateTransform();
            var dot = new Ellipse
            {
                Width = radius * 2,
                Height = radius * 2,
                Fill = brush,
                Opacity = dark ? opacity * 0.85 : opacity,
                RenderTransform = move,
            };
            snowHost.Children.Add(dot);
            snowFlakeNodes.Add((dot, move, x, fallSeconds, driftPx, delayMs));
        }
    }

    private void Place()
    {
        var width = ActualWidth;
        var height = ActualHeight;
        if (width <= 0 || height <= 0 || treeRoot is null) return;
        Clip = new RectangleGeometry { Rect = new(0, 0, width, height) };

        // The field keeps its height and grows only when the window is wider than the exported half reaches.
        var scale = Math.Max(FieldHeight / art.FieldHeight, width / 2 / art.Half);
        var fieldHeight = art.FieldHeight * scale;
        fieldHost.Width = width;
        fieldHost.Height = fieldHeight;
        mist.Height = fieldHeight;
        foreach (var (canvas, lean, left, right) in rows)
        {
            canvas.Width = width;
            canvas.Height = fieldHeight;
            left.Matrix = new Matrix(scale, 0, 0, scale, width / 2, fieldHeight);
            right.Matrix = new Matrix(-scale, 0, 0, scale, width / 2, fieldHeight);
            lean.CenterY = fieldHeight;
        }

        var tree = art.Tree;
        var treeHeight = Math.Clamp(height - FieldHeight * 0.3 - TopClearance, 220, 760);
        var treeWidth = treeHeight * tree.Width / tree.Height;
        var overhang = ReferenceTreeOverhang * treeHeight / ReferenceTreeHeight;
        var left0 = width - treeWidth + overhang;
        // Clear the text where the window allows: move the crown right by up to
        // 40 % of the tree, and soften it if it still reaches the text.
        var crowding = ContentRight + 24 - left0;
        var shift = Math.Clamp(crowding, 0, treeWidth * 0.4);
        treeScale.ScaleX = treeScale.ScaleY = treeHeight / tree.Height;
        treeBox.Margin = new Thickness(left0 + shift, height - FieldHeight * 0.3 - treeHeight, 0, 0);
        treeBox.Opacity = crowding - shift > 0 ? 0.45 : 1;

        snowHost.Width = width;
        snowHost.Height = height;
        foreach (var (dot, _, x, _, _, _) in snowFlakeNodes)
        {
            Canvas.SetLeft(dot, width * x);
            Canvas.SetTop(dot, -8);
        }
    }

    private void StartSway()
    {
        StopSway();
        if (!Motion.Enabled || !IsLoaded || Visibility != Visibility.Visible || treeRoot is null || accessibility.HighContrast) return;
        for (var i = 0; i < treeRoot.Children.Count && i < TreeSway.Length; i++)
        {
            var (from, to, ms) = TreeSway[i];
            Swing(((UIElement)treeRoot.Children[i]).RenderTransform, nameof(RotateTransform.Angle), from, to, ms);
        }
        for (var i = 0; i < rows.Count && i < RowSway.Length; i++)
        {
            var (degrees, ms) = RowSway[i];
            Swing(rows[i].Lean, nameof(CompositeTransform.SkewX), -degrees * 0.4, degrees, ms);
        }
        for (var i = 0; i < twinkleLayers.Count; i++)
        {
            var ms = 2600 + (i % 4) * 700;
            var animation = new DoubleAnimation
            {
                From = 1.0,
                To = 0.34,
                Duration = TimeSpan.FromMilliseconds(ms),
                BeginTime = TimeSpan.FromMilliseconds((i % 4) * 520),
                AutoReverse = true,
                RepeatBehavior = RepeatBehavior.Forever,
                EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut },
            };
            Storyboard.SetTarget(animation, twinkleLayers[i]);
            Storyboard.SetTargetProperty(animation, nameof(UIElement.Opacity));
            var storyboard = new Storyboard { Children = { animation } };
            storyboard.Begin();
            sway.Add(storyboard);
        }
        if (snowHost.Visibility == Visibility.Visible && ActualHeight > 40)
        {
            var travel = ActualHeight + 20;
            foreach (var (_, move, _, fallSeconds, driftPx, delayMs) in snowFlakeNodes)
            {
                var fall = new DoubleAnimation
                {
                    From = 0,
                    To = travel,
                    Duration = TimeSpan.FromSeconds(fallSeconds),
                    BeginTime = TimeSpan.FromMilliseconds(delayMs),
                    RepeatBehavior = RepeatBehavior.Forever,
                };
                Storyboard.SetTarget(fall, move);
                Storyboard.SetTargetProperty(fall, nameof(TranslateTransform.Y));

                var drift = new DoubleAnimation
                {
                    From = -driftPx,
                    To = driftPx,
                    Duration = TimeSpan.FromSeconds(fallSeconds * 0.42),
                    BeginTime = TimeSpan.FromMilliseconds(delayMs),
                    AutoReverse = true,
                    RepeatBehavior = RepeatBehavior.Forever,
                    EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut },
                };
                Storyboard.SetTarget(drift, move);
                Storyboard.SetTargetProperty(drift, nameof(TranslateTransform.X));

                var storyboard = new Storyboard { Children = { fall, drift } };
                storyboard.Begin();
                sway.Add(storyboard);
            }
        }
    }

    private void Swing(DependencyObject target, string property, double from, double to, double ms)
    {
        var animation = new DoubleAnimation
        {
            From = from, To = to, Duration = TimeSpan.FromMilliseconds(ms),
            AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut },
        };
        Storyboard.SetTarget(animation, target);
        Storyboard.SetTargetProperty(animation, property);
        var storyboard = new Storyboard { Children = { animation } };
        storyboard.Begin();
        sway.Add(storyboard);
    }

    private void StopSway()
    {
        foreach (var storyboard in sway) storyboard.Stop();
        sway.Clear();
    }

    // SVG fills overlapping shapes (the canopy's leaf clusters) with the nonzero rule; F1 asks XAML for the same.
    private static Geometry Geometry(string data) => (Geometry)XamlBindingHelper.ConvertValue(typeof(Geometry), "F1 " + data);

    private static Color Argb(uint value) => Color.FromArgb((byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)value);
    private static Color Rgb(byte r, byte g, byte b) => Color.FromArgb(255, r, g, b);
    private static Color WithAlpha(Color color, double alpha) => Color.FromArgb((byte)Math.Round(color.A * alpha), color.R, color.G, color.B);
}
