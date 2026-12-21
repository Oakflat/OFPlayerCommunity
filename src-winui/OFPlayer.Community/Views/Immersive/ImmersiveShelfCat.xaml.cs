using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;

namespace OFPlayer_WinUI.Views.Immersive;

internal enum ShelfCatMood { Sleep, Awake, Curious }

/// <summary>
/// Pure WinUI 3 vector loaf cat driven 100% by independent GPU <see cref="Compositor"/>
/// keyframe animations (zero <c>CompositionTarget.Rendering</c>, zero UI-thread frame loop).
/// Runs smoothly at native display refresh rate on DWM and stops cleanly when hidden.
/// </summary>
public sealed partial class ImmersiveShelfCat : UserControl
{
    private static readonly Vector4 SineEase = new(0.37f, 0f, 0.63f, 1f);
    private static readonly Vector4 PoseEase = new(0.22f, 1f, 0.36f, 1f);

    private readonly Visual tailVisual, bodyVisual, headPoseVisual, headSwayVisual, leftEarVisual, openEyesVisual, petHeartVisual;
    private readonly Visual[] zVisuals;
    private readonly Compositor compositor;

    private ShelfCatMood externalMood = ShelfCatMood.Sleep;
    private ShelfCatMood? appliedMood;
    private bool hovering;
    private bool still = true;
    private bool? appliedStill;

    public event Action? Pressed;

    public ImmersiveShelfCat()
    {
        InitializeComponent();

        ElementCompositionPreview.SetIsTranslationEnabled(HeadPoseGroup, true);
        ElementCompositionPreview.SetIsTranslationEnabled(PetHeart, true);
        ElementCompositionPreview.SetIsTranslationEnabled(SleepZ0, true);
        ElementCompositionPreview.SetIsTranslationEnabled(SleepZ1, true);
        ElementCompositionPreview.SetIsTranslationEnabled(SleepZ2, true);

        tailVisual = ElementCompositionPreview.GetElementVisual(TailGroup);
        bodyVisual = ElementCompositionPreview.GetElementVisual(BodyGroup);
        headPoseVisual = ElementCompositionPreview.GetElementVisual(HeadPoseGroup);
        headSwayVisual = ElementCompositionPreview.GetElementVisual(HeadSwayGroup);
        leftEarVisual = ElementCompositionPreview.GetElementVisual(LeftEarGroup);
        openEyesVisual = ElementCompositionPreview.GetElementVisual(OpenEyes);
        petHeartVisual = ElementCompositionPreview.GetElementVisual(PetHeart);
        zVisuals =
        [
            ElementCompositionPreview.GetElementVisual(SleepZ0),
            ElementCompositionPreview.GetElementVisual(SleepZ1),
            ElementCompositionPreview.GetElementVisual(SleepZ2),
        ];
        compositor = tailVisual.Compositor;

        tailVisual.CenterPoint = new Vector3(85f, 46f, 0f);
        bodyVisual.CenterPoint = new Vector3(58f, 50f, 0f);
        headPoseVisual.CenterPoint = new Vector3(30f, 44f, 0f);
        headSwayVisual.CenterPoint = new Vector3(30f, 44f, 0f);
        leftEarVisual.CenterPoint = new Vector3(15f, 26f, 0f);
        openEyesVisual.CenterPoint = new Vector3(24f, 35f, 0f);
        petHeartVisual.CenterPoint = new Vector3(24f, 16f, 0f);
        petHeartVisual.Opacity = 0f;
        petHeartVisual.Properties.InsertVector3("Translation", new Vector3(0f, -14f, 0f));

        Unloaded += (_, _) => StopAllAnimations();
        SyncVisualState(force: true);
    }

    internal ShelfCatMood EffectiveMood => hovering ? ShelfCatMood.Curious : externalMood;

    internal void SetState(ShelfCatMood mood, string label, bool isStill)
    {
        externalMood = mood;
        still = isStill || !Motion.Enabled;
        AutomationProperties.SetName(CatHitButton, label);
        ToolTipService.SetToolTip(CatHitButton, label);
        SyncVisualState(force: false);
    }

    private void OnCatClicked(object sender, RoutedEventArgs e)
    {
        TriggerPetHeart();
        Pressed?.Invoke();
    }

    private void OnCatPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        hovering = true;
        SyncVisualState(force: false);
    }

    private void OnCatPointerExited(object sender, PointerRoutedEventArgs e)
    {
        hovering = false;
        SyncVisualState(force: false);
    }

    private void SyncVisualState(bool force)
    {
        var mood = EffectiveMood;
        if (!force && appliedMood == mood && appliedStill == still) return;
        appliedMood = mood;
        appliedStill = still;

        SleepEyes.Visibility = mood == ShelfCatMood.Sleep ? Visibility.Visible : Visibility.Collapsed;
        OpenEyes.Visibility = mood == ShelfCatMood.Awake ? Visibility.Visible : Visibility.Collapsed;
        WideEyes.Visibility = mood == ShelfCatMood.Curious ? Visibility.Visible : Visibility.Collapsed;
        SleepZs.Visibility = mood == ShelfCatMood.Sleep ? Visibility.Visible : Visibility.Collapsed;

        var (targetTilt, targetY) = TargetHeadPose(mood);
        if (still)
        {
            StopAllAnimations();
            headPoseVisual.RotationAngleInDegrees = targetTilt;
            headPoseVisual.Properties.InsertVector3("Translation", new Vector3(0f, targetY, 0f));
            ApplyStaticZs();
            return;
        }

        // Smooth GPU mood head transition
        var ease = Motion.Ease(compositor, PoseEase);
        var tiltAnim = compositor.CreateScalarKeyFrameAnimation();
        tiltAnim.InsertKeyFrame(1f, targetTilt, ease);
        tiltAnim.Duration = TimeSpan.FromMilliseconds(260);
        headPoseVisual.StartAnimation("RotationAngleInDegrees", tiltAnim);

        var yAnim = compositor.CreateVector3KeyFrameAnimation();
        yAnim.InsertKeyFrame(1f, new Vector3(0f, targetY, 0f), ease);
        yAnim.Duration = TimeSpan.FromMilliseconds(260);
        headPoseVisual.StartAnimation("Translation", yAnim);

        // Tail wag
        var tailHalf = mood == ShelfCatMood.Sleep ? 1.7 : mood == ShelfCatMood.Curious ? 0.38 : 0.75;
        var tailAmp = mood == ShelfCatMood.Sleep ? 3f : mood == ShelfCatMood.Curious ? 14f : 9f;
        tailVisual.StartAnimation("RotationAngleInDegrees", CreateWaveRotation(tailAmp, tailHalf));

        // Breathing loaf body
        var bodyHalf = mood == ShelfCatMood.Sleep ? 1.7 : mood == ShelfCatMood.Curious ? 0.9 : 1.2;
        var bodyAmp = mood == ShelfCatMood.Sleep ? 0.035f : 0.02f;
        bodyVisual.StartAnimation("Scale", CreateWaveScaleY(bodyAmp, bodyHalf));

        if (mood == ShelfCatMood.Sleep)
        {
            headSwayVisual.StopAnimation("RotationAngleInDegrees");
            headSwayVisual.RotationAngleInDegrees = 0f;
            leftEarVisual.StopAnimation("RotationAngleInDegrees");
            leftEarVisual.RotationAngleInDegrees = 0f;
            openEyesVisual.StopAnimation("Scale");
            openEyesVisual.Scale = Vector3.One;
            StartSleepZAnimations();
        }
        else
        {
            StopSleepZAnimations();
            var headHalf = mood == ShelfCatMood.Curious ? 0.7 : 0.43;
            var headAmp = mood == ShelfCatMood.Curious ? 2.5f : 2.6f;
            headSwayVisual.StartAnimation("RotationAngleInDegrees", CreateWaveRotation(headAmp, headHalf));
            leftEarVisual.StartAnimation("RotationAngleInDegrees", CreateEarTwitch());

            if (mood == ShelfCatMood.Awake)
                openEyesVisual.StartAnimation("Scale", CreateEyeBlink());
            else
            {
                openEyesVisual.StopAnimation("Scale");
                openEyesVisual.Scale = Vector3.One;
            }
        }
    }

    private void TriggerPetHeart()
    {
        if (!Motion.Enabled) return;
        var ease = Motion.Ease(compositor, PoseEase);
        var dur = TimeSpan.FromMilliseconds(1200);

        var op = compositor.CreateScalarKeyFrameAnimation();
        op.InsertKeyFrame(0f, 1f);
        op.InsertKeyFrame(1f, 0f, ease);
        op.Duration = dur;

        var tr = compositor.CreateVector3KeyFrameAnimation();
        tr.InsertKeyFrame(0f, new Vector3(0f, -14f, 0f));
        tr.InsertKeyFrame(1f, new Vector3(0f, -28f, 0f), ease);
        tr.Duration = dur;

        petHeartVisual.StartAnimation("Opacity", op);
        petHeartVisual.StartAnimation("Translation", tr);
    }

    private ScalarKeyFrameAnimation CreateWaveRotation(float amp, double halfPeriodSec)
    {
        var ease = Motion.Ease(compositor, SineEase);
        var anim = compositor.CreateScalarKeyFrameAnimation();
        anim.InsertKeyFrame(0f, 0f);
        anim.InsertKeyFrame(0.25f, amp, ease);
        anim.InsertKeyFrame(0.50f, 0f, ease);
        anim.InsertKeyFrame(0.75f, -amp, ease);
        anim.InsertKeyFrame(1.00f, 0f, ease);
        anim.Duration = TimeSpan.FromSeconds(halfPeriodSec * 2.0);
        anim.IterationBehavior = AnimationIterationBehavior.Forever;
        return anim;
    }

    private Vector3KeyFrameAnimation CreateWaveScaleY(float amp, double halfPeriodSec)
    {
        var ease = Motion.Ease(compositor, SineEase);
        var anim = compositor.CreateVector3KeyFrameAnimation();
        anim.InsertKeyFrame(0f, Vector3.One);
        anim.InsertKeyFrame(0.25f, new Vector3(1f, 1f + amp, 1f), ease);
        anim.InsertKeyFrame(0.50f, Vector3.One, ease);
        anim.InsertKeyFrame(0.75f, new Vector3(1f, 1f - amp, 1f), ease);
        anim.InsertKeyFrame(1.00f, Vector3.One, ease);
        anim.Duration = TimeSpan.FromSeconds(halfPeriodSec * 2.0);
        anim.IterationBehavior = AnimationIterationBehavior.Forever;
        return anim;
    }

    private ScalarKeyFrameAnimation CreateEarTwitch()
    {
        var linear = compositor.CreateLinearEasingFunction();
        var anim = compositor.CreateScalarKeyFrameAnimation();
        anim.InsertKeyFrame(0f, 0f, linear);
        anim.InsertKeyFrame(0.95f, 0f, linear);
        anim.InsertKeyFrame(0.975f, -14f, linear);
        anim.InsertKeyFrame(1.00f, 0f, linear);
        anim.Duration = TimeSpan.FromSeconds(4.3);
        anim.IterationBehavior = AnimationIterationBehavior.Forever;
        return anim;
    }

    private Vector3KeyFrameAnimation CreateEyeBlink()
    {
        var linear = compositor.CreateLinearEasingFunction();
        var anim = compositor.CreateVector3KeyFrameAnimation();
        anim.InsertKeyFrame(0f, Vector3.One, linear);
        anim.InsertKeyFrame(0.96f, Vector3.One, linear);
        anim.InsertKeyFrame(0.98f, new Vector3(1f, 0.15f, 1f), linear);
        anim.InsertKeyFrame(1.00f, Vector3.One, linear);
        anim.Duration = TimeSpan.FromSeconds(3.7);
        anim.IterationBehavior = AnimationIterationBehavior.Forever;
        return anim;
    }

    private void StartSleepZAnimations()
    {
        var linear = compositor.CreateLinearEasingFunction();
        var dur = TimeSpan.FromSeconds(2.6);
        for (var i = 0; i < zVisuals.Length; i++)
        {
            var delay = TimeSpan.FromSeconds(i * 0.867);

            var op = compositor.CreateScalarKeyFrameAnimation();
            op.InsertKeyFrame(0f, 0f, linear);
            op.InsertKeyFrame(0.20f, 0.9f, linear);
            op.InsertKeyFrame(1.00f, 0f, linear);
            op.Duration = dur;
            op.DelayTime = delay;
            op.DelayBehavior = AnimationDelayBehavior.SetInitialValueBeforeDelay;
            op.IterationBehavior = AnimationIterationBehavior.Forever;

            var tr = compositor.CreateVector3KeyFrameAnimation();
            tr.InsertKeyFrame(0f, Vector3.Zero, linear);
            tr.InsertKeyFrame(1.00f, new Vector3(8f, -20f, 0f), linear);
            tr.Duration = dur;
            tr.DelayTime = delay;
            tr.DelayBehavior = AnimationDelayBehavior.SetInitialValueBeforeDelay;
            tr.IterationBehavior = AnimationIterationBehavior.Forever;

            var sc = compositor.CreateVector3KeyFrameAnimation();
            sc.InsertKeyFrame(0f, Vector3.One, linear);
            sc.InsertKeyFrame(1.00f, new Vector3(1.8f, 1.8f, 1f), linear);
            sc.Duration = dur;
            sc.DelayTime = delay;
            sc.DelayBehavior = AnimationDelayBehavior.SetInitialValueBeforeDelay;
            sc.IterationBehavior = AnimationIterationBehavior.Forever;

            zVisuals[i].StartAnimation("Opacity", op);
            zVisuals[i].StartAnimation("Translation", tr);
            zVisuals[i].StartAnimation("Scale", sc);
        }
    }

    private void StopSleepZAnimations()
    {
        foreach (var v in zVisuals)
        {
            v.StopAnimation("Opacity");
            v.StopAnimation("Translation");
            v.StopAnimation("Scale");
        }
    }

    private void ApplyStaticZs()
    {
        float[] opacities = [0.6f, 0.4f, 0.2f];
        float[] xs = [0f, 4f, 7f];
        float[] ys = [0f, -9f, -17f];
        float[] scales = [1f, 1.3f, 1.6f];
        for (var i = 0; i < zVisuals.Length; i++)
        {
            zVisuals[i].Opacity = opacities[i];
            zVisuals[i].Properties.InsertVector3("Translation", new Vector3(xs[i], ys[i], 0f));
            zVisuals[i].Scale = new Vector3(scales[i], scales[i], 1f);
        }
    }

    private void StopAllAnimations()
    {
        tailVisual.StopAnimation("RotationAngleInDegrees");
        tailVisual.RotationAngleInDegrees = 0f;
        bodyVisual.StopAnimation("Scale");
        bodyVisual.Scale = Vector3.One;
        headPoseVisual.StopAnimation("RotationAngleInDegrees");
        headPoseVisual.StopAnimation("Translation");
        headSwayVisual.StopAnimation("RotationAngleInDegrees");
        headSwayVisual.RotationAngleInDegrees = 0f;
        leftEarVisual.StopAnimation("RotationAngleInDegrees");
        leftEarVisual.RotationAngleInDegrees = 0f;
        openEyesVisual.StopAnimation("Scale");
        openEyesVisual.Scale = Vector3.One;
        StopSleepZAnimations();
    }

    private static (float Tilt, float Y) TargetHeadPose(ShelfCatMood mood) => mood switch
    {
        ShelfCatMood.Sleep => (5f, 3.2f),
        ShelfCatMood.Curious => (-7f, 0f),
        _ => (0f, 2.4f),
    };
}
