using Microsoft.UI.Dispatching;

namespace OFPlayer_WinUI.Views;

/// <summary>
/// Snow-powder half of the sleigh run: the lightweight trail timer that kicks a mote or two behind
/// the hooves and runners while the team is actually on the bar, plus the restrained antler
/// sparkles. Positions come from the run's own easing maths rather than a per-frame hook, and the
/// timer stops itself the moment the craft has left the bar.
/// </summary>
public sealed partial class WinterSleighRun
{
    private void StartTrail()
    {
        trailTimer?.Stop();
        trailTimer = DispatcherQueue.CreateTimer();
        trailTimer.Interval = TimeSpan.FromMilliseconds(240 + Random.Shared.NextDouble() * 100);
        trailTimer.Tick += OnTrailTick;
        trailTimer.Start();
    }

    private void OnTrailTick(DispatcherQueueTimer sender, object args)
    {
        if (phase != Phase.Running || pass is null) return;
        var elapsed = (DateTimeOffset.UtcNow - pass.StartedAt).TotalSeconds;
        if (elapsed > pass.TotalSec)
        {
            sender.Stop();
            if (ReferenceEquals(sender, trailTimer)) trailTimer = null;
            return;
        }

        currentX = EstimateX(elapsed);
        var lift = EstimateLift(elapsed);
        var width = ActualWidth;
        if (currentX > width || currentX + TeamWidth < 0) return;

        var dir = pass.Rightward ? 1 : -1;
        var count = Random.Shared.NextDouble() < 0.45 ? 2 : 1;
        var motes = new List<(double, double, double, double, double, double)>(count);
        for (var i = 0; i < count; i++)
        {
            // One mote behind the hind hooves, one behind the runners.
            var local = i == 0 ? 44.0 + Random.Shared.NextDouble() * 8 : 2.5 + Random.Shared.NextDouble() * 6;
            var x = pass.Rightward ? currentX + local : currentX + TeamWidth - local;
            if (x < 1 || x > width - 1) continue;
            motes.Add((
                x,
                BaseTop + lift + GroundY - 1.2 - Random.Shared.NextDouble() * 1.5,
                -dir * (3.5 + Random.Shared.NextDouble() * 7),
                -(1.8 + Random.Shared.NextDouble() * 4.2),
                1.0 + Random.Shared.NextDouble() * 1.1,
                0.42 + Random.Shared.NextDouble() * 0.3));
        }
        SpawnMotes(MoteBrush(), 520 + Random.Shared.NextDouble() * 200, motes.ToArray());
    }

    /// <summary>A delicate sparkle puff around the antlers when the track changes mid-run.</summary>
    private void SparklePuff()
    {
        if (pass is null) return;
        var elapsed = (DateTimeOffset.UtcNow - pass.StartedAt).TotalSeconds;
        var x = EstimateX(Math.Clamp(elapsed, 0, pass.TotalSec));
        var lift = EstimateLift(elapsed);
        var motes = new (double, double, double, double, double, double)[4];
        for (var i = 0; i < motes.Length; i++)
        {
            var local = 78.0 + i * 2.2;
            motes[i] = (
                pass.Rightward ? x + local : x + TeamWidth - local,
                BaseTop + lift + 6.5 + (i % 2) * 1.6,
                (Random.Shared.NextDouble() - 0.5) * 7,
                -(1.5 + Random.Shared.NextDouble() * 3.5),
                1.0 + Random.Shared.NextDouble() * 0.9,
                0.7);
        }
        SpawnMotes(MoteBrush(), 520, motes);
    }

    /// <summary>A restrained antler twinkle while the team rests on the ridge.</summary>
    private void Twinkle()
    {
        if (phase != Phase.Resting || !Motion.Enabled || !ShouldDisplay) return;
        var motes = new (double, double, double, double, double, double)[3];
        for (var i = 0; i < motes.Length; i++)
        {
            var local = 76.0 + i * 2.6;
            motes[i] = (
                facingRight ? currentX + local : currentX + TeamWidth - local,
                BaseTop + 7.0 + (i % 2) * 1.6,
                (Random.Shared.NextDouble() - 0.5) * 6,
                -(1.5 + Random.Shared.NextDouble() * 3.0),
                1.0 + Random.Shared.NextDouble() * 0.8,
                0.7);
        }
        SpawnMotes(MoteBrush(), 480, motes);
    }

    /// <summary>Mirrors the run board's own easing so the trail lands where the craft really is.</summary>
    private double EstimateX(double seconds)
    {
        if (pass is null) return currentX;
        var t = Math.Clamp(seconds, 0, pass.TotalSec);
        if (pass.AnticipationSec > 0 && t < pass.AnticipationSec)
        {
            var u = t / pass.AnticipationSec;
            return pass.StartX + pass.LeanDx * 0.5 * (1 - Math.Cos(Math.PI * u));
        }
        var from = pass.StartX + pass.LeanDx;
        var v = pass.SpanSec > 0 ? Math.Clamp((t - pass.AnticipationSec) / pass.SpanSec, 0, 1) : 1;
        return pass.Accelerating
            ? from + (pass.EndX - from) * (1 - Math.Cos(Math.PI * 0.5 * v))
            : from + (pass.EndX - from) * v;
    }

    private double EstimateLift(double seconds)
    {
        if (pass is null || pass.ArcRise <= 0) return 0;
        var u = Math.Clamp(seconds / pass.TotalSec, 0, 1);
        return -pass.ArcRise * 0.5 * (1 - Math.Cos(2 * Math.PI * u));
    }
}
