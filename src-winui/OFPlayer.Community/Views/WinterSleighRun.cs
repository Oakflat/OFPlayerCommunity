using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Windows.UI;
using Path = Microsoft.UI.Xaml.Shapes.Path;

namespace OFPlayer_WinUI.Views;

/// <summary>
/// A restrained Nordic sleigh pulled by a tandem reindeer team, authored once in a 92 x 26 design
/// box facing right. It rests on the playback bar snow ridge while paused and gallops across the
/// bar in randomized passes while the music plays. Vector art never depends on the bar width, so a
/// sidebar toggle or window resize only re-clips and re-seats the craft; all behaviour lives in
/// <c>WinterSleighRun.Motion.cs</c>.
/// </summary>
public sealed partial class WinterSleighRun : WinterOrnamentCanvas
{
    private const double TeamWidth = 92;
    private const double TeamHeight = 26;
    private const double GroundY = 26;
    private const double BaseTop = 3.0;
    private const double NarrowBar = 260;
    private const double HiddenBar = 110;

    /// <summary>One reindeer's articulated gallop rig: body bob and pitch plus two leg pivots.</summary>
    private sealed class Deer
    {
        public TranslateTransform Bob { get; } = new();
        public RotateTransform Pitch { get; } = new();
        public RotateTransform Front { get; } = new();
        public RotateTransform Back { get; } = new();
    }

    private readonly Deer lead = new();
    private readonly Deer trail = new();
    private readonly RotateTransform sleighPitch = new();
    private readonly TranslateTransform teamTranslate = new() { X = 0, Y = BaseTop };
    private readonly ScaleTransform teamFlip = new() { CenterX = TeamWidth / 2, CenterY = TeamHeight / 2, ScaleX = -1 };
    private (bool Dark, bool MotionOn)? lastDrawn;
    private Canvas? teamHost;
    private Path? sparklePath;
    private ScaleTransform? sparkleScale;

    protected override void Redraw()
    {
        var height = ActualHeight > 0 ? ActualHeight : (double.IsNaN(Height) ? 0 : Height);
        if (height < 12) return;

        var dark = Dark;
        var motionOn = Motion.Enabled;
        var key = (dark, motionOn);
        if (lastDrawn != key || Children.Count == 0)
        {
            lastDrawn = key;
            StopAll();
            stateSeeded = false;
            Children.Clear();
            BuildTeam(dark);
        }
        ApplyClip();
        SeedState(motionOn);
    }

    private void ApplyClip()
    {
        if (ActualWidth > 0 && ActualHeight > 0)
            Clip = new RectangleGeometry { Rect = new Rect(0, 0, ActualWidth, ActualHeight) };
    }

    private void BuildTeam(bool dark)
    {
        sparklePath = null;
        sparkleScale = null;

        // Two nested layers keep the mirror and the traversal independent: the outer host carries
        // the canvas-space position and opacity, the inner one mirrors the craft around its centre.
        teamHost = new Canvas
        {
            Width = TeamWidth,
            Height = TeamHeight,
            IsHitTestVisible = false,
            Opacity = 1,
            RenderTransform = teamTranslate,
        };
        var mirror = new Canvas
        {
            Width = TeamWidth,
            Height = TeamHeight,
            IsHitTestVisible = false,
            RenderTransform = teamFlip,
        };
        teamHost.Children.Add(mirror);
        Children.Add(teamHost);

        BuildHarness(mirror, dark);
        BuildSleigh(mirror, dark);
        BuildReindeer(mirror, trail, 44.0, 0.95, dark, antlers: false, sparkle: false);
        BuildReindeer(mirror, lead, 66.0, 1.0, dark, antlers: true, sparkle: true);
    }

    /// <summary>Thin catenary traces from the sleigh shafts to each harness collar.</summary>
    private static void BuildHarness(Canvas host, bool dark)
    {
        var pen = new WinterPathPen(1.0, false, 0, 0);
        var trace = dark ? WinterBrushes.Rgb(205, 0xD8, 0xB8, 0x7E) : WinterBrushes.Rgb(200, 0xA8, 0x8A, 0x5C);
        host.Children.Add(StrokePath(pen
            .M(34.9, 15.2).Q(46.5, 20.4, 58.6, 15.4)
            .M(34.9, 14.6).Q(58.0, 22.0, 81.2, 14.9), trace, 0.62));
    }

    private void BuildSleigh(Canvas host, bool dark)
    {
        var pen = new WinterPathPen(1.0, false, 0, 0);
        sleighPitch.CenterX = 19.0;
        sleighPitch.CenterY = 25.2;
        var group = Layer(sleighPitch);
        host.Children.Add(group);

        var brassMuted = dark ? WinterBrushes.Rgb(215, 0xC8, 0xA6, 0x6E) : WinterBrushes.Rgb(210, 0x9E, 0x78, 0x3C);
        var hullTop = dark ? WinterBrushes.Rgb(255, 0x4B, 0x6C, 0x78) : WinterBrushes.Rgb(255, 0x2C, 0x44, 0x50);
        var hullLow = dark ? WinterBrushes.Rgb(255, 0x2E, 0x45, 0x52) : WinterBrushes.Rgb(255, 0x1B, 0x2B, 0x35);
        var parcelRed = dark ? WinterBrushes.Rgb(255, 0xC2, 0x5C, 0x59) : WinterBrushes.Rgb(255, 0x9A, 0x3F, 0x3E);
        var parcelPine = dark ? WinterBrushes.Rgb(255, 0x5E, 0x9B, 0x84) : WinterBrushes.Rgb(255, 0x31, 0x5E, 0x4E);
        var parcelCream = dark ? WinterBrushes.Rgb(255, 0xE7, 0xD8, 0xB8) : WinterBrushes.Rgb(255, 0xC6, 0xAA, 0x7A);
        var fir = dark ? WinterBrushes.Rgb(255, 0x4F, 0x8A, 0x74) : WinterBrushes.Rgb(255, 0x27, 0x4C, 0x3F);
        var firLight = dark ? WinterBrushes.Rgb(255, 0x7C, 0xB6, 0x9F) : WinterBrushes.Rgb(255, 0x3D, 0x6E, 0x5D);
        var berry = dark ? WinterBrushes.Rgb(255, 0xD6, 0x6D, 0x6D) : WinterBrushes.Rgb(255, 0xB8, 0x4A, 0x4A);
        var shine = WinterBrushes.Rgb(200, 255, 255, 255);

        // Champagne-brass runner with a curled front scroll, plus the two struts under the hull.
        group.Children.Add(StrokePath(pen.Clone()
            .M(3.6, 25.2).L(30.0, 25.2)
            .C(33.6, 25.2, 37.2, 23.2, 37.2, 20.2)
            .C(37.2, 18.0, 35.2, 16.9, 33.9, 17.8)
            .C(33.0, 18.4, 33.3, 19.6, 34.2, 19.9), Brass(dark), 1.15));
        group.Children.Add(StrokePath(pen.Clone()
            .M(9.6, 25.2).L(10.6, 20.0)
            .M(26.0, 25.2).L(24.8, 20.0), brassMuted, 0.7));

        // Cargo tucked behind the top lip: two wrapped parcels and a spruce bough with winterberries.
        group.Children.Add(FillPath(pen.Clone().M(12.2, 12.4).L(17.0, 12.4).L(17.0, 17.2).L(12.2, 17.2).Z(), WinterBrushes.Solid(parcelRed)));
        group.Children.Add(FillPath(pen.Clone().M(17.4, 13.8).L(21.2, 13.8).L(21.2, 17.2).L(17.4, 17.2).Z(), WinterBrushes.Solid(parcelPine)));
        group.Children.Add(FillPath(pen.Clone().M(21.6, 14.6).L(24.6, 14.6).L(24.6, 17.2).L(21.6, 17.2).Z(), WinterBrushes.Solid(parcelCream)));
        group.Children.Add(StrokePath(pen.Clone()
            .M(14.6, 12.4).L(14.6, 17.2).M(12.2, 14.4).L(17.0, 14.4)
            .M(19.3, 13.8).L(19.3, 17.2)
            .M(23.1, 14.6).L(23.1, 17.2), brassMuted, 0.5));
        group.Children.Add(StrokePath(pen.Clone().M(24.6, 16.8).Q(26.4, 13.8, 30.0, 12.2), fir, 0.7));
        group.Children.Add(StrokePath(pen.Clone()
            .M(25.6, 15.4).L(24.2, 13.4)
            .M(26.4, 14.5).L(25.6, 12.1)
            .M(27.4, 13.7).L(27.2, 11.3)
            .M(28.5, 13.0).L(29.0, 10.8)
            .M(29.5, 12.5).L(31.0, 11.2)
            .M(26.8, 14.3).L(28.6, 14.9), firLight, 0.62));
        group.Children.Add(FillPath(pen.Clone().Dot(29.8, 14.0, 0.95).Dot(27.7, 15.3, 0.78), WinterBrushes.Solid(berry)));
        group.Children.Add(FillPath(pen.Clone().Dot(29.5, 13.7, 0.28).Dot(27.5, 15.0, 0.24), WinterBrushes.Solid(shine)));

        // Sculpted slate-pine hull with a raised back and a rising prow, then the frosted top lip.
        group.Children.Add(FillPath(pen.Clone()
            .M(4.0, 13.6)
            .C(3.1, 16.2, 3.5, 19.0, 5.6, 20.2)
            .L(28.2, 20.2)
            .C(31.6, 20.1, 33.9, 18.0, 34.7, 14.4)
            .C(34.9, 13.6, 34.1, 13.2, 33.3, 13.7)
            .C(30.7, 15.4, 27.4, 16.4, 24.0, 16.4)
            .L(13.0, 16.4)
            .C(10.0, 16.4, 7.4, 15.4, 5.4, 13.6)
            .C(4.9, 13.1, 4.2, 13.1, 4.0, 13.6)
            .Z(), WinterBrushes.Vertical(hullTop, hullLow)));
        group.Children.Add(StrokePath(pen.Clone()
            .M(5.3, 13.5).C(7.4, 15.3, 10.0, 16.3, 13.0, 16.3)
            .L(24.0, 16.3)
            .C(27.4, 16.3, 30.7, 15.3, 33.4, 13.6), Frost(dark), 0.6));
    }

    private void BuildReindeer(Canvas host, Deer rig, double originX, double scale, bool dark, bool antlers, bool sparkle)
    {
        var pen = new WinterPathPen(scale, false, originX, GroundY - 21.0 * scale);
        var centre = pen.Map(12.5, 12.0);
        rig.Pitch.CenterX = centre.X;
        rig.Pitch.CenterY = centre.Y;
        var hip = pen.Map(6.2, 12.8);
        rig.Back.CenterX = hip.X;
        rig.Back.CenterY = hip.Y;
        var shoulder = pen.Map(16.0, 13.4);
        rig.Front.CenterX = shoulder.X;
        rig.Front.CenterY = shoulder.Y;

        var bodyTop = dark ? WinterBrushes.Rgb(255, 0xCB, 0xDF, 0xEE) : WinterBrushes.Rgb(255, 0x4C, 0x66, 0x7A);
        var bodyLow = dark ? WinterBrushes.Rgb(255, 0x93, 0xB1, 0xC7) : WinterBrushes.Rgb(255, 0x33, 0x48, 0x59);
        var leg = dark ? WinterBrushes.Rgb(255, 0x9E, 0xBB, 0xD0) : WinterBrushes.Rgb(255, 0x36, 0x4C, 0x5E);
        var farLeg = dark ? WinterBrushes.Rgb(190, 0xA9, 0xC5, 0xD9) : WinterBrushes.Rgb(190, 0x4C, 0x66, 0x7A);
        var antlerTone = dark ? WinterBrushes.Rgb(255, 0xE3, 0xC4, 0x89) : WinterBrushes.Rgb(255, 0x9C, 0x7B, 0x4A);
        var farAntler = dark ? WinterBrushes.Rgb(200, 0xD8, 0xB8, 0x7E) : WinterBrushes.Rgb(200, 0xA8, 0x8A, 0x5C);
        var nose = dark ? WinterBrushes.Rgb(240, 0xF0, 0xD4, 0x9C) : WinterBrushes.Rgb(235, 0xC9, 0xA2, 0x5A);
        var strap = dark ? WinterBrushes.Rgb(215, 0xD8, 0xB8, 0x7E) : WinterBrushes.Rgb(210, 0xA8, 0x8A, 0x5C);

        // The body group carries the gallop bob and pitch; the leg layers pivot behind the body so
        // a swinging leg never shows its joint over the silhouette.
        var body = Layer(new TransformGroup { Children = { rig.Bob, rig.Pitch } });
        host.Children.Add(body);

        var back = Layer(rig.Back);
        back.Children.Add(StrokePath(pen.Clone().M(5.8, 12.9).L(4.5, 16.6).L(4.9, 21.0), farLeg, 0.8 * scale));
        back.Children.Add(StrokePath(pen.Clone().M(6.6, 12.6).L(5.4, 16.4).L(6.2, 21.0), leg, 0.95 * scale));
        body.Children.Add(back);

        var front = Layer(rig.Front);
        front.Children.Add(StrokePath(pen.Clone().M(15.6, 13.5).L(18.3, 15.4).L(17.5, 18.0), farLeg, 0.8 * scale));
        front.Children.Add(StrokePath(pen.Clone().M(16.4, 13.3).L(16.5, 17.3).L(16.6, 21.0), leg, 0.95 * scale));
        body.Children.Add(front);

        if (antlers)
        {
            body.Children.Add(StrokePath(pen.Clone()
                .M(17.9, 4.9).C(18.1, 3.8, 18.9, 3.2, 18.7, 2.0).M(18.7, 3.3).L(19.8, 2.5), farAntler, 0.6 * scale));
        }

        body.Children.Add(FillPath(pen.Clone()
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
            .Z(), WinterBrushes.Vertical(bodyTop, bodyLow)));

        body.Children.Add(StrokePath(pen.Clone().M(4.6, 9.7).L(3.5, 10.9), leg, 1.0 * scale));
        body.Children.Add(StrokePath(pen.Clone().M(16.6, 5.4).L(15.7, 5.0), leg, 0.9 * scale));

        if (antlers)
        {
            body.Children.Add(StrokePath(pen.Clone()
                .M(17.5, 5.0).C(16.9, 4.0, 15.6, 3.5, 15.2, 2.3).C(15.0, 1.7, 15.4, 1.2, 16.0, 1.1)
                .M(16.5, 3.9).L(17.6, 2.8)
                .M(15.4, 3.0).L(14.5, 1.8), antlerTone, 0.7 * scale));
        }

        // A frosted ridge, a whisper of warm champagne on the nose, and the harness collar with its bell.
        body.Children.Add(StrokePath(pen.Clone()
            .M(5.0, 9.1).C(6.2, 8.8, 9.0, 9.5, 12.0, 9.2).C(13.1, 8.9, 14.3, 7.6, 15.4, 6.4), Frost(dark), 0.7 * scale));
        body.Children.Add(FillPath(pen.Clone().Dot(20.3, 6.6, 0.5), WinterBrushes.Solid(nose)));
        body.Children.Add(StrokePath(pen.Clone().M(14.4, 7.6).Q(15.5, 9.4, 16.5, 10.8), strap, 0.55 * scale));
        body.Children.Add(FillPath(pen.Clone().Dot(15.5, 9.7, 0.85), WinterBrushes.Solid(Brass(dark))));
        body.Children.Add(FillPath(pen.Clone().Dot(15.2, 9.4, 0.26), WinterBrushes.Solid(WinterBrushes.Rgb(200, 255, 255, 255))));

        if (sparkle)
        {
            var at = pen.Map(12.0, 3.2);
            var glint = dark ? WinterBrushes.Rgb(225, 0xEA, 0xF6, 0xFF) : WinterBrushes.Rgb(220, 0xB4, 0xDA, 0xF5);
            sparkleScale = new ScaleTransform { CenterX = at.X, CenterY = at.Y };
            sparklePath = FillPath(pen.Clone().Sparkle(12.0, 3.2, 1.5), WinterBrushes.Solid(glint));
            sparklePath.RenderTransform = sparkleScale;
            body.Children.Add(sparklePath);
        }
    }

    private static Canvas Layer(Transform transform) => new()
    {
        Width = TeamWidth,
        Height = TeamHeight,
        IsHitTestVisible = false,
        RenderTransform = transform,
    };

    private static Color Frost(bool dark) => dark
        ? WinterBrushes.Rgb(170, 245, 250, 255)
        : WinterBrushes.Rgb(205, 255, 255, 255);

    private static Color Brass(bool dark) => dark
        ? WinterBrushes.Rgb(255, 0xEA, 0xD0, 0x9A)
        : WinterBrushes.Rgb(255, 0xC6, 0x9C, 0x52);
}
