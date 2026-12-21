using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;

namespace OFPlayer_WinUI.Views;

/// <summary>
/// Gait and idle half of the sleigh run: the pure-GPU articulated gallop (leg pivots, body bob and
/// pitch, runner pitch) and the calm resting breath. Every animation here is a repeating Storyboard
/// on a transform, so nothing is ever computed per frame.
/// </summary>
public sealed partial class WinterSleighRun
{
    /// <summary>Returns every articulated joint to its neutral pose after a board is stopped.</summary>
    private void ResetPose()
    {
        foreach (var rig in new[] { lead, trail })
        {
            rig.Bob.Y = 0;
            rig.Pitch.Angle = 0;
            rig.Front.Angle = 0;
            rig.Back.Angle = 0;
        }
        sleighPitch.Angle = 0;
    }

    /// <summary>
    /// Starts the articulated gallop. <paramref name="cycle"/> is one full stride in seconds, and
    /// <paramref name="speedRatio"/> slows the same rig down to a trot for the glide back to rest.
    /// </summary>
    private void StartGallop(double cycle, double speedRatio)
    {
        gallopBoard?.Stop();
        var half = TimeSpan.FromSeconds(cycle / 2);
        var board = new Storyboard();

        void Swing(RotateTransform target, double from, double to, double begin = 0)
        {
            var swing = new DoubleAnimation
            {
                From = from,
                To = to,
                Duration = half,
                BeginTime = TimeSpan.FromSeconds(begin),
                AutoReverse = true,
                RepeatBehavior = RepeatBehavior.Forever,
                EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut },
            };
            Storyboard.SetTarget(swing, target);
            Storyboard.SetTargetProperty(swing, nameof(RotateTransform.Angle));
            board.Children.Add(swing);
        }

        void Bob(TranslateTransform target, double depth, double begin)
        {
            var bob = new DoubleAnimation
            {
                From = 0,
                To = -depth,
                Duration = half,
                BeginTime = TimeSpan.FromSeconds(begin),
                AutoReverse = true,
                RepeatBehavior = RepeatBehavior.Forever,
                EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut },
            };
            Storyboard.SetTarget(bob, target);
            Storyboard.SetTargetProperty(bob, nameof(TranslateTransform.Y));
            board.Children.Add(bob);
        }

        // Front and hind legs swing half a stride apart; the trailing deer runs a beat behind the stag.
        Swing(lead.Front, -18, 18, 0);
        Swing(lead.Back, 18, -18, 0);
        Swing(lead.Pitch, -3.5, 3.5, 0);
        var lag = cycle * 0.22;
        Swing(trail.Front, -18, 18, lag);
        Swing(trail.Back, 18, -18, lag);
        Swing(trail.Pitch, -3.5, 3.5, lag);
        Swing(sleighPitch, -1.8, 1.8, cycle * 0.14);
        Bob(lead.Bob, 1.2, 0);
        Bob(trail.Bob, 1.0, lag);

        board.SpeedRatio = speedRatio;
        gallopBoard = board;
        board.Begin();
    }

    /// <summary>The calm resting state: a slow breath on both animals and a breathing antler glint.</summary>
    private void StartIdle()
    {
        idleBoard?.Stop();
        idleBoard = null;
        if (!Motion.Enabled || !ShouldDisplay) return;
        var board = new Storyboard();

        void Breath(TranslateTransform target, double depth, double seconds, double begin)
        {
            var breath = new DoubleAnimation
            {
                From = 0,
                To = -depth,
                Duration = TimeSpan.FromSeconds(seconds),
                BeginTime = TimeSpan.FromSeconds(begin),
                AutoReverse = true,
                RepeatBehavior = RepeatBehavior.Forever,
                EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut },
            };
            Storyboard.SetTarget(breath, target);
            Storyboard.SetTargetProperty(breath, nameof(TranslateTransform.Y));
            board.Children.Add(breath);
        }

        Breath(lead.Bob, 0.45, 2.6, 0);
        Breath(trail.Bob, 0.40, 2.6, 0.9);

        if (sparklePath is { } glint)
        {
            var breathe = new DoubleAnimation
            {
                From = 0.35,
                To = 0.95,
                Duration = TimeSpan.FromSeconds(1.3),
                AutoReverse = true,
                RepeatBehavior = RepeatBehavior.Forever,
                EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut },
            };
            Storyboard.SetTarget(breathe, glint);
            Storyboard.SetTargetProperty(breathe, nameof(UIElement.Opacity));
            board.Children.Add(breathe);
        }

        if (sparkleScale is { } pulse)
        {
            foreach (var axis in new[] { nameof(ScaleTransform.ScaleX), nameof(ScaleTransform.ScaleY) })
            {
                var grow = new DoubleAnimation
                {
                    From = 0.85,
                    To = 1.12,
                    Duration = TimeSpan.FromSeconds(1.3),
                    AutoReverse = true,
                    RepeatBehavior = RepeatBehavior.Forever,
                    EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut },
                };
                Storyboard.SetTarget(grow, pulse);
                Storyboard.SetTargetProperty(grow, axis);
                board.Children.Add(grow);
            }
        }

        idleBoard = board;
        board.Begin();
    }

    /// <summary>Builds one eased keyframed track; a null ease keeps the segment linear.</summary>
    private static DoubleAnimationUsingKeyFrames Keyframes(DependencyObject target, string property, double duration,
        params (double At, double Value, EasingFunctionBase? Ease)[] steps)
    {
        var frames = new DoubleAnimationUsingKeyFrames { Duration = TimeSpan.FromSeconds(duration) };
        foreach (var (at, value, ease) in steps)
        {
            frames.KeyFrames.Add(new EasingDoubleKeyFrame
            {
                KeyTime = TimeSpan.FromSeconds(at),
                Value = value,
                EasingFunction = ease,
            });
        }
        Storyboard.SetTarget(frames, target);
        Storyboard.SetTargetProperty(frames, property);
        return frames;
    }
}
