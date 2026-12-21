using System.Numerics;
using System.Runtime.CompilerServices;
using Microsoft.UI.Composition;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Hosting;

namespace OFPlayer_WinUI.Views;

internal readonly record struct SectionPose(float X = 0, float Y = 0, float Scale = 1, float Angle = 0, float Opacity = 1)
{
    public static readonly SectionPose Rest = new(0, 0, 1, 0, 1);
    public Vector3 Translation => new(X, Y, 0);
    public Vector3 Scaling => new(Scale, Scale, 1);
}

internal enum SectionClip { None, CinemaLeft, CinemaRight, Unfold, Fold }

/// <summary>Owns the composition properties shared by the shell and its regions.</summary>
internal static class SectionAnimation
{
    private sealed class State
    {
        public int Revision;
        public bool CenterBound;
        public InsetClip? Clip;
        public CompositionClip? PreviousClip;
        public Action? Finish;
    }

    private static readonly ConditionalWeakTable<UIElement, State> states = new();
    private static readonly ConditionalWeakTable<DispatcherQueue, HashSet<State>> active = new();

    public static void Play(UIElement element, SectionPose? start, SectionPose end, double durationMs,
        double delayMs = 0, Vector3? rotationAxis = null, SectionClip mask = SectionClip.None,
        Action? completed = null, Vector4? curve = null)
    {
        if (!Motion.Enabled)
        {
            Reset(element);
            completed?.Invoke();
            return;
        }

        var state = states.GetOrCreateValue(element);
        var revision = ++state.Revision;
        var moving = state.Finish is not null;
        var visual = ElementCompositionPreview.GetElementVisual(element);
        ElementCompositionPreview.SetIsTranslationEnabled(element, true);
        var compositor = visual.Compositor;
        var current = active.GetOrCreateValue(element.DispatcherQueue);

        if (!state.CenterBound)
        {
            visual.StartAnimation("CenterPoint",
                compositor.CreateExpressionAnimation("Vector3(this.Target.Size.X * 0.5, this.Target.Size.Y * 0.5, 0)"));
            state.CenterBound = true;
        }

        void Finish()
        {
            if (state.Revision != revision) return;
            completed?.Invoke();
            if (state.Revision == revision) Reset(element);
        }

        state.Finish = Finish;
        current.Add(state);

        var entering = end.Opacity > 0;
        var easing = Motion.Ease(compositor, curve ?? (entering ? Motion.Decelerate : Motion.QuickExit));
        var duration = TimeSpan.FromMilliseconds(durationMs);
        var delay = TimeSpan.FromMilliseconds(moving ? 0 : delayMs);
        var axis = rotationAxis ?? Vector3.UnitX;
        var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
        var initial = moving ? null : start;

        void Configure(KeyFrameAnimation animation)
        {
            animation.DelayTime = delay;
            animation.DelayBehavior = AnimationDelayBehavior.SetInitialValueBeforeDelay;
        }

        void Vector(string property, Vector3? from, Vector3 to)
        {
            var animation = compositor.CreateVector3KeyFrameAnimation();
            animation.Duration = duration;
            Configure(animation);
            if (from is { } value) animation.InsertKeyFrame(0, value);
            else animation.InsertExpressionKeyFrame(0, "this.StartingValue");
            animation.InsertKeyFrame(1, to, easing);
            visual.StartAnimation(property, animation);
        }

        void Scalar(CompositionObject target, string property, float? from, float to,
            string? fromExpression = null, string? toExpression = null)
        {
            var animation = compositor.CreateScalarKeyFrameAnimation();
            animation.Duration = duration;
            Configure(animation);
            if (fromExpression is not null || toExpression is not null)
                animation.SetReferenceParameter("owner", visual);
            if (fromExpression is not null) animation.InsertExpressionKeyFrame(0, fromExpression);
            else if (from is { } value) animation.InsertKeyFrame(0, value);
            else animation.InsertExpressionKeyFrame(0, "this.StartingValue");
            if (toExpression is not null) animation.InsertExpressionKeyFrame(1, toExpression, easing);
            else animation.InsertKeyFrame(1, to, easing);
            target.StartAnimation(property, animation);
        }

        if (moving) Vector("RotationAxis", null, axis);
        else visual.RotationAxis = axis;
        Vector("Translation", initial?.Translation, end.Translation);
        Vector("Scale", initial?.Scaling, end.Scaling);
        Scalar(visual, "RotationAngleInDegrees", initial?.Angle, end.Angle);
        Scalar(visual, "Opacity", initial?.Opacity, end.Opacity);

        var hadClip = state.Clip is not null;
        if (mask != SectionClip.None && !hadClip)
        {
            state.PreviousClip = visual.Clip;
            state.Clip = compositor.CreateInsetClip();
            visual.Clip = state.Clip;
        }

        if (state.Clip is { } clip)
        {
            void Inset(string name, string? startExpression = null, string? endExpression = null) =>
                Scalar(clip, name, hadClip ? null : 0, 0, hadClip ? null : startExpression, endExpression);

            var cinema = mask is SectionClip.CinemaLeft or SectionClip.CinemaRight;
            Inset("TopInset", cinema ? "owner.Size.Y * 0.04" : null);
            Inset("BottomInset", cinema ? "owner.Size.Y * 0.04" : mask == SectionClip.Unfold ? "owner.Size.Y" : null,
                mask == SectionClip.Fold ? "owner.Size.Y" : null);
            Inset("LeftInset", mask == SectionClip.CinemaLeft ? "owner.Size.X * 0.06" : null);
            Inset("RightInset", mask == SectionClip.CinemaRight ? "owner.Size.X * 0.06" : null);
        }

        batch.Completed += (_, _) =>
        {
            batch.Dispose();
            Finish();
        };
        batch.End();
    }

    public static void Reset(UIElement element)
    {
        if (!states.TryGetValue(element, out var state)) return;
        state.Revision++;
        state.Finish = null;
        if (active.TryGetValue(element.DispatcherQueue, out var current)) current.Remove(state);
        var visual = ElementCompositionPreview.GetElementVisual(element);
        visual.StopAnimation("Opacity");
        visual.StopAnimation("Translation");
        visual.StopAnimation("Scale");
        visual.StopAnimation("RotationAxis");
        visual.StopAnimation("RotationAngleInDegrees");
        visual.Opacity = 1;
        visual.Properties.InsertVector3("Translation", Vector3.Zero);
        visual.Scale = Vector3.One;
        visual.RotationAngleInDegrees = 0;
        if (state.Clip is { } clip)
        {
            visual.Clip = state.PreviousClip;
            clip.Dispose();
            state.Clip = null;
            state.PreviousClip = null;
        }
    }

    public static void FinishActive(DispatcherQueue dispatcher)
    {
        if (!active.TryGetValue(dispatcher, out var current)) return;
        foreach (var state in current.ToArray()) state.Finish?.Invoke();
    }
}
