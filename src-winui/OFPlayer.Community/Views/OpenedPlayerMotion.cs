using System.Numerics;
using System.Runtime.CompilerServices;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Hosting;

namespace OFPlayer_WinUI.Views;

/// <summary>
/// GPU-driven Composition transitions for OpenedPlayerView: zero layout thrash,
/// reversible mid-flight from current on-screen values, and respects OS animation preferences.
/// </summary>
internal static class OpenedPlayerMotion
{
    private sealed class RevisionState { public int Revision; }
    private static readonly ConditionalWeakTable<UIElement, RevisionState> revisions = new();

    private static void BindCenterPoint(Visual visual) =>
        visual.StartAnimation("CenterPoint",
            visual.Compositor.CreateExpressionAnimation("Vector3(this.Target.Size.X * 0.5, this.Target.Size.Y * 0.5, 0)"));

    /// <summary>Silky depth entrance: fades in while settling scale and slight vertical glide.</summary>
    public static void ShowZoom(FrameworkElement element, float fromScale = 0.985f, float offsetY = 10, double durationMs = Motion.NormalMs)
    {
        var state = revisions.GetOrCreateValue(element);
        state.Revision++;
        var fromHidden = element.Visibility != Visibility.Visible;
        element.Visibility = Visibility.Visible;

        var visual = ElementCompositionPreview.GetElementVisual(element);
        ElementCompositionPreview.SetIsTranslationEnabled(element, true);
        if (!Motion.Enabled)
        {
            visual.StopAnimation("Opacity");
            visual.StopAnimation("Translation");
            visual.StopAnimation("Scale");
            visual.Opacity = 1;
            visual.Scale = Vector3.One;
            visual.Properties.InsertVector3("Translation", Vector3.Zero);
            return;
        }

        BindCenterPoint(visual);
        var compositor = visual.Compositor;
        var ease = Motion.Ease(compositor, Motion.Decelerate);
        var duration = TimeSpan.FromMilliseconds(durationMs);

        var opacity = compositor.CreateScalarKeyFrameAnimation();
        if (fromHidden) opacity.InsertKeyFrame(0, 0);
        else opacity.InsertExpressionKeyFrame(0, "this.StartingValue");
        opacity.InsertKeyFrame(1, 1, ease);
        opacity.Duration = duration;

        var translation = compositor.CreateVector3KeyFrameAnimation();
        if (fromHidden) translation.InsertKeyFrame(0, new Vector3(0, offsetY, 0));
        else translation.InsertExpressionKeyFrame(0, "this.StartingValue");
        translation.InsertKeyFrame(1, Vector3.Zero, ease);
        translation.Duration = duration;

        var scale = compositor.CreateVector3KeyFrameAnimation();
        if (fromHidden) scale.InsertKeyFrame(0, new Vector3(fromScale, fromScale, 1));
        else scale.InsertExpressionKeyFrame(0, "this.StartingValue");
        scale.InsertKeyFrame(1, Vector3.One, ease);
        scale.Duration = duration;

        visual.StartAnimation("Opacity", opacity);
        visual.StartAnimation("Translation", translation);
        visual.StartAnimation("Scale", scale);
    }

    /// <summary>Centered GPU scale transition for cover breathing and tactile button feedback.</summary>
    public static void AnimateScale(FrameworkElement element, float targetScale, double durationMs = 220)
    {
        var visual = ElementCompositionPreview.GetElementVisual(element);
        var target = new Vector3(targetScale, targetScale, 1);
        if (!Motion.Enabled || durationMs < 1)
        {
            visual.StopAnimation("Scale");
            visual.Scale = target;
            return;
        }

        BindCenterPoint(visual);
        var compositor = visual.Compositor;
        var anim = compositor.CreateVector3KeyFrameAnimation();
        anim.InsertExpressionKeyFrame(0, "this.StartingValue");
        anim.InsertKeyFrame(1, target, Motion.Ease(compositor, Motion.Decelerate));
        anim.Duration = TimeSpan.FromMilliseconds(durationMs);
        visual.StartAnimation("Scale", anim);
    }

    /// <summary>Subtle GPU vertical lift without touching XAML Margin/Layout.</summary>
    public static void AnimateOffsetY(UIElement element, float targetY, double durationMs = 160)
    {
        var visual = ElementCompositionPreview.GetElementVisual(element);
        ElementCompositionPreview.SetIsTranslationEnabled(element, true);
        var target = new Vector3(0, targetY, 0);
        if (!Motion.Enabled)
        {
            visual.StopAnimation("Translation");
            visual.Properties.InsertVector3("Translation", target);
            return;
        }

        var compositor = visual.Compositor;
        var anim = compositor.CreateVector3KeyFrameAnimation();
        anim.InsertExpressionKeyFrame(0, "this.StartingValue");
        anim.InsertKeyFrame(1, target, Motion.Ease(compositor, Motion.Decelerate));
        anim.Duration = TimeSpan.FromMilliseconds(durationMs);
        visual.StartAnimation("Translation", anim);
    }

    /// <summary>Single-batch transient OSD bezel: soft pop-in, brief hold, smooth dissolve.</summary>
    public static void FlashOsd(FrameworkElement element, double holdMs = 520)
    {
        var state = revisions.GetOrCreateValue(element);
        var rev = ++state.Revision;
        var wasVisible = element.Visibility == Visibility.Visible;
        element.Visibility = Visibility.Visible;

        var visual = ElementCompositionPreview.GetElementVisual(element);
        ElementCompositionPreview.SetIsTranslationEnabled(element, true);
        visual.StopAnimation("Translation");
        visual.Properties.InsertVector3("Translation", Vector3.Zero);

        void Finish()
        {
            if (state.Revision != rev) return;
            element.Visibility = Visibility.Collapsed;
            visual.Opacity = 0;
            visual.Scale = Vector3.One;
        }

        if (!Motion.Enabled)
        {
            visual.StopAnimation("Opacity");
            visual.StopAnimation("Scale");
            visual.Opacity = 1;
            visual.Scale = Vector3.One;
            var fallback = element.DispatcherQueue.CreateTimer();
            fallback.Interval = TimeSpan.FromMilliseconds(holdMs + 320);
            fallback.IsRepeating = false;
            fallback.Tick += (_, _) => Finish();
            fallback.Start();
            return;
        }

        BindCenterPoint(visual);
        var compositor = visual.Compositor;
        const double enter = 135;
        const double leave = 240;
        var total = enter + holdMs + leave;
        var enterStop = (float)(enter / total);
        var holdStop = (float)((enter + holdMs) / total);

        var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);

        var opacity = compositor.CreateScalarKeyFrameAnimation();
        if (wasVisible) opacity.InsertExpressionKeyFrame(0, "this.StartingValue");
        else opacity.InsertKeyFrame(0, 0);
        opacity.InsertKeyFrame(enterStop, 1, Motion.Ease(compositor, Motion.Decelerate));
        opacity.InsertKeyFrame(holdStop, 1);
        opacity.InsertKeyFrame(1, 0, Motion.Ease(compositor, Motion.QuickExit));
        opacity.Duration = TimeSpan.FromMilliseconds(total);

        var scale = compositor.CreateVector3KeyFrameAnimation();
        if (wasVisible) scale.InsertExpressionKeyFrame(0, "this.StartingValue");
        else scale.InsertKeyFrame(0, new Vector3(0.92f, 0.92f, 1));
        scale.InsertKeyFrame(enterStop, Vector3.One, Motion.Ease(compositor, Motion.Decelerate));
        scale.InsertKeyFrame(holdStop, Vector3.One);
        scale.InsertKeyFrame(1, new Vector3(0.96f, 0.96f, 1), Motion.Ease(compositor, Motion.QuickExit));
        scale.Duration = opacity.Duration;

        visual.StartAnimation("Opacity", opacity);
        visual.StartAnimation("Scale", scale);
        batch.End();
        batch.Completed += (_, _) =>
        {
            batch.Dispose();
            Finish();
        };
    }

    public static void ShowDrawer(FrameworkElement host, UIElement backdrop, UIElement panel)
    {
        revisions.GetOrCreateValue(host).Revision++;
        host.Visibility = Visibility.Visible;
        Motion.Show(backdrop, durationMs: 180);
        Motion.Show(panel, offsetX: 36, durationMs: 240);
    }

    public static void HideDrawer(FrameworkElement host, UIElement backdrop, UIElement panel, Action? completed = null)
    {
        if (host.Visibility != Visibility.Visible) return;
        var state = revisions.GetOrCreateValue(host);
        var rev = ++state.Revision;
        Motion.DismissQuick(backdrop, 0, 0, durationMs: 150, collapse: false);
        Motion.DismissQuick(panel, offsetX: 28, offsetY: 0, durationMs: 165, collapse: false, completed: () =>
        {
            if (state.Revision != rev) return;
            host.Visibility = Visibility.Collapsed;
            completed?.Invoke();
        });
    }
}

public sealed partial class OpenedPlayerView
{
    internal void PlayStageEntrance()
    {
        if (StageView.Visibility == Visibility.Visible)
        {
            if (StageTopBar.Visibility == Visibility.Visible)
                Motion.Show(StageTopBar, offsetY: -12, durationMs: 240, delayMs: 36, restart: true);
            if (StageDockHost.Visibility == Visibility.Visible)
                Motion.Show(StageDockHost, offsetY: 18, durationMs: 265, delayMs: 50, restart: true);
            return;
        }

        RegionMotion.Reveal(HomeHeader, new(Y: -12, Opacity: .2f), 245, 36);
        var hero = EmptyView.Visibility == Visibility.Visible ? (FrameworkElement)EmptyView : ContinueCard;
        if (hero.Visibility == Visibility.Visible)
            RegionMotion.Reveal(hero, new(Y: 20, Scale: .90f, Opacity: .3f), 285, 42);
        if (HistoryView.Visibility == Visibility.Visible)
            RegionMotion.Reveal(Files, new(Y: 18, Opacity: .15f), 285, 54);
    }
}
