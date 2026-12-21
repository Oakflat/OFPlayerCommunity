using System.Globalization;
using System.Text;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;
using Windows.UI;

namespace OFPlayer_WinUI.Views;

/// <summary>
/// Maps a small hand-authored design box onto an ornament canvas (mirror, rotate, scale, offset)
/// and emits XAML path mini-language, so every festive micro-ornament stays crisp vector art at
/// any size and in both Fluent themes.
/// </summary>
internal sealed class WinterPathPen
{
    private const double CircleK = 0.5523;

    private readonly StringBuilder builder = new();
    private readonly double a, b, c, d, tx, ty;
    private readonly bool mirrored;
    private readonly double rotation;

    public WinterPathPen(double scale, bool mirror, double originX, double originY, double rotationDegrees = 0)
    {
        Scale = scale;
        mirrored = mirror;
        rotation = rotationDegrees;
        var radians = rotationDegrees * Math.PI / 180.0;
        var cos = Math.Cos(radians);
        var sin = Math.Sin(radians);
        var flip = mirror ? -1.0 : 1.0;
        a = scale * flip * cos;
        c = -scale * flip * sin;
        b = scale * sin;
        d = scale * cos;
        tx = originX;
        ty = originY;
    }

    public double Scale { get; }

    /// <summary>Fits a design box into the canvas, centred across and resting on the bottom edge.</summary>
    public static WinterPathPen Fit(double width, double height, double boxWidth, double boxHeight,
        bool mirror, bool bottomAlign = true, double extra = 1.0)
    {
        var scale = Math.Clamp(Math.Min(width / boxWidth, height / boxHeight), 0.5, 1.8) * extra;
        var left = (width - boxWidth * scale) / 2;
        var top = bottomAlign ? height - boxHeight * scale : (height - boxHeight * scale) / 2;
        return new WinterPathPen(scale, mirror, mirror ? left + boxWidth * scale : left, top);
    }

    public WinterPathPen Clone() => new(Scale, mirrored, tx, ty, rotation);

    public Point Map(double x, double y) => new(a * x + c * y + tx, b * x + d * y + ty);

    public WinterPathPen M(double x, double y) => Append('M', x, y);

    public WinterPathPen L(double x, double y) => Append('L', x, y);

    public WinterPathPen Q(double cx, double cy, double x, double y) => Append('Q', cx, cy).Append(' ', x, y);

    public WinterPathPen C(double x1, double y1, double x2, double y2, double x, double y) =>
        Append('C', x1, y1).Append(' ', x2, y2).Append(' ', x, y);

    public WinterPathPen Z()
    {
        builder.Append('Z');
        return this;
    }

    public WinterPathPen Dot(double cx, double cy, double r)
    {
        var k = r * CircleK;
        M(cx - r, cy);
        C(cx - r, cy - k, cx - k, cy - r, cx, cy - r);
        C(cx + k, cy - r, cx + r, cy - k, cx + r, cy);
        C(cx + r, cy + k, cx + k, cy + r, cx, cy + r);
        C(cx - k, cy + r, cx - r, cy + k, cx - r, cy);
        return Z();
    }

    /// <summary>A four-point glint: two crossing lenses with a pinched waist.</summary>
    public WinterPathPen Sparkle(double cx, double cy, double r)
    {
        var k = r * 0.2;
        M(cx, cy - r);
        Q(cx + k, cy - k, cx + r, cy);
        Q(cx + k, cy + k, cx, cy + r);
        Q(cx - k, cy + k, cx - r, cy);
        Q(cx - k, cy - k, cx, cy - r);
        return Z();
    }

    public override string ToString() => builder.ToString();

    private WinterPathPen Append(char command, double x, double y)
    {
        builder.Append(command)
            .Append(Fmt(a * x + c * y + tx)).Append(' ')
            .Append(Fmt(b * x + d * y + ty));
        return this;
    }

    private static string Fmt(double value) => Math.Round(value, 2).ToString(CultureInfo.InvariantCulture);
}

/// <summary>Restrained winter palette shared by the festive micro-ornaments.</summary>
internal static class WinterBrushes
{
    public static Color Rgb(byte alpha, byte r, byte g, byte b) => Color.FromArgb(alpha, r, g, b);

    public static SolidColorBrush Solid(Color color) => new(color);

    public static LinearGradientBrush Vertical(Color top, Color bottom)
    {
        var brush = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(0, 1) };
        brush.GradientStops.Add(new GradientStop { Color = top, Offset = 0.0 });
        brush.GradientStops.Add(new GradientStop { Color = bottom, Offset = 1.0 });
        return brush;
    }

    /// <summary>The same glacier-blue shaded snow the sculpted ridges use, so drifts merge seamlessly.</summary>
    public static LinearGradientBrush Snow(bool dark) => dark
        ? Vertical(Rgb(228, 242, 248, 255), Rgb(206, 198, 222, 244))
        : Vertical(Rgb(246, 250, 253, 255), Rgb(224, 214, 233, 248));
}

/// <summary>
/// Snow-dusted Nordic spruce micro-accents: a tiny asymmetric cluster of layered fir silhouettes
/// grounded in a snow drift (<c>Variant="MiniTrees"</c>), a botanical spruce-needle bough with
/// muted winterberries (<c>Variant="Sprig"</c>), or a complete circular holiday wreath crowned with
/// a crimson ribbon bow, winterberries and champagne-brass baubles (<c>Variant="Wreath"</c>).
/// </summary>
public sealed partial class WinterSpruceAccent : WinterOrnamentCanvas
{
    private const double TreeBoxWidth = 42;
    private const double TreeBoxHeight = 20;
    private const double SprigBoxWidth = 30;
    private const double SprigBoxHeight = 18;
    private const double WreathBoxWidth = 34;
    private const double WreathBoxHeight = 34;

    /// <summary>"MiniTrees" (default), "Sprig", or "Wreath".</summary>
    public string Variant { get; set; } = "MiniTrees";

    /// <summary>A tiny four-point star above the tallest fir (MiniTrees only).</summary>
    public bool ShowStar { get; set; }

    /// <summary>Extra size factor on top of the fitted design box.</summary>
    public double OrnamentScale { get; set; } = 1.0;

    private (double Width, double Height, bool Dark, string Variant, bool Star)? lastDrawn;

    private string NormalizedVariant() => Variant?.ToLowerInvariant() switch
    {
        "sprig" => "Sprig",
        "wreath" => "Wreath",
        _ => "MiniTrees",
    };

    protected override void Redraw()
    {
        var width = ActualWidth > 0 ? ActualWidth : (double.IsNaN(Width) ? 0 : Width);
        var height = ActualHeight > 0 ? ActualHeight : (double.IsNaN(Height) ? 0 : Height);
        if (width < 10 || height < 8) return;

        var dark = Dark;
        var variant = NormalizedVariant();
        var key = (Math.Round(width, 1), Math.Round(height, 1), dark, variant, ShowStar);
        if (lastDrawn == key && Children.Count > 0) return;
        lastDrawn = key;
        Children.Clear();

        switch (variant)
        {
            case "Sprig": DrawSprig(width, height, dark); break;
            case "Wreath": DrawWreath(width, height, dark); break;
            default: DrawMiniTrees(width, height, dark); break;
        }
        EnsureBreeze();
    }

    private void DrawMiniTrees(double width, double height, bool dark)
    {
        var fit = WinterPathPen.Fit(width, height, TreeBoxWidth, TreeBoxHeight, mirror: false, bottomAlign: true, extra: OrnamentScale);
        var low = WinterBrushes.Solid(dark ? WinterBrushes.Rgb(255, 0x4F, 0x8A, 0x74) : WinterBrushes.Rgb(255, 0x27, 0x4C, 0x3F));
        var mid = WinterBrushes.Solid(dark ? WinterBrushes.Rgb(255, 0x63, 0xA0, 0x8A) : WinterBrushes.Rgb(255, 0x31, 0x5C, 0x4D));
        var high = WinterBrushes.Solid(dark ? WinterBrushes.Rgb(255, 0x7C, 0xB6, 0x9F) : WinterBrushes.Rgb(255, 0x3D, 0x6E, 0x5D));
        var snow = WinterBrushes.Solid(dark ? WinterBrushes.Rgb(215, 240, 248, 255) : WinterBrushes.Rgb(236, 255, 255, 255));

        // The firs sway together around their trunk line; the drift under them stays put.
        var root = fit.Map(21.0, 19.0);
        boughSway = new RotateTransform { CenterX = root.X, CenterY = root.Y };
        boughHost = new Canvas { Width = width, Height = height, IsHitTestVisible = false, RenderTransform = boughSway };
        Children.Add(boughHost);

        // An asymmetric trio: the two small firs stand back, the tall one in front.
        DrawFir(boughHost, fit, 10.5, 18.6, 11.0, 4.5, low, mid, high, snow);
        DrawFir(boughHost, fit, 31.5, 18.5, 12.6, 4.8, low, mid, high, snow);
        DrawFir(boughHost, fit, 21.0, 18.9, 16.6, 5.7, low, mid, high, snow);

        if (ShowStar)
        {
            var star = dark ? WinterBrushes.Rgb(225, 0xEA, 0xF6, 0xFF) : WinterBrushes.Rgb(220, 0xB4, 0xDA, 0xF5);
            boughHost.Children.Add(FillPath(fit.Clone().Sparkle(26.5, 3.4, 1.6), WinterBrushes.Solid(star)));
        }

        var mound = fit.Clone()
            .M(2.0, 19.9).Q(7.5, 17.0, 14.0, 17.8).Q(20.5, 16.5, 26.5, 17.7).Q(33.0, 16.9, 40.0, 19.9)
            .L(40.0, 20.0).L(2.0, 20.0).Z();
        Children.Add(FillPath(mound, WinterBrushes.Snow(dark)));
    }

    private void DrawFir(Canvas host, WinterPathPen fit, double cx, double baseY, double treeHeight, double halfWidth,
        Brush low, Brush mid, Brush high, Brush snow)
    {
        (double Apex, double Lip, double Reach, double Droop)[] tiers =
        [
            (0.56, 0.00, 1.00, 0.06),
            (0.80, 0.30, 0.74, 0.05),
            (1.00, 0.56, 0.48, 0.04),
        ];
        Brush[] tones = [low, mid, high];

        for (var i = 0; i < tiers.Length; i++)
        {
            var (apexFrac, lipFrac, reachFrac, droopFrac) = tiers[i];
            var apexY = baseY - treeHeight * apexFrac;
            var lipY = baseY - treeHeight * lipFrac;
            var reach = halfWidth * reachFrac;
            var waist = apexY + (lipY - apexY) * 0.62;
            var droop = treeHeight * droopFrac;
            var span = lipY - apexY;

            // Concave boughs with drooping tips read as a fir rather than a stack of triangles.
            var tier = fit.Clone()
                .M(cx, apexY)
                .Q(cx - reach * 0.30, waist, cx - reach, lipY)
                .Q(cx - reach * 0.45, lipY - droop, cx, lipY - droop)
                .Q(cx + reach * 0.45, lipY - droop, cx + reach, lipY)
                .Q(cx + reach * 0.30, waist, cx, apexY)
                .Z();
            host.Children.Add(FillPath(tier, tones[i]));

            // A thin snow sliver along the upper-left bough; the next tier hides its inner half.
            var dust = fit.Clone()
                .M(cx + 0.15, apexY + 0.05)
                .Q(cx - reach * 0.34, apexY + span * 0.46, cx - reach * 0.70, apexY + span * 0.74)
                .Q(cx - reach * 0.34, apexY + span * 0.62, cx + 0.15, apexY + 0.05)
                .Z();
            host.Children.Add(FillPath(dust, snow));
        }

        host.Children.Add(FillPath(fit.Clone().Dot(cx, baseY - treeHeight - 0.1, 0.72), snow));
    }

    private void DrawSprig(double width, double height, bool dark)
    {
        var fit = WinterPathPen.Fit(width, height, SprigBoxWidth, SprigBoxHeight, mirror: false, bottomAlign: false, extra: OrnamentScale);
        const double x0 = 4.5, y0 = 13.2, x1 = 11.5, y1 = 2.6, x2 = 25.5, y2 = 5.2;

        // The whole bough sways around its cut stem.
        var root = fit.Map(x0, y0);
        boughSway = new RotateTransform { CenterX = root.X, CenterY = root.Y };
        boughHost = new Canvas { Width = width, Height = height, IsHitTestVisible = false, RenderTransform = boughSway };
        Children.Add(boughHost);

        var stem = fit.Clone().M(x0, y0).Q(x1, y1, x2, y2);
        boughHost.Children.Add(StrokePath(stem, dark ? WinterBrushes.Rgb(255, 0x4F, 0x8A, 0x74) : WinterBrushes.Rgb(255, 0x27, 0x4C, 0x3F), 0.85 * fit.Scale));

        var back = fit.Clone();
        var front = fit.Clone();
        var frost = fit.Clone();
        const int samples = 11;
        for (var i = 0; i < samples; i++)
        {
            var t = 0.08 + 0.92 * i / (samples - 1);
            var px = Quad(t, x0, x1, x2);
            var py = Quad(t, y0, y1, y2);
            var dx = 2 * (1 - t) * (x1 - x0) + 2 * t * (x2 - x1);
            var dy = 2 * (1 - t) * (y1 - y0) + 2 * t * (y2 - y1);
            var length = Math.Sqrt(dx * dx + dy * dy);
            var ux = dx / length;
            var uy = dy / length;
            var needle = 3.5 - 1.7 * t;
            for (var side = -1; side <= 1; side += 2)
            {
                var angle = side * 0.66;
                var nx = ux * Math.Cos(angle) - uy * Math.Sin(angle);
                var ny = ux * Math.Sin(angle) + uy * Math.Cos(angle);
                var pen = (i + (side > 0 ? 0 : 1)) % 2 == 0 ? back : front;
                pen.M(px, py).L(px + nx * needle, py + ny * needle);
                if (side > 0 && i % 3 == 1) frost.Dot(px + nx * needle, py + ny * needle, 0.42);
            }
        }

        boughHost.Children.Add(StrokePath(back, dark ? WinterBrushes.Rgb(255, 0x63, 0xA0, 0x8A) : WinterBrushes.Rgb(255, 0x34, 0x62, 0x52), 0.72 * fit.Scale));
        boughHost.Children.Add(StrokePath(front, dark ? WinterBrushes.Rgb(255, 0x8C, 0xC4, 0xAC) : WinterBrushes.Rgb(255, 0x4B, 0x7C, 0x6B), 0.66 * fit.Scale));
        boughHost.Children.Add(FillPath(frost, WinterBrushes.Solid(dark ? WinterBrushes.Rgb(170, 240, 250, 255) : WinterBrushes.Rgb(210, 255, 255, 255))));

        AddBerry(boughHost, fit, 9.9, 9.9, 1.25, dark);
        AddBerry(boughHost, fit, 16.2, 3.3, 1.05, dark);
    }

    private void DrawWreath(double width, double height, bool dark)
    {
        var fit = WinterPathPen.Fit(width, height, WreathBoxWidth, WreathBoxHeight, mirror: false, bottomAlign: false, extra: OrnamentScale);
        const double cx = 17.0, cy = 18.2, radius = 10.2;

        // Swings gently like a hung holiday wreath around the top ribbon knot.
        var pivot = fit.Map(cx, cy - radius - 1.2);
        boughSway = new RotateTransform { CenterX = pivot.X, CenterY = pivot.Y };
        boughHost = new Canvas { Width = width, Height = height, IsHitTestVisible = false, RenderTransform = boughSway };
        Children.Add(boughHost);

        var deepFir = dark ? WinterBrushes.Rgb(255, 0x43, 0x7A, 0x66) : WinterBrushes.Rgb(255, 0x22, 0x45, 0x39);
        var midFir = dark ? WinterBrushes.Rgb(255, 0x5E, 0x9B, 0x84) : WinterBrushes.Rgb(255, 0x31, 0x5E, 0x4E);
        var highFir = dark ? WinterBrushes.Rgb(255, 0x89, 0xC1, 0xA9) : WinterBrushes.Rgb(255, 0x49, 0x7B, 0x6A);
        var frostColor = dark ? WinterBrushes.Rgb(185, 240, 250, 255) : WinterBrushes.Rgb(225, 255, 255, 255);
        var goldTop = dark ? WinterBrushes.Rgb(255, 0xF4, 0xDD, 0xA6) : WinterBrushes.Rgb(255, 0xE2, 0xC0, 0x7E);
        var goldLow = dark ? WinterBrushes.Rgb(255, 0xCA, 0x9F, 0x54) : WinterBrushes.Rgb(255, 0xB3, 0x85, 0x3F);

        // Subtle hanging loop behind the bow.
        var loop = fit.Clone().M(cx - 1.3, cy - radius - 0.6).C(cx - 1.3, cy - radius - 3.6, cx + 1.3, cy - radius - 3.6, cx + 1.3, cy - radius - 0.6);
        boughHost.Children.Add(StrokePath(loop, dark ? WinterBrushes.Rgb(190, 0xE4, 0xC4, 0x82) : WinterBrushes.Rgb(190, 0xB0, 0x82, 0x3C), 0.72 * fit.Scale));

        // Complete circular base vine so the full 360° ring reads unmistakably at any DPI.
        boughHost.Children.Add(StrokePath(fit.Clone().Dot(cx, cy, radius), deepFir, 2.35 * fit.Scale));

        // Layered spruce-needle tufts sweeping all 360° around the ring.
        var backNeedles = fit.Clone();
        var frontNeedles = fit.Clone();
        var frostDots = fit.Clone();
        const int tufts = 28;
        for (var i = 0; i < tufts; i++)
        {
            var theta = i * Math.PI * 2.0 / tufts;
            var cos = Math.Cos(theta);
            var sin = Math.Sin(theta);
            // Tangent sweeping clockwise around the ring.
            var tx = -sin;
            var ty = cos;
            // Subtle organic radius variation so it feels hand-bound rather than mechanical.
            var radial = radius + ((i % 2 == 0) ? 0.35 : -0.30);
            var bx = cx + cos * radial;
            var by = cy + sin * radial;

            for (var side = -1; side <= 1; side += 2)
            {
                var spread = side > 0 ? 0.56 : -0.48;
                var sc = Math.Cos(spread);
                var ss = Math.Sin(spread);
                var dx = tx * sc - ty * ss;
                var dy = tx * ss + ty * sc;
                var length = side > 0 ? (i % 3 == 0 ? 3.5 : 3.0) : 2.35;
                var pen = ((i + (side > 0 ? 0 : 1)) % 2 == 0) ? backNeedles : frontNeedles;
                pen.M(bx, by).L(bx + dx * length, by + dy * length);

                // Frost kiss on upper-arc outer tips.
                if (side > 0 && sin < 0.25 && i % 3 == 1)
                    frostDots.Dot(bx + dx * length, by + dy * length, 0.42);
            }
        }

        boughHost.Children.Add(StrokePath(backNeedles, midFir, 0.85 * fit.Scale));
        boughHost.Children.Add(StrokePath(frontNeedles, highFir, 0.72 * fit.Scale));
        boughHost.Children.Add(FillPath(frostDots, WinterBrushes.Solid(frostColor)));

        // Three balanced antique-gold micro-baubles tucked into the ring.
        (double AngleDeg, double RadiusOffset, double R)[] baubles =
        [
            (-42, 0.2, 1.05),
            (62, -0.2, 1.00),
            (172, 0.1, 1.05),
        ];
        foreach (var (angleDeg, rOffset, r) in baubles)
        {
            var rad = angleDeg * Math.PI / 180.0;
            var gx = cx + Math.Cos(rad) * (radius + rOffset);
            var gy = cy + Math.Sin(rad) * (radius + rOffset);
            boughHost.Children.Add(FillPath(fit.Clone().Dot(gx, gy, r), WinterBrushes.Vertical(goldTop, goldLow)));
            boughHost.Children.Add(FillPath(fit.Clone().Dot(gx - r * 0.30, gy - r * 0.32, r * 0.28),
                WinterBrushes.Solid(WinterBrushes.Rgb(210, 255, 255, 255))));
        }

        // Three winterberry clusters circling the wreath (~2:30, ~7:30, ~10:30).
        (double AngleDeg, double DeltaDeg, double R)[] berries =
        [
            (18, 0, 1.15), (18, 10, 0.90),
            (122, 0, 1.15), (122, -10, 0.92), (122, 9, 0.85),
            (224, 0, 1.15), (224, 10, 0.90),
        ];
        foreach (var (angleDeg, deltaDeg, r) in berries)
        {
            var rad = (angleDeg + deltaDeg) * Math.PI / 180.0;
            var offset = deltaDeg == 0 ? -0.35 : 0.75;
            var rx = cx + Math.Cos(rad) * (radius + offset);
            var ry = cy + Math.Sin(rad) * (radius + offset);
            AddBerry(boughHost, fit, rx, ry, r, dark);
        }

        // Crown crimson ribbon bow at 12 o'clock (matches WinterBellAccent ribbon tones).
        var ribbon = dark ? WinterBrushes.Rgb(255, 0xD9, 0x73, 0x6F) : WinterBrushes.Rgb(255, 0xB8, 0x4A, 0x48);
        var ribbonDark = dark ? WinterBrushes.Rgb(255, 0xBD, 0x57, 0x54) : WinterBrushes.Rgb(255, 0x95, 0x3B, 0x39);
        var bowY = cy - radius + 0.2;

        // Flowing ribbon tails with crisp notched ends.
        var tails = fit.Clone()
            .M(cx - 0.5, bowY + 0.5).L(cx - 3.6, bowY + 4.8).L(cx - 2.3, bowY + 4.3).L(cx - 1.5, bowY + 5.2).L(cx - 0.1, bowY + 1.1).Z()
            .M(cx + 0.5, bowY + 0.5).L(cx + 3.6, bowY + 4.8).L(cx + 2.3, bowY + 4.3).L(cx + 1.5, bowY + 5.2).L(cx + 0.1, bowY + 1.1).Z();
        boughHost.Children.Add(FillPath(tails, WinterBrushes.Solid(ribbonDark)));

        // Sculpted left and right bow loops.
        var loops = fit.Clone()
            .M(cx, bowY).C(cx - 1.6, bowY - 2.6, cx - 5.2, bowY - 2.5, cx - 5.0, bowY - 0.3).C(cx - 4.8, bowY + 1.7, cx - 1.6, bowY + 1.3, cx, bowY).Z()
            .M(cx, bowY).C(cx + 1.6, bowY - 2.6, cx + 5.2, bowY - 2.5, cx + 5.0, bowY - 0.3).C(cx + 4.8, bowY + 1.7, cx + 1.6, bowY + 1.3, cx, bowY).Z();
        boughHost.Children.Add(FillPath(loops, WinterBrushes.Solid(ribbon)));

        // Center knot and subtle highlight.
        boughHost.Children.Add(FillPath(fit.Clone().Dot(cx, bowY + 0.1, 1.25), WinterBrushes.Solid(ribbonDark)));
        boughHost.Children.Add(FillPath(fit.Clone().Dot(cx - 0.38, bowY - 0.30, 0.36), WinterBrushes.Solid(WinterBrushes.Rgb(190, 255, 255, 255))));
    }

    private void AddBerry(Canvas host, WinterPathPen fit, double x, double y, double radius, bool dark)
    {
        var berry = dark ? WinterBrushes.Rgb(255, 0xD6, 0x6D, 0x6D) : WinterBrushes.Rgb(255, 0xB8, 0x4A, 0x4A);
        host.Children.Add(FillPath(fit.Clone().Dot(x, y, radius), WinterBrushes.Solid(berry)));
        host.Children.Add(FillPath(fit.Clone().Dot(x - radius * 0.32, y - radius * 0.34, radius * 0.28), WinterBrushes.Solid(WinterBrushes.Rgb(200, 255, 255, 255))));
    }

    private static double Quad(double t, double p0, double p1, double p2)
    {
        var inverse = 1 - t;
        return inverse * inverse * p0 + 2 * inverse * t * p1 + t * t * p2;
    }
}

/// <summary>
/// A minimalist Nordic reindeer silhouette: graceful standing profile, crisp branching antlers,
/// slim legs and a frosted back, grounded in a small snow drift. Never cartoony, never glowing.
/// </summary>
public sealed partial class WinterReindeerAccent : WinterOrnamentCanvas
{
    private const double BoxWidth = 24;
    private const double BoxHeight = 22;

    /// <summary>"Right" (default) or "Left": the direction the silhouette faces.</summary>
    public string Facing { get; set; } = "Right";

    /// <summary>A tiny four-point glint near the antlers.</summary>
    public bool ShowSparkle { get; set; } = true;

    /// <summary>Antlers on the stag; off for a companion fawn.</summary>
    public bool ShowAntlers { get; set; } = true;

    /// <summary>Extra size factor on top of the fitted design box.</summary>
    public double OrnamentScale { get; set; } = 1.0;

    private (double Width, double Height, bool Dark, bool Mirror, bool Sparkle, bool Antlers)? lastDrawn;

    protected override void Redraw()
    {
        var width = ActualWidth > 0 ? ActualWidth : (double.IsNaN(Width) ? 0 : Width);
        var height = ActualHeight > 0 ? ActualHeight : (double.IsNaN(Height) ? 0 : Height);
        if (width < 12 || height < 12) return;

        var dark = Dark;
        var mirror = string.Equals(Facing, "Left", StringComparison.OrdinalIgnoreCase);
        var key = (Math.Round(width, 1), Math.Round(height, 1), dark, mirror, ShowSparkle, ShowAntlers);
        if (lastDrawn == key && Children.Count > 0) return;
        lastDrawn = key;
        Children.Clear();

        var fit = WinterPathPen.Fit(width, height, BoxWidth, BoxHeight, mirror, bottomAlign: true, extra: OrnamentScale);
        var bodyTop = dark ? WinterBrushes.Rgb(255, 0xCB, 0xDF, 0xEE) : WinterBrushes.Rgb(255, 0x4C, 0x66, 0x7A);
        var bodyLow = dark ? WinterBrushes.Rgb(255, 0x93, 0xB1, 0xC7) : WinterBrushes.Rgb(255, 0x33, 0x48, 0x59);
        var leg = dark ? WinterBrushes.Rgb(255, 0x9E, 0xBB, 0xD0) : WinterBrushes.Rgb(255, 0x36, 0x4C, 0x5E);
        var farLeg = dark ? WinterBrushes.Rgb(190, 0xA9, 0xC5, 0xD9) : WinterBrushes.Rgb(190, 0x4C, 0x66, 0x7A);
        var antler = dark ? WinterBrushes.Rgb(255, 0xE3, 0xC4, 0x89) : WinterBrushes.Rgb(255, 0x9C, 0x7B, 0x4A);
        var farAntler = dark ? WinterBrushes.Rgb(200, 0xD8, 0xB8, 0x7E) : WinterBrushes.Rgb(200, 0xA8, 0x8A, 0x5C);
        var frost = dark ? WinterBrushes.Rgb(170, 245, 250, 255) : WinterBrushes.Rgb(205, 255, 255, 255);
        var nose = dark ? WinterBrushes.Rgb(240, 0xF0, 0xD4, 0x9C) : WinterBrushes.Rgb(235, 0xC9, 0xA2, 0x5A);

        // The animal sways around its hooves and hops inside that; the drift under it stays put.
        var ground = fit.Map(12.0, 21.0);
        poseSway = new RotateTransform { CenterX = ground.X, CenterY = ground.Y };
        poseHop = new TranslateTransform();
        poseHost = new Canvas { Width = width, Height = height, IsHitTestVisible = false, RenderTransform = poseSway };
        var hop = new Canvas { Width = width, Height = height, IsHitTestVisible = false, RenderTransform = poseHop };
        poseHost.Children.Add(hop);
        Children.Add(poseHost);
        sparklePath = null;

        // Far legs and the far antler sit behind the body.
        hop.Children.Add(StrokePath(fit.Clone().M(5.8, 12.9).L(4.5, 16.6).L(4.9, 21.0), farLeg, 0.8 * fit.Scale));
        hop.Children.Add(StrokePath(fit.Clone().M(15.6, 13.5).L(18.3, 15.4).L(17.5, 18.0), farLeg, 0.8 * fit.Scale));
        if (ShowAntlers)
        {
            hop.Children.Add(StrokePath(fit.Clone().M(17.9, 4.9).C(18.1, 3.8, 18.9, 3.2, 18.7, 2.0).M(18.7, 3.3).L(19.8, 2.5), farAntler, 0.6 * fit.Scale));
        }

        var body = fit.Clone()
            .M(4.7, 9.2)
            .C(6.0, 8.9, 9.0, 9.6, 12.0, 9.3)
            .C(13.2, 9.0, 14.6, 7.4, 16.0, 5.8)
            .C(16.6, 5.1, 17.0, 4.8, 17.4, 4.9)
            .C(18.2, 4.9, 19.5, 5.6, 20.5, 6.4)
            .C(21.0, 6.8, 20.8, 7.4, 20.1, 7.5)
            .C(19.4, 7.6, 18.6, 7.5, 18.0, 7.9)
            .C(17.5, 8.3, 17.3, 9.1, 17.2, 9.9)
            .C(17.1, 10.9, 17.4, 11.9, 17.1, 12.7)
            .C(16.9, 13.5, 16.2, 14.1, 15.2, 14.2)
            .C(13.4, 14.4, 10.6, 13.9, 8.2, 13.5)
            .C(6.4, 13.2, 4.9, 13.4, 4.3, 12.2)
            .C(3.8, 11.0, 3.9, 9.8, 4.7, 9.2)
            .Z();
        hop.Children.Add(FillPath(body, WinterBrushes.Vertical(bodyTop, bodyLow)));

        // Near legs, tail and ear: slim round-capped strokes keep the silhouette delicate.
        hop.Children.Add(StrokePath(fit.Clone().M(6.6, 12.6).L(5.4, 16.4).L(6.2, 21.0), leg, 0.95 * fit.Scale));
        hop.Children.Add(StrokePath(fit.Clone().M(16.4, 13.3).L(16.5, 17.3).L(16.6, 21.0), leg, 0.95 * fit.Scale));
        hop.Children.Add(StrokePath(fit.Clone().M(4.6, 9.7).L(3.5, 10.9), leg, 1.0 * fit.Scale));
        hop.Children.Add(StrokePath(fit.Clone().M(16.6, 5.4).L(15.7, 5.0), leg, 0.9 * fit.Scale));

        // The near antler sweeps back, then curls forward at the tip.
        if (ShowAntlers)
        {
            hop.Children.Add(StrokePath(fit.Clone()
                .M(17.5, 5.0).C(16.9, 4.0, 15.6, 3.5, 15.2, 2.3).C(15.0, 1.7, 15.4, 1.2, 16.0, 1.1)
                .M(16.5, 3.9).L(17.6, 2.8)
                .M(15.4, 3.0).L(14.5, 1.8), antler, 0.7 * fit.Scale));
        }

        // A frosted back and a whisper of warm champagne on the nose.
        hop.Children.Add(StrokePath(fit.Clone().M(5.0, 9.1).C(6.2, 8.8, 9.0, 9.5, 12.0, 9.2).C(13.1, 8.9, 14.3, 7.6, 15.4, 6.4), frost, 0.7 * fit.Scale));
        hop.Children.Add(FillPath(fit.Clone().Dot(20.3, 6.6, 0.5), WinterBrushes.Solid(nose)));

        if (ShowSparkle)
        {
            var glint = dark ? WinterBrushes.Rgb(225, 0xEA, 0xF6, 0xFF) : WinterBrushes.Rgb(220, 0xB4, 0xDA, 0xF5);
            var centre = fit.Map(12.0, 3.2);
            sparklePath = FillPath(fit.Clone().Sparkle(12.0, 3.2, 1.5), WinterBrushes.Solid(glint));
            sparklePath.RenderTransform = new ScaleTransform { CenterX = centre.X, CenterY = centre.Y };
            hop.Children.Add(sparklePath);
        }

        var mound = fit.Clone()
            .M(2.0, 21.3).Q(6.0, 19.9, 10.0, 20.5).Q(14.0, 19.7, 18.0, 20.5).Q(21.0, 20.0, 22.4, 21.3)
            .L(22.4, 22.0).L(2.0, 22.0).Z();
        Children.Add(FillPath(mound, WinterBrushes.Snow(dark)));
        EnsureIdle();
    }
}

/// <summary>
/// A pair of tilted antique champagne-brass bells crowned with a tiny ribbon bow and a miniature
/// spruce knot. Sways as a slow pendulum around the knot when motion is allowed; stops at once
/// when hidden, suspended, unloaded or when Windows reduces motion.
/// </summary>
public sealed partial class WinterBellAccent : WinterOrnamentCanvas
{
    private const double BoxWidth = 19;
    private const double BoxHeight = 15.5;
    private const double KnotX = 9.5;
    private const double KnotY = 3.0;
    private const double BellScale = 1.0;

    /// <summary>Extra size factor on top of the fitted design box.</summary>
    public double OrnamentScale { get; set; } = 1.0;

    /// <summary>Half of the pendulum swing in degrees; the charm never swings further.</summary>
    public double SwayDegrees { get; set; } = 3.5;

    /// <summary>Full swing period in seconds; one direction takes half of it.</summary>
    public double SwaySeconds { get; set; } = 5.6;

    private readonly List<Storyboard> animations = [];
    private (double Width, double Height, bool Dark, bool MotionOn)? lastDrawn;

    protected override void Redraw()
    {
        var width = ActualWidth > 0 ? ActualWidth : (double.IsNaN(Width) ? 0 : Width);
        var height = ActualHeight > 0 ? ActualHeight : (double.IsNaN(Height) ? 0 : Height);
        if (width < 12 || height < 12) return;

        var dark = Dark;
        var motionOn = Motion.Enabled;
        var key = (Math.Round(width, 1), Math.Round(height, 1), dark, motionOn);
        if (lastDrawn == key && Children.Count > 0) return;
        lastDrawn = key;

        StopAnimations();
        Children.Clear();

        var fit = WinterPathPen.Fit(width, height, BoxWidth, BoxHeight, mirror: false, bottomAlign: false, extra: OrnamentScale);
        var knot = fit.Map(KnotX, KnotY);
        var sway = new RotateTransform { CenterX = knot.X, CenterY = knot.Y };
        var host = new Canvas { Width = width, Height = height, IsHitTestVisible = false, RenderTransform = sway };
        // A second pivot at the same knot lets a hover or press ring the bells on top of the ambient sway.
        chime = new RotateTransform { CenterX = knot.X, CenterY = knot.Y };
        chimeHost = new Canvas { Width = width, Height = height, IsHitTestVisible = false, RenderTransform = chime };
        host.Children.Add(chimeHost);
        var atKnot = new WinterPathPen(fit.Scale, false, knot.X, knot.Y);

        var needle = dark ? WinterBrushes.Rgb(255, 0x6C, 0xA6, 0x90) : WinterBrushes.Rgb(255, 0x34, 0x62, 0x52);
        chimeHost.Children.Add(StrokePath(atKnot.Clone().M(0, 0).L(-2.6, -1.7).M(0, 0).L(2.6, -1.7).M(0, 0).L(-1.2, -2.3).M(0, 0).L(1.2, -2.3), needle, 0.75 * fit.Scale));

        var ribbon = dark ? WinterBrushes.Rgb(255, 0xD9, 0x73, 0x6F) : WinterBrushes.Rgb(255, 0xB5, 0x50, 0x4E);
        var knotColor = dark ? WinterBrushes.Rgb(255, 0xC2, 0x5C, 0x59) : WinterBrushes.Rgb(255, 0x9A, 0x3F, 0x3E);
        chimeHost.Children.Add(FillPath(atKnot.Clone()
            .M(0, 0.1).C(-0.9, -1.4, -3.3, -1.6, -3.5, -0.3).C(-3.6, 0.9, -1.1, 0.8, 0, 0.1).Z()
            .M(0, 0.1).C(0.9, -1.4, 3.3, -1.6, 3.5, -0.3).C(3.6, 0.9, 1.1, 0.8, 0, 0.1).Z(), WinterBrushes.Solid(ribbon)));
        chimeHost.Children.Add(FillPath(atKnot.Clone().Dot(0, 0.1, 0.8), WinterBrushes.Solid(knotColor)));

        var rim = dark ? WinterBrushes.Rgb(180, 0x6E, 0x50, 0x24) : WinterBrushes.Rgb(170, 0x7A, 0x55, 0x2A);
        var glint = dark ? WinterBrushes.Rgb(165, 255, 255, 255) : WinterBrushes.Rgb(150, 255, 255, 255);
        // The pair tilts outward from the knot: the darker bell stands back, the brighter one in front.
        AddBell(chimeHost, fit, knot, -1.7, 0.9, 16,
            dark ? WinterBrushes.Rgb(255, 0xDF, 0xBE, 0x7D) : WinterBrushes.Rgb(255, 0xB8, 0x8B, 0x48),
            dark ? WinterBrushes.Rgb(255, 0xA9, 0x83, 0x4A) : WinterBrushes.Rgb(255, 0x8F, 0x67, 0x35),
            rim, glint,
            dark ? WinterBrushes.Rgb(255, 0xB9, 0x92, 0x4E) : WinterBrushes.Rgb(255, 0x8F, 0x67, 0x35));
        AddBell(chimeHost, fit, knot, 1.7, 0.7, -13,
            dark ? WinterBrushes.Rgb(255, 0xF6, 0xE2, 0xB4) : WinterBrushes.Rgb(255, 0xE2, 0xC4, 0x88),
            dark ? WinterBrushes.Rgb(255, 0xD2, 0xA9, 0x62) : WinterBrushes.Rgb(255, 0xB8, 0x8B, 0x48),
            rim, glint,
            dark ? WinterBrushes.Rgb(255, 0xC8, 0xA2, 0x5A) : WinterBrushes.Rgb(255, 0x96, 0x6B, 0x3A));

        Children.Add(host);
        if (!motionOn) return;

        var swing = new DoubleAnimation
        {
            From = -SwayDegrees,
            To = SwayDegrees,
            Duration = TimeSpan.FromSeconds(Math.Max(1.0, SwaySeconds / 2)),
            BeginTime = TimeSpan.Zero,
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut },
        };
        Storyboard.SetTarget(swing, sway);
        Storyboard.SetTargetProperty(swing, nameof(RotateTransform.Angle));
        var board = new Storyboard { Children = { swing } };
        board.Begin();
        animations.Add(board);
    }

    protected override void OnDeactivated()
    {
        StopAnimations();
        ring?.Stop();
        ring = null;
        lastDrawn = null;
    }

    private static void AddBell(Canvas host, WinterPathPen fit, Point knot, double offsetX, double offsetY, double rotation,
        Color top, Color low, Color rim, Color glint, Color clapper)
    {
        var pen = new WinterPathPen(fit.Scale * BellScale, false,
            knot.X + offsetX * fit.Scale, knot.Y + offsetY * fit.Scale, rotation);

        // The clapper first, so the flared lip overlaps it.
        host.Children.Add(FillPath(pen.Clone().Dot(0.0, 9.7, 0.95), WinterBrushes.Solid(clapper)));
        host.Children.Add(FillPath(pen.Clone()
            .M(-0.9, 0.0)
            .C(-0.9, -0.7, 0.9, -0.7, 0.9, 0.0)
            .C(1.9, 1.0, 2.5, 3.0, 2.7, 5.4)
            .C(2.8, 6.5, 3.5, 7.3, 4.2, 7.8)
            .C(4.4, 8.5, 3.4, 8.9, 0.0, 8.9)
            .C(-3.4, 8.9, -4.4, 8.5, -4.2, 7.8)
            .C(-3.5, 7.3, -2.8, 6.5, -2.7, 5.4)
            .C(-2.5, 3.0, -1.9, 1.0, -0.9, 0.0)
            .Z(), WinterBrushes.Vertical(top, low)));
        host.Children.Add(StrokePath(pen.Clone().M(-3.9, 7.4).C(-2.6, 8.1, 2.6, 8.1, 3.9, 7.4), rim, 0.55 * pen.Scale));
        // A crisp specular crescent; no glow anywhere.
        host.Children.Add(FillPath(pen.Clone()
            .M(-1.4, 1.5).C(-2.1, 2.9, -2.4, 4.4, -2.5, 5.6).C(-2.0, 4.8, -1.7, 3.2, -1.0, 1.7).Z(),
            WinterBrushes.Solid(glint)));
    }

    private void StopAnimations()
    {
        foreach (var board in animations) board.Stop();
        animations.Clear();
    }
}
