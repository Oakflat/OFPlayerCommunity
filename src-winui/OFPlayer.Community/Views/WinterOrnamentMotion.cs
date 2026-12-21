using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Shapes;
using OFPlayer_WinUI.ViewModels;

namespace OFPlayer_WinUI.Views;

/// <summary>
/// Motion and interaction half of the ornament base: playback observation, opt-in parent pointer
/// reactions and short-lived snow motes. Everything here is guarded by <see cref="Motion.Enabled"/>
/// and released in one place, so nothing keeps running once an ornament is hidden or unloaded.
/// </summary>
public abstract partial class WinterOrnamentCanvas
{
    private readonly List<Storyboard> transient = [];
    private readonly List<FrameworkElement> transientMotes = [];
    private UIElement? parentTarget;
    private PointerEventHandler? parentPressed;
    private string? lastTrackId;
    private bool lastIsPlaying;

    /// <summary>The model this ornament follows: the bound one, or the shell's active model.</summary>
    protected MainViewModel? CurrentModel => boundModel ?? MainViewModel.Active;

    /// <summary>Whether the player is playing right now; ornaments read this to seed their state.</summary>
    protected bool IsPlayingNow => CurrentModel?.IsPlaying == true;

    /// <summary>Playback really started or stopped, or the playing track changed. Never a progress tick.</summary>
    protected virtual void OnPlaybackStateChanged(bool isPlaying, bool trackChanged) { }

    /// <summary>The ornament entered the tree; attach parent interaction here.</summary>
    protected virtual void OnActivated() { }

    /// <summary>The pointer moved onto the decorated control.</summary>
    protected virtual void OnParentHover() { }

    /// <summary>The decorated control was pressed.</summary>
    protected virtual void OnParentPressed() { }

    /// <summary>An ice-blue mote that reads on light glass and a frost-white one for dark glass.</summary>
    protected SolidColorBrush MoteBrush() => new(Dark ? Argb(210, 240, 248, 255) : Argb(215, 150, 196, 236));

    /// <summary>Deterministic scatter source, so a puff looks the same every time it is seeded.</summary>
    protected static double NextUnit(ref uint state)
    {
        state ^= state << 13;
        state ^= state >> 17;
        state ^= state << 5;
        return (state & 0xFFFF) / 65535.0;
    }

    private void AttachModel(MainViewModel? model)
    {
        if (ReferenceEquals(boundModel, model)) return;
        DetachModel();
        boundModel = model;
        if (boundModel is null) return;
        lastTrackId = boundModel.Playback.ActiveTrackId;
        lastIsPlaying = boundModel.IsPlaying;
        boundModel.PropertyChanged += OnModelPropertyChanged;
    }

    private void DetachModel()
    {
        if (boundModel is not null) boundModel.PropertyChanged -= OnModelPropertyChanged;
        boundModel = null;
    }

    private void OnModelPropertyChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(MainViewModel.IsChristmasThemeActive)
            or nameof(MainViewModel.ChristmasThemePreference)
            or nameof(MainViewModel.IsConnected))
        {
            RefreshActivation();
            return;
        }
        if (args.PropertyName is nameof(MainViewModel.IsPlaying) or nameof(MainViewModel.Playback)) SyncPlaybackState();
    }

    // Progress frames raise both properties several times a second; only a real change gets through.
    private void SyncPlaybackState()
    {
        if (boundModel is null) return;
        var playing = boundModel.IsPlaying;
        var trackId = boundModel.Playback.ActiveTrackId;
        var trackChanged = !string.Equals(trackId, lastTrackId, StringComparison.Ordinal);
        if (trackChanged) lastTrackId = trackId;
        if (playing == lastIsPlaying && !trackChanged) return;
        lastIsPlaying = playing;
        OnPlaybackStateChanged(playing, trackChanged);
    }

    /// <summary>
    /// Reacts to hover and press on the nearest hit-test-visible ancestor, so a decorated button,
    /// card or bar comes alive with no code-behind. The ornament itself never takes the pointer.
    /// </summary>
    protected void AttachParentInteraction()
    {
        DetachParentInteraction();
        var target = Parent as UIElement;
        while (target is not null && !target.IsHitTestVisible) target = (target as FrameworkElement)?.Parent as UIElement;
        if (target is null) return;
        parentTarget = target;
        parentPressed = OnParentPointerPressed;
        target.PointerEntered += OnParentPointerEntered;
        target.AddHandler(UIElement.PointerPressedEvent, parentPressed, true);
    }

    private void DetachParentInteraction()
    {
        if (parentTarget is null) return;
        parentTarget.PointerEntered -= OnParentPointerEntered;
        if (parentPressed is not null) parentTarget.RemoveHandler(UIElement.PointerPressedEvent, parentPressed);
        parentTarget = null;
        parentPressed = null;
    }

    private void OnParentPointerEntered(object sender, PointerRoutedEventArgs args)
    {
        if (ShouldDisplay) OnParentHover();
    }

    private void OnParentPointerPressed(object sender, PointerRoutedEventArgs args)
    {
        if (ShouldDisplay) OnParentPressed();
    }

    /// <summary>Scatters a few short-lived motes; each removes itself when its drift ends.</summary>
    protected void SpawnMotes(Brush brush, double durationMs, params (double X, double Y, double Dx, double Dy, double Size, double Opacity)[] motes)
    {
        if (motes.Length == 0 || !Motion.Enabled || !ShouldDisplay) return;
        var duration = TimeSpan.FromMilliseconds(Math.Max(120, durationMs));
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var board = new Storyboard();
        var created = new List<FrameworkElement>(motes.Length);

        foreach (var (x, y, dx, dy, size, opacity) in motes)
        {
            var move = new TranslateTransform();
            var mote = new Ellipse
            {
                Width = size,
                Height = size,
                Fill = brush,
                Opacity = opacity,
                RenderTransform = move,
            };
            SetLeft(mote, x - size / 2);
            SetTop(mote, y - size / 2);
            Children.Add(mote);
            transientMotes.Add(mote);
            created.Add(mote);

            foreach (var (axis, to) in new[] { (nameof(TranslateTransform.X), dx), (nameof(TranslateTransform.Y), dy) })
            {
                var drift = new DoubleAnimation { From = 0, To = to, Duration = duration, EasingFunction = ease };
                Storyboard.SetTarget(drift, move);
                Storyboard.SetTargetProperty(drift, axis);
                board.Children.Add(drift);
            }

            var fade = new DoubleAnimation { From = opacity, To = 0, Duration = duration, EasingFunction = ease };
            Storyboard.SetTarget(fade, mote);
            Storyboard.SetTargetProperty(fade, nameof(UIElement.Opacity));
            board.Children.Add(fade);
        }

        board.Completed += (_, _) =>
        {
            foreach (var mote in created)
            {
                if (ReferenceEquals(mote.Parent, this)) Children.Remove(mote);
                transientMotes.Remove(mote);
            }
            transient.Remove(board);
        };
        transient.Add(board);
        board.Begin();
    }

    private void StopTransient()
    {
        foreach (var board in transient) board.Stop();
        transient.Clear();
        foreach (var mote in transientMotes)
        {
            if (ReferenceEquals(mote.Parent, this)) Children.Remove(mote);
        }
        transientMotes.Clear();
    }
}

/// <summary>
/// Playback-driven snow depth: while paused the ridge keeps thickening toward a lush drift, and
/// when the music starts it melts back to a thin frost crest and shakes loose a puff of powder.
/// </summary>
public sealed partial class WinterSnowCap
{
    private const double DepthScaleMin = 0.33;
    private const double DepthScaleSpan = 0.95;
    private const double DepthPausedStart = 0.38;
    private const double DepthPlayingStart = 0.15;
    private const double DepthPlayingFloor = 0.18;
    private const double PauseStep = 0.022;
    private const double MeltStep = 0.14;
    private static readonly TimeSpan DepthTick = TimeSpan.FromMilliseconds(1500);

    private readonly ScaleTransform depthScale = new();
    private DispatcherTimer? depthTimer;
    private Storyboard? depthTransition;
    private double snowDepth = DepthPausedStart;
    private bool depthSeeded;

    /// <summary>Thickens while paused and melts back to a thin crest while playing.</summary>
    public bool FollowsPlaybackDepth { get; set; }

    protected override void OnActivated()
    {
        AttachParentInteraction();
        if (!FollowsPlaybackDepth) return;
        SeedDepth();
        StartDepthTimer();
    }

    protected override void OnDeactivated()
    {
        StopDepthTimer();
        depthTransition?.Stop();
        depthTransition = null;
        depthSeeded = false;
    }

    protected override void OnPlaybackStateChanged(bool isPlaying, bool trackChanged)
    {
        if (!FollowsPlaybackDepth || !ShouldDisplay) return;
        if (isPlaying && snowDepth > 0.35) SpawnShakeBurst();
        if (isPlaying) OnDepthTick(null, EventArgs.Empty);
    }

    protected override void OnParentHover() => Puff(3);

    protected override void OnParentPressed() => Puff(4);

    private void SeedDepth()
    {
        if (depthSeeded) return;
        depthSeeded = true;
        snowDepth = IsPlayingNow ? DepthPlayingStart : DepthPausedStart;
        depthScale.ScaleY = DepthScaleMin + DepthScaleSpan * snowDepth;
    }

    private void StartDepthTimer()
    {
        if (depthTimer is not null) return;
        depthTimer = new DispatcherTimer { Interval = DepthTick };
        depthTimer.Tick += OnDepthTick;
        depthTimer.Start();
    }

    private void StopDepthTimer()
    {
        if (depthTimer is null) return;
        depthTimer.Stop();
        depthTimer.Tick -= OnDepthTick;
        depthTimer = null;
    }

    private void OnDepthTick(object? sender, object args)
    {
        if (!FollowsPlaybackDepth || !ShouldDisplay) return;
        SeedDepth();
        var next = IsPlayingNow
            ? (snowDepth <= DepthPlayingFloor ? snowDepth : Math.Max(DepthPlayingFloor, snowDepth - MeltStep))
            : Math.Min(1.0, snowDepth + PauseStep);
        if (Math.Abs(next - snowDepth) < 0.001) return;
        snowDepth = next;
        AnimateDepth();
    }

    private void AnimateDepth()
    {
        var target = DepthScaleMin + DepthScaleSpan * snowDepth;
        var from = depthScale.ScaleY;
        if (Math.Abs(from - target) < 0.002) return;
        depthTransition?.Stop();
        if (!Motion.Enabled)
        {
            depthScale.ScaleY = target;
            return;
        }
        var ease = new DoubleAnimation
        {
            From = from,
            To = target,
            Duration = TimeSpan.FromMilliseconds(600),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };
        Storyboard.SetTarget(ease, depthScale);
        Storyboard.SetTargetProperty(ease, nameof(ScaleTransform.ScaleY));
        depthTransition = new Storyboard { Children = { ease } };
        depthTransition.Begin();
    }

    private double CrestLine() => Math.Max(1.0, ActualHeight - RidgeHeight * depthScale.ScaleY);

    private void SpawnShakeBurst() => Scatter(8, 14, 4, 7, 1.6, 2.2, 650);

    private void Puff(int count) => Scatter(count, 8, 2.5, 4, 1.3, 1.2, 520);

    private void Scatter(int count, double spread, double rise, double lift, double size, double growth, double durationMs)
    {
        var width = ActualWidth;
        if (!Motion.Enabled || !ShouldDisplay || width < 16 || count <= 0) return;
        var crest = CrestLine();
        var motes = new (double, double, double, double, double, double)[count];
        var state = (uint)(Seed * 2654435761u + 57u);
        for (var i = 0; i < count; i++)
        {
            var unit = NextUnit(ref state);
            var height = NextUnit(ref state);
            var x = CornerInset + unit * Math.Max(4, width - CornerInset * 2);
            motes[i] = (x, crest + 0.5, (unit - 0.5) * spread, -(rise + height * lift), size + height * growth, 0.5 + height * 0.3);
        }
        SpawnMotes(MoteBrush(), durationMs, motes);
    }
}
