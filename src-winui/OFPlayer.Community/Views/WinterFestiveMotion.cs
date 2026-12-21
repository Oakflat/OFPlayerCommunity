using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Shapes;
using Path = Microsoft.UI.Xaml.Shapes.Path;

namespace OFPlayer_WinUI.Views;

/// <summary>
/// A slow winter breeze through the boughs, and a puff of powder shaken off the upper boughs when
/// the decorated control is hovered or pressed, or when the music starts.
/// </summary>
public sealed partial class WinterSpruceAccent
{
    private Canvas? boughHost;
    private RotateTransform? boughSway;
    private Storyboard? breeze;

    protected override void OnActivated()
    {
        AttachParentInteraction();
        EnsureBreeze();
    }

    protected override void OnDeactivated()
    {
        breeze?.Stop();
        breeze = null;
    }

    protected override void OnParentHover() => ShakeDust(3);

    protected override void OnParentPressed() => ShakeDust(4);

    protected override void OnPlaybackStateChanged(bool isPlaying, bool trackChanged)
    {
        if (isPlaying || trackChanged) ShakeDust(3);
    }

    private void EnsureBreeze()
    {
        breeze?.Stop();
        breeze = null;
        if (!Motion.Enabled || !ShouldDisplay || boughSway is null) return;
        var sway = new DoubleAnimation
        {
            From = -1.6,
            To = 1.6,
            Duration = TimeSpan.FromSeconds(2.3),
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
            EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut },
        };
        Storyboard.SetTarget(sway, boughSway);
        Storyboard.SetTargetProperty(sway, nameof(RotateTransform.Angle));
        breeze = new Storyboard { Children = { sway } };
        breeze.Begin();
    }

    private void ShakeDust(int count)
    {
        if (!Motion.Enabled || !ShouldDisplay || count <= 0) return;
        var variant = NormalizedVariant();
        var (boxWidth, boxHeight, bottomAlign) = variant switch
        {
            "Sprig" => (SprigBoxWidth, SprigBoxHeight, false),
            "Wreath" => (WreathBoxWidth, WreathBoxHeight, false),
            _ => (TreeBoxWidth, TreeBoxHeight, true),
        };
        var fit = WinterPathPen.Fit(ActualWidth, ActualHeight, boxWidth, boxHeight,
            mirror: false, bottomAlign: bottomAlign, extra: OrnamentScale);
        (double X, double Y)[] anchors = variant switch
        {
            "Sprig" => [(13.5, 4.6), (19.5, 4.4), (24.0, 5.6)],
            "Wreath" => [(10.5, 10.5), (23.5, 10.5), (17.0, 7.6), (11.5, 25.5)],
            _ => [(21.0, 5.0), (17.5, 8.6), (24.5, 8.2)],
        };

        var state = (uint)(ActualWidth * 31 + ActualHeight * 17 + count);
        var motes = new (double, double, double, double, double, double)[count];
        for (var i = 0; i < count; i++)
        {
            var (x, y) = anchors[i % anchors.Length];
            var at = fit.Map(x, y);
            var unit = NextUnit(ref state);
            var lift = NextUnit(ref state);
            motes[i] = (at.X, at.Y, (unit - 0.5) * 7, -(2.0 + lift * 3.5), 1.1 + lift * 0.9, 0.55 + lift * 0.3);
        }
        SpawnMotes(MoteBrush(), 560, motes);
    }
}

/// <summary>
/// A living reindeer: the antler star breathes, the animal sways gently on its hooves, and it
/// prances with a twinkle when the music starts, the track changes, or the bar is hovered.
/// </summary>
public sealed partial class WinterReindeerAccent
{
    private Canvas? poseHost;
    private RotateTransform? poseSway;
    private TranslateTransform? poseHop;
    private Path? sparklePath;
    private Storyboard? idle;
    private Storyboard? hopBoard;

    protected override void OnActivated()
    {
        AttachParentInteraction();
        EnsureIdle();
    }

    protected override void OnDeactivated()
    {
        idle?.Stop();
        idle = null;
        hopBoard?.Stop();
        hopBoard = null;
    }

    protected override void OnParentHover() => Hop();

    protected override void OnPlaybackStateChanged(bool isPlaying, bool trackChanged)
    {
        if (isPlaying || trackChanged) Hop();
    }

    private void EnsureIdle()
    {
        idle?.Stop();
        idle = null;
        if (!Motion.Enabled || !ShouldDisplay) return;
        var board = new Storyboard();

        if (poseSway is not null)
        {
            var sway = new DoubleAnimation
            {
                From = -2.2,
                To = 2.2,
                Duration = TimeSpan.FromSeconds(1.8),
                AutoReverse = true,
                RepeatBehavior = RepeatBehavior.Forever,
                EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut },
            };
            Storyboard.SetTarget(sway, poseSway);
            Storyboard.SetTargetProperty(sway, nameof(RotateTransform.Angle));
            board.Children.Add(sway);
        }

        if (sparklePath is { RenderTransform: ScaleTransform pulse })
        {
            var breathe = new DoubleAnimation
            {
                From = 0.35,
                To = 0.95,
                Duration = TimeSpan.FromSeconds(1.2),
                AutoReverse = true,
                RepeatBehavior = RepeatBehavior.Forever,
                EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut },
            };
            Storyboard.SetTarget(breathe, sparklePath);
            Storyboard.SetTargetProperty(breathe, nameof(UIElement.Opacity));
            board.Children.Add(breathe);

            foreach (var axis in new[] { nameof(ScaleTransform.ScaleX), nameof(ScaleTransform.ScaleY) })
            {
                var grow = new DoubleAnimation
                {
                    From = 0.85,
                    To = 1.12,
                    Duration = TimeSpan.FromSeconds(1.2),
                    AutoReverse = true,
                    RepeatBehavior = RepeatBehavior.Forever,
                    EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut },
                };
                Storyboard.SetTarget(grow, pulse);
                Storyboard.SetTargetProperty(grow, axis);
                board.Children.Add(grow);
            }
        }

        if (board.Children.Count == 0) return;
        idle = board;
        idle.Begin();
    }

    private void Hop()
    {
        if (!Motion.Enabled || !ShouldDisplay || poseHop is null) return;
        hopBoard?.Stop();
        var rise = new DoubleAnimationUsingKeyFrames { Duration = TimeSpan.FromSeconds(0.46) };
        rise.KeyFrames.Add(new EasingDoubleKeyFrame { KeyTime = TimeSpan.Zero, Value = 0 });
        rise.KeyFrames.Add(new EasingDoubleKeyFrame
        {
            KeyTime = TimeSpan.FromSeconds(0.17),
            Value = -3.5,
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        });
        rise.KeyFrames.Add(new EasingDoubleKeyFrame
        {
            KeyTime = TimeSpan.FromSeconds(0.46),
            Value = 0,
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn },
        });
        Storyboard.SetTarget(rise, poseHop);
        Storyboard.SetTargetProperty(rise, nameof(TranslateTransform.Y));
        hopBoard = new Storyboard { Children = { rise } };
        hopBoard.Begin();
        Twinkle();
    }

    private void Twinkle()
    {
        if (poseHost is null) return;
        var mirror = string.Equals(Facing, "Left", StringComparison.OrdinalIgnoreCase);
        var fit = WinterPathPen.Fit(ActualWidth, ActualHeight, BoxWidth, BoxHeight, mirror, bottomAlign: true, extra: OrnamentScale);
        var state = 97u;
        var motes = new (double, double, double, double, double, double)[3];
        for (var i = 0; i < motes.Length; i++)
        {
            var at = fit.Map(13.5 + i * 2.4, 2.6 + (i % 2) * 1.4);
            var unit = NextUnit(ref state);
            var lift = NextUnit(ref state);
            motes[i] = (at.X, at.Y, (unit - 0.5) * 6, -(1.5 + lift * 3), 1.0 + lift * 0.8, 0.75);
        }
        SpawnMotes(MoteBrush(), 480, motes);
    }
}

/// <summary>
/// An interactive chime: hovering or pressing the decorated control rings the bells in a damped
/// swing and pops two champagne-gold glints beside the rims, on top of the ambient sway.
/// </summary>
public sealed partial class WinterBellAccent
{
    private Canvas? chimeHost;
    private RotateTransform? chime;
    private Storyboard? ring;

    protected override void OnActivated() => AttachParentInteraction();

    protected override void OnParentHover() => Ring();

    protected override void OnParentPressed() => Ring();

    private void Ring()
    {
        if (!Motion.Enabled || !ShouldDisplay || chime is null || chimeHost is null) return;
        ring?.Stop();
        var swing = new DoubleAnimationUsingKeyFrames { Duration = TimeSpan.FromSeconds(1.1) };
        (double At, double Angle)[] steps = [(0.00, 0), (0.14, 12), (0.38, -8), (0.62, 4), (0.86, -1.5), (1.10, 0)];
        foreach (var (at, angle) in steps)
        {
            swing.KeyFrames.Add(new EasingDoubleKeyFrame
            {
                KeyTime = TimeSpan.FromSeconds(at),
                Value = angle,
                EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut },
            });
        }
        Storyboard.SetTarget(swing, chime);
        Storyboard.SetTargetProperty(swing, nameof(RotateTransform.Angle));
        ring = new Storyboard { Children = { swing } };
        ring.Begin();
        Glint(chimeHost);
    }

    private void Glint(Canvas host)
    {
        var fit = WinterPathPen.Fit(ActualWidth, ActualHeight, BoxWidth, BoxHeight, mirror: false, bottomAlign: false, extra: OrnamentScale);
        var knot = fit.Map(KnotX, KnotY);
        var gold = Dark ? WinterBrushes.Rgb(235, 0xF2, 0xD8, 0xA2) : WinterBrushes.Rgb(230, 0xC9, 0x9C, 0x4E);
        var board = new Storyboard();
        var created = new List<Path>(2);

        foreach (var side in new[] { -1.0, 1.0 })
        {
            var cx = knot.X + side * 6.4 * fit.Scale;
            var cy = knot.Y + (side < 0 ? 8.6 : 7.4) * fit.Scale;
            var grow = new ScaleTransform { CenterX = cx, CenterY = cy, ScaleX = 0.4, ScaleY = 0.4 };
            var glint = FillPath(new WinterPathPen(fit.Scale, false, cx, cy).Sparkle(0, 0, 1.7), WinterBrushes.Solid(gold));
            glint.RenderTransform = grow;
            glint.Opacity = 0;
            host.Children.Add(glint);
            created.Add(glint);

            var fade = new DoubleAnimationUsingKeyFrames { Duration = TimeSpan.FromSeconds(0.62) };
            fade.KeyFrames.Add(new EasingDoubleKeyFrame { KeyTime = TimeSpan.Zero, Value = 0 });
            fade.KeyFrames.Add(new EasingDoubleKeyFrame
            {
                KeyTime = TimeSpan.FromSeconds(0.16),
                Value = 0.95,
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            });
            fade.KeyFrames.Add(new EasingDoubleKeyFrame
            {
                KeyTime = TimeSpan.FromSeconds(0.62),
                Value = 0,
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn },
            });
            Storyboard.SetTarget(fade, glint);
            Storyboard.SetTargetProperty(fade, nameof(UIElement.Opacity));
            board.Children.Add(fade);

            foreach (var axis in new[] { nameof(ScaleTransform.ScaleX), nameof(ScaleTransform.ScaleY) })
            {
                var pop = new DoubleAnimation
                {
                    From = 0.4,
                    To = 1.0,
                    Duration = TimeSpan.FromSeconds(0.3),
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                };
                Storyboard.SetTarget(pop, grow);
                Storyboard.SetTargetProperty(pop, axis);
                board.Children.Add(pop);
            }
        }

        board.Completed += (_, _) =>
        {
            foreach (var glint in created)
            {
                if (ReferenceEquals(glint.Parent, host)) host.Children.Remove(glint);
            }
            animations.Remove(board);
        };
        animations.Add(board);
        board.Begin();
    }
}
