using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;

namespace OFPlayer_WinUI.Views;

/// <summary>
/// Behaviour half of the sleigh run: a rest / run / wait state machine driven purely by Storyboards
/// and two short-lived timers. There is no per-frame rendering hook anywhere, so nothing survives
/// being hidden, suspended, unloaded or switched to reduced motion.
/// </summary>
public sealed partial class WinterSleighRun
{
    private const double SpeedMin = 135;
    private const double SpeedSpan = 95;

    private enum Phase { Resting, Running, Waiting }

    /// <summary>One traversal: an optional anticipation lean, the travel leg and an optional arc.</summary>
    private sealed class Pass
    {
        public double StartX;
        public double LeanDx;
        public double AnticipationSec;
        public double SpanSec;
        public double EndX;
        public double ArcRise;
        public bool Accelerating;
        public bool Rightward;
        public DateTimeOffset StartedAt;
        public double TotalSec => AnticipationSec + SpanSec;
    }

    private Phase phase = Phase.Resting;
    private Pass? pass;
    private Storyboard? runBoard;
    private Storyboard? gallopBoard;
    private Storyboard? idleBoard;
    private Storyboard? returnBoard;
    private DispatcherQueueTimer? waitTimer;
    private DispatcherQueueTimer? trailTimer;
    private DateTimeOffset waitUntil;
    private double restFraction = 0.60;
    private double currentX;
    private bool facingRight;
    private bool gliding;
    private bool stateSeeded;
    private int epoch;

    protected override void OnActivated() => AttachParentInteraction();

    protected override void OnDeactivated()
    {
        StopAll();
        lastDrawn = null;
        stateSeeded = false;
    }

    protected override void OnResizing()
    {
        ApplyClip();
        if (!stateSeeded)
        {
            SeedState(Motion.Enabled);
            return;
        }
        if (phase == Phase.Resting) SnapToRest();
    }

    protected override void OnParentHover() => Twinkle();

    protected override void OnParentPressed() => Twinkle();

    protected override void OnPlaybackStateChanged(bool isPlaying, bool trackChanged)
    {
        if (!ShouldDisplay || teamHost is null) return;
        if (!Motion.Enabled)
        {
            RestStatic();
            return;
        }
        if (!isPlaying)
        {
            ReturnToRest();
            return;
        }
        if (trackChanged)
        {
            if (phase == Phase.Running) SparklePuff();
            else if (phase == Phase.Waiting) NudgeWait();
            else BeginDeparture();
            return;
        }
        if (phase == Phase.Resting) BeginDeparture();
    }

    private void SeedState(bool motionOn)
    {
        if (teamHost is null) return;
        if (ActualWidth < 1)
        {
            teamHost.Opacity = 0;
            return;
        }
        if (!motionOn)
        {
            stateSeeded = true;
            RestStatic();
            return;
        }
        if (stateSeeded)
        {
            if (phase == Phase.Resting) SnapToRest();
            return;
        }
        stateSeeded = true;
        if (IsPlayingNow)
        {
            currentX = -TeamWidth - 16;
            teamHost.Opacity = 0;
            PlaceAt(currentX, 0);
            BeginWaiting(0.8 + Random.Shared.NextDouble() * 1.6);
            return;
        }
        RestStatic();
        StartIdle();
    }

    private void StopAll()
    {
        epoch++;
        gliding = false;
        runBoard?.Stop();
        runBoard = null;
        gallopBoard?.Stop();
        gallopBoard = null;
        idleBoard?.Stop();
        idleBoard = null;
        returnBoard?.Stop();
        returnBoard = null;
        StopTimers();
        ResetPose();
    }

    private void StopTimers()
    {
        waitTimer?.Stop();
        waitTimer = null;
        trailTimer?.Stop();
        trailTimer = null;
    }

    private void SetFacing(bool rightward)
    {
        facingRight = rightward;
        teamFlip.ScaleX = rightward ? 1 : -1;
    }

    private void PlaceAt(double x, double lift)
    {
        teamTranslate.X = x;
        teamTranslate.Y = BaseTop + lift;
    }

    private static double NextSpeed() => SpeedMin + Random.Shared.NextDouble() * SpeedSpan;

    private static double CadenceFor(double speed) =>
        Math.Clamp(0.46 - (speed - SpeedMin) / SpeedSpan * 0.14, 0.30, 0.46);

    private static double NextInterval() => Random.Shared.NextDouble() < 0.25
        ? 2.5 + Random.Shared.NextDouble() * 2.0
        : 4.5 + Random.Shared.NextDouble() * 10.0;

    /// <summary>The quiet right-of-centre span, clear of the spruce on the left and the bells on the right.</summary>
    private double RestX(double width)
    {
        if (width < NarrowBar) return Math.Max(0, (width - TeamWidth) / 2);
        var low = Math.Max(110, width * 0.48);
        var high = Math.Max(low, Math.Max(120, width - TeamWidth - 44));
        return Math.Clamp(width * restFraction, low, high);
    }

    private void RestStatic()
    {
        StopAll();
        phase = Phase.Resting;
        pass = null;
        SetFacing(false);
        var width = ActualWidth;
        currentX = RestX(width);
        if (teamHost is { } host) host.Opacity = width < HiddenBar ? 0 : 1;
        PlaceAt(currentX, 0);
    }

    /// <summary>Re-seats the resting craft in place during resize with zero Storyboard churn.</summary>
    private void SnapToRest()
    {
        if (gliding || teamHost is not { } host) return;
        var width = ActualWidth;
        var target = RestX(width);
        host.Opacity = width < HiddenBar ? 0 : 1;
        if (Math.Abs(target - currentX) < 0.25) return;
        returnBoard?.Stop();
        returnBoard = null;
        currentX = target;
        PlaceAt(target, 0);
    }

    private double CapturePosition()
    {
        if (phase != Phase.Running || pass is null) return 0;
        var elapsed = Math.Clamp((DateTimeOffset.UtcNow - pass.StartedAt).TotalSeconds, 0, pass.TotalSec);
        currentX = EstimateX(elapsed);
        return EstimateLift(elapsed);
    }

    /// <summary>Cancels the wait and trots the team back to a clean resting spot on the ridge.</summary>
    private void ReturnToRest()
    {
        if (teamHost is not { } host) return;
        var fromLift = CapturePosition();
        StopAll();
        phase = Phase.Resting;
        pass = null;

        var width = ActualWidth;
        if (width < HiddenBar)
        {
            host.Opacity = 0;
            currentX = RestX(width);
            PlaceAt(currentX, 0);
            return;
        }

        restFraction = 0.54 + Random.Shared.NextDouble() * 0.12;
        var target = RestX(width);
        var wasVisible = currentX > -TeamWidth + 1 && currentX < width - 1;
        var fromX = wasVisible ? currentX : (currentX > width / 2 ? width + TeamWidth : -TeamWidth);
        if (Math.Abs(target - fromX) < 1.0)
        {
            SetFacing(false);
            host.Opacity = 1;
            currentX = target;
            PlaceAt(target, 0);
            StartIdle();
            return;
        }

        SetFacing(target > fromX);
        currentX = target;
        host.Opacity = wasVisible ? 1 : 0;
        PlaceAt(fromX, wasVisible ? fromLift : 0);

        var duration = Math.Clamp(Math.Abs(target - fromX) / 150.0, 0.45, 1.5);
        var board = new Storyboard();
        board.Children.Add(Keyframes(teamTranslate, nameof(TranslateTransform.X), duration,
            (0.0, fromX, null), (duration, target, new CubicEase { EasingMode = EasingMode.EaseOut })));
        if (wasVisible && Math.Abs(fromLift) > 0.2)
        {
            board.Children.Add(Keyframes(teamTranslate, nameof(TranslateTransform.Y), duration,
                (0.0, BaseTop + fromLift, null), (duration * 0.55, BaseTop, new CubicEase { EasingMode = EasingMode.EaseOut })));
        }
        if (!wasVisible)
        {
            board.Children.Add(Keyframes(host, nameof(UIElement.Opacity), duration,
                (0.0, 0.0, null), (duration * 0.45, 1.0, new SineEase { EasingMode = EasingMode.EaseInOut })));
        }

        StartGallop(0.5, 0.72);
        gliding = true;
        var token = epoch;
        board.Completed += (_, _) =>
        {
            if (token != epoch) return;
            gliding = false;
            returnBoard = null;
            gallopBoard?.Stop();
            gallopBoard = null;
            ResetPose();
            StartIdle();
        };
        returnBoard = board;
        board.Begin();
    }

    /// <summary>The take-off from rest: a short lean back, then an accelerating run off the edge.</summary>
    private void BeginDeparture()
    {
        if (ActualWidth < HiddenBar) return;
        StopAll();
        var rightward = facingRight;
        var exitX = rightward ? ActualWidth + TeamWidth : -TeamWidth;
        var lean = rightward ? -2.2 : 2.2;
        var speed = NextSpeed();
        var fromX = currentX + lean;
        pass = new Pass
        {
            StartX = currentX,
            LeanDx = lean,
            AnticipationSec = 0.12 + Random.Shared.NextDouble() * 0.12,
            SpanSec = Math.Clamp(Math.Abs(exitX - fromX) / (speed * 1.15), 1.6, 4.6),
            EndX = exitX,
            Accelerating = true,
            Rightward = rightward,
        };
        StartRun(speed);
    }

    /// <summary>A fresh pass entering from a random side at a random cruise speed and cadence.</summary>
    private void BeginPass()
    {
        var width = ActualWidth;
        if (width < HiddenBar)
        {
            BeginWaiting(2.0);
            return;
        }
        StopAll();
        var rightward = Random.Shared.NextDouble() < 0.5;
        SetFacing(rightward);
        var speed = NextSpeed();
        var startX = rightward ? -TeamWidth : width + TeamWidth;
        pass = new Pass
        {
            StartX = startX,
            EndX = rightward ? width + TeamWidth : -TeamWidth,
            SpanSec = (width + TeamWidth * 2) / speed,
            ArcRise = Random.Shared.NextDouble() < 0.30 ? 3.5 + Random.Shared.NextDouble() * 3.0 : 0,
            Rightward = rightward,
        };
        currentX = startX;
        StartRun(speed);
    }

    private void StartRun(double speed)
    {
        if (pass is null || teamHost is not { } host) return;
        phase = Phase.Running;
        host.Opacity = 1;
        var total = pass.TotalSec;
        var board = new Storyboard();
        if (pass.AnticipationSec > 0)
        {
            board.Children.Add(Keyframes(teamTranslate, nameof(TranslateTransform.X), total,
                (0.0, pass.StartX, null),
                (pass.AnticipationSec, pass.StartX + pass.LeanDx, new SineEase { EasingMode = EasingMode.EaseInOut }),
                (total, pass.EndX, new SineEase { EasingMode = EasingMode.EaseIn })));
        }
        else
        {
            board.Children.Add(Keyframes(teamTranslate, nameof(TranslateTransform.X), total,
                (0.0, pass.StartX, null), (total, pass.EndX, null)));
        }

        if (pass.ArcRise > 0)
        {
            var ease = new SineEase { EasingMode = EasingMode.EaseInOut };
            board.Children.Add(Keyframes(teamTranslate, nameof(TranslateTransform.Y), total,
                (0.0, BaseTop, null), (total / 2, BaseTop - pass.ArcRise, ease), (total, BaseTop, ease)));
        }

        PlaceAt(pass.StartX, 0);
        StartGallop(CadenceFor(speed), 1.0);
        StartTrail();

        var finished = pass;
        var token = epoch;
        board.Completed += (_, _) =>
        {
            if (token != epoch) return;
            runBoard = null;
            StopTimers();
            gallopBoard?.Stop();
            gallopBoard = null;
            ResetPose();
            currentX = finished.EndX;
            BeginWaiting(NextInterval());
        };
        runBoard = board;
        pass.StartedAt = DateTimeOffset.UtcNow;
        board.Begin();
    }

    private void BeginWaiting(double delay)
    {
        StopTimers();
        phase = Phase.Waiting;
        var seconds = Math.Max(0.25, delay);
        waitUntil = DateTimeOffset.UtcNow.AddSeconds(seconds);
        waitTimer = DispatcherQueue.CreateTimer();
        waitTimer.IsRepeating = false;
        waitTimer.Interval = TimeSpan.FromSeconds(seconds);
        waitTimer.Tick += OnWaitTick;
        waitTimer.Start();
    }

    private void OnWaitTick(DispatcherQueueTimer sender, object args)
    {
        sender.Stop();
        if (ReferenceEquals(sender, waitTimer)) waitTimer = null;
        BeginPass();
    }

    /// <summary>A track change while waiting off-screen pulls the next appearance forward.</summary>
    private void NudgeWait()
    {
        var remaining = (waitUntil - DateTimeOffset.UtcNow).TotalSeconds;
        BeginWaiting(Math.Min(remaining, 0.8 + Random.Shared.NextDouble() * 1.2));
    }
}
