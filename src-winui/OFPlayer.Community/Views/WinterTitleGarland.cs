using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;

namespace OFPlayer_WinUI.Views;

/// <summary>
/// Delicate hairline-suspended Nordic pendants for the empty drag span of the title bar: a six-point
/// ice crystal, a miniature champagne bauble and a tiny spruce with a winterberry. Each thread
/// sways out of phase in the breeze and swings playfully when the pointer sweeps across the bar.
/// </summary>
public sealed partial class WinterHangingCharm : WinterOrnamentCanvas
{
    private const double BoxWidth = 120;
    private const double BoxHeight = 42;

    private readonly List<Storyboard> ambient = [];
    private readonly List<(RotateTransform Breeze, RotateTransform Sweep)> pendants = [];
    private Storyboard? sweepBoard;
    private (double Width, double Height, bool Dark, bool MotionOn)? lastDrawn;

    protected override void OnActivated() => AttachParentInteraction();

    protected override void OnParentHover() => Sweep();

    protected override void OnParentPressed() => Sweep();

    protected override void OnDeactivated()
    {
        StopAll();
        lastDrawn = null;
    }

    protected override void Redraw()
    {
        var width = ActualWidth > 0 ? ActualWidth : (double.IsNaN(Width) ? 0 : Width);
        var height = ActualHeight > 0 ? ActualHeight : (double.IsNaN(Height) ? 0 : Height);
        if (width < 20 || height < 12) return;

        var dark = Dark;
        var motionOn = Motion.Enabled;
        var key = (Math.Round(width, 1), Math.Round(height, 1), dark, motionOn);
        if (lastDrawn == key && Children.Count > 0) return;
        lastDrawn = key;

        StopAll();
        Children.Clear();
        pendants.Clear();

        var fit = WinterPathPen.Fit(width, height, BoxWidth, BoxHeight, mirror: false, bottomAlign: false);
        var thread = dark ? WinterBrushes.Rgb(155, 212, 236, 255) : WinterBrushes.Rgb(165, 108, 164, 214);
        var crystal = dark ? WinterBrushes.Rgb(245, 0xE4, 0xF3, 0xFF) : WinterBrushes.Rgb(242, 0x7A, 0xB8, 0xE6);
        var crystalCore = dark ? WinterBrushes.Rgb(235, 255, 255, 255) : WinterBrushes.Rgb(235, 240, 249, 255);
        var brassTop = dark ? WinterBrushes.Rgb(255, 0xF6, 0xE2, 0xB4) : WinterBrushes.Rgb(255, 0xE4, 0xC6, 0x8A);
        var brassLow = dark ? WinterBrushes.Rgb(255, 0xD2, 0xA9, 0x62) : WinterBrushes.Rgb(255, 0xB5, 0x87, 0x44);
        var brassRim = dark ? WinterBrushes.Rgb(195, 0x6E, 0x50, 0x24) : WinterBrushes.Rgb(185, 0x7A, 0x55, 0x2A);
        var firDark = dark ? WinterBrushes.Rgb(255, 0x4F, 0x8A, 0x74) : WinterBrushes.Rgb(255, 0x27, 0x4C, 0x3F);
        var firMid = dark ? WinterBrushes.Rgb(255, 0x67, 0xA4, 0x8E) : WinterBrushes.Rgb(255, 0x34, 0x62, 0x52);
        var snow = dark ? WinterBrushes.Rgb(215, 240, 248, 255) : WinterBrushes.Rgb(235, 255, 255, 255);
        var berry = dark ? WinterBrushes.Rgb(255, 0xD6, 0x6D, 0x6D) : WinterBrushes.Rgb(255, 0xB8, 0x4A, 0x4A);
        var shine = WinterBrushes.Rgb(dark ? (byte)185 : (byte)170, 255, 255, 255);

        // (thread x, drop length, pendant kind): 0 crystal, 1 bauble, 2 spruce and berry.
        (double X, double Drop, int Kind)[] layout = [(22, 12.5, 0), (60, 21.5, 1), (98, 15.5, 2)];
        foreach (var (x, drop, kind) in layout)
        {
            var top = fit.Map(x, 0);
            var breeze = new RotateTransform { CenterX = top.X, CenterY = top.Y };
            var sweep = new RotateTransform { CenterX = top.X, CenterY = top.Y };
            var outer = new Canvas { Width = width, Height = height, IsHitTestVisible = false, RenderTransform = breeze };
            var inner = new Canvas { Width = width, Height = height, IsHitTestVisible = false, RenderTransform = sweep };
            outer.Children.Add(inner);
            Children.Add(outer);
            pendants.Add((breeze, sweep));

            var atTop = new WinterPathPen(fit.Scale, false, top.X, top.Y);
            inner.Children.Add(StrokePath(atTop.Clone().M(0, 0).L(0, drop), thread, 0.95 * fit.Scale));
            var pen = new WinterPathPen(fit.Scale, false, top.X, top.Y + drop * fit.Scale);

            switch (kind)
            {
                case 0:
                    inner.Children.Add(FillPath(Crystal(pen.Clone(), 6.3), WinterBrushes.Solid(crystal)));
                    inner.Children.Add(FillPath(pen.Clone().Dot(0, 6.3, 1.35), WinterBrushes.Solid(crystalCore)));
                    break;
                case 1:
                    inner.Children.Add(FillPath(pen.Clone().M(-1.7, -0.5).L(1.7, -0.5).L(1.7, 1.4).L(-1.7, 1.4).Z(), WinterBrushes.Solid(brassRim)));
                    inner.Children.Add(FillPath(pen.Clone().Dot(0, 6.4, 5.9), WinterBrushes.Vertical(brassTop, brassLow)));
                    inner.Children.Add(StrokePath(pen.Clone().Dot(0, 6.4, 5.9), WinterBrushes.Rgb(dark ? (byte)65 : (byte)55, 0x7A, 0x55, 0x2A), 0.55 * fit.Scale));
                    inner.Children.Add(FillPath(pen.Clone().M(-2.8, 3.6).C(-4.0, 5.1, -4.0, 7.2, -3.0, 8.7).C(-3.2, 7.1, -2.8, 5.3, -1.7, 4.0).Z(), WinterBrushes.Solid(shine)));
                    break;
                default:
                    inner.Children.Add(FillPath(pen.Clone()
                        .M(0, 4.8).Q(-1.8, 8.5, -6.2, 12.6).Q(-2.8, 11.7, 0, 11.7).Q(2.8, 11.7, 6.2, 12.6).Q(1.8, 8.5, 0, 4.8).Z(),
                        WinterBrushes.Solid(firDark)));
                    inner.Children.Add(FillPath(pen.Clone()
                        .M(0, 0.4).Q(-1.5, 4.0, -4.8, 8.1).Q(-2.2, 7.3, 0, 7.3).Q(2.2, 7.3, 4.8, 8.1).Q(1.5, 4.0, 0, 0.4).Z(),
                        WinterBrushes.Solid(firMid)));
                    inner.Children.Add(FillPath(pen.Clone()
                        .M(0.2, 0.8).Q(-1.4, 3.6, -3.4, 6.4).Q(-1.5, 5.3, 0.2, 0.8).Z(),
                        WinterBrushes.Solid(snow)));
                    inner.Children.Add(FillPath(pen.Clone().Dot(3.6, 13.0, 1.85), WinterBrushes.Solid(berry)));
                    inner.Children.Add(FillPath(pen.Clone().Dot(3.0, 12.4, 0.55), WinterBrushes.Solid(shine)));
                    break;
            }
        }

        if (motionOn) StartAmbient();
    }

    /// <summary>A six-point ice crystal hanging just below the end of its thread.</summary>
    private static WinterPathPen Crystal(WinterPathPen pen, double radius)
    {
        for (var i = 0; i < 6; i++)
        {
            var outer = (i * 60 - 90) * Math.PI / 180.0;
            var inner = (i * 60 - 60) * Math.PI / 180.0;
            var ox = Math.Cos(outer) * radius;
            var oy = Math.Sin(outer) * radius + radius;
            var ix = Math.Cos(inner) * radius * 0.3;
            var iy = Math.Sin(inner) * radius * 0.3 + radius;
            if (i == 0) pen.M(ox, oy);
            else pen.L(ox, oy);
            pen.L(ix, iy);
        }
        return pen.Z();
    }

    private void StartAmbient()
    {
        for (var i = 0; i < pendants.Count; i++)
        {
            var sway = new DoubleAnimation
            {
                From = -2.5,
                To = 2.5,
                Duration = TimeSpan.FromSeconds(1.7 + i * 0.35),
                BeginTime = TimeSpan.FromSeconds(i * 0.45),
                AutoReverse = true,
                RepeatBehavior = RepeatBehavior.Forever,
                EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut },
            };
            Storyboard.SetTarget(sway, pendants[i].Breeze);
            Storyboard.SetTargetProperty(sway, nameof(RotateTransform.Angle));
            var board = new Storyboard { Children = { sway } };
            board.Begin();
            ambient.Add(board);
        }
    }

    private void Sweep()
    {
        if (!Motion.Enabled || !ShouldDisplay || pendants.Count == 0) return;
        sweepBoard?.Stop();
        var board = new Storyboard();
        (double At, double Angle)[] steps = [(0.00, 0), (0.18, 6), (0.45, -4), (0.72, 2), (1.20, 0)];
        for (var i = 0; i < pendants.Count; i++)
        {
            var swing = new DoubleAnimationUsingKeyFrames
            {
                Duration = TimeSpan.FromSeconds(1.2),
                BeginTime = TimeSpan.FromSeconds(i * 0.08),
            };
            foreach (var (at, angle) in steps)
            {
                swing.KeyFrames.Add(new EasingDoubleKeyFrame
                {
                    KeyTime = TimeSpan.FromSeconds(at),
                    Value = angle,
                    EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut },
                });
            }
            Storyboard.SetTarget(swing, pendants[i].Sweep);
            Storyboard.SetTargetProperty(swing, nameof(RotateTransform.Angle));
            board.Children.Add(swing);
        }
        sweepBoard = board;
        sweepBoard.Begin();
    }

    private void StopAll()
    {
        foreach (var board in ambient) board.Stop();
        ambient.Clear();
        sweepBoard?.Stop();
        sweepBoard = null;
    }
}
