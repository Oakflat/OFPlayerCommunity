using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.Versioning;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using OFPlayer.WinUI.Core.Navigation;
using Windows.Foundation;
using Windows.UI.ViewManagement;

namespace OFPlayer_WinUI.Views;

internal static class PageTransition
{
    private readonly record struct Profile(
        SectionPose Exit, SectionPose Enter, double ExitMs, double EnterMs, double DelayMs, bool Horizontal = false);

    private static readonly ConditionalWeakTable<FrameworkElement, Action<bool>> edgeToEdgeHandlers = new();

    public static void SetEdgeToEdge(FrameworkElement host, bool edgeToEdge)
    {
        if (edgeToEdgeHandlers.TryGetValue(host, out var apply)) apply(edgeToEdge);
    }

    public static void AttachPerspectiveHost(FrameworkElement host, FrameworkElement mask, FrameworkElement viewport)
    {
        var visual = ElementCompositionPreview.GetElementVisual(host);
        var maskVisual = ElementCompositionPreview.GetElementVisual(mask);
        var geometry = visual.Compositor.CreateRoundedRectangleGeometry();
        var geometricClip = visual.Compositor.CreateGeometricClip(geometry);
        var bounds = new RectangleGeometry();
        var edgeToEdge = false;
        viewport.Clip = bounds;
        maskVisual.Clip = geometricClip;

        void UpdatePerspective()
        {
            var center = new Vector3((float)host.ActualWidth / 2, (float)host.ActualHeight / 2, 0);
            var projection = Matrix4x4.Identity;
            if (Motion.Enabled && !edgeToEdge) projection.M34 = -1f / 1200f;
            visual.TransformMatrix = Matrix4x4.CreateTranslation(-center) * projection * Matrix4x4.CreateTranslation(center);
        }

        void UpdateBounds()
        {
            var width = host.ActualWidth;
            var height = host.ActualHeight;
            if (edgeToEdge)
            {
                viewport.Clip = null;
                maskVisual.Clip = null;
                UpdatePerspective();
                return;
            }
            var radius = (float)Math.Min(12, Math.Min(width, height));
            bounds.Rect = new Rect(0, 0, width, height);
            viewport.Clip = bounds;
            geometry.CornerRadius = new Vector2(radius);
            // Extend the three square sides past the rectangular viewport. Only the
            // top-left curvature remains inside the viewport, in stationary coordinates.
            geometry.Size = new Vector2((float)width + radius, (float)height + radius);
            maskVisual.Clip = geometricClip;
            UpdatePerspective();
        }

        edgeToEdgeHandlers.AddOrUpdate(host, enabled =>
        {
            if (edgeToEdge == enabled) return;
            edgeToEdge = enabled;
            UpdateBounds();
        });

        host.SizeChanged += (_, _) => UpdateBounds();
        UpdateBounds();
        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041))
            WatchAnimationPreference(host, UpdateBounds);
    }

    [SupportedOSPlatform("windows10.0.19041")]
    private static void WatchAnimationPreference(FrameworkElement host, Action updateBounds)
    {
        var settings = new UISettings();
        void PreferenceChanged(UISettings sender, UISettingsAnimationsEnabledChangedEventArgs args)
        {
            host.DispatcherQueue.TryEnqueue(() =>
            {
                if (!host.IsLoaded) return;
                updateBounds();
                if (!Motion.Enabled) SectionAnimation.FinishActive(host.DispatcherQueue);
            });
        }

        settings.AnimationsEnabledChanged += PreferenceChanged;
        host.Unloaded += (_, _) => settings.AnimationsEnabledChanged -= PreferenceChanged;
        host.Loaded += (_, _) =>
        {
            settings.AnimationsEnabledChanged += PreferenceChanged;
            updateBounds();
        };
    }

    public static void Transition(FrameworkElement? outgoing, FrameworkElement incoming, ShellTransitionKind kind, int direction)
    {
        if (ReferenceEquals(outgoing, incoming)) return;
        if (!Motion.Enabled || kind == ShellTransitionKind.None)
        {
            if (outgoing is not null) Collapse(outgoing);
            SectionAnimation.Reset(incoming);
            Activate(incoming);
            return;
        }

        var profile = GetProfile(kind, direction);
        var axis = profile.Horizontal ? Vector3.UnitY : Vector3.UnitX;
        var fresh = incoming.Visibility != Visibility.Visible;
        if (outgoing is not null)
        {
            if (outgoing.Name == "VideoPageHost" || outgoing.Visibility != Visibility.Visible)
            {
                Collapse(outgoing);
            }
            else
            {
                outgoing.IsHitTestVisible = false;
                Canvas.SetZIndex(outgoing, 1);
                SectionAnimation.Play(outgoing, null, profile.Exit, profile.ExitMs, rotationAxis: axis,
                    completed: () => Collapse(outgoing));
            }
        }

        Activate(incoming);
        var mask = kind == ShellTransitionKind.WorldVideo
            ? direction > 0 ? SectionClip.CinemaRight : SectionClip.CinemaLeft : SectionClip.None;
        SectionAnimation.Play(incoming, fresh ? profile.Enter : null, SectionPose.Rest,
            profile.EnterMs, profile.DelayMs, axis, mask);
    }

    private static void Activate(FrameworkElement incoming)
    {
        Canvas.SetZIndex(incoming, 2);
        incoming.IsHitTestVisible = true;
        incoming.Visibility = Visibility.Visible;
    }

    public static void Collapse(FrameworkElement element)
    {
        element.Visibility = Visibility.Collapsed;
        SectionAnimation.Reset(element);
        element.IsHitTestVisible = true;
        Canvas.SetZIndex(element, 0);
    }

    private static Profile GetProfile(ShellTransitionKind kind, int direction) => kind switch
    {
        ShellTransitionKind.WorldHorizontal or ShellTransitionKind.WorldVideo => new(
            new(X: -30 * direction, Scale: .948f, Angle: 3.4f * direction, Opacity: 0),
            new(X: 44 * direction, Scale: .958f, Angle: -4 * direction, Opacity: 0), 145, 325, 38, true),
        ShellTransitionKind.SettingsEnter => new(
            new(Y: -12, Scale: .948f, Angle: 2.6f, Opacity: 0),
            new(Y: 38, Scale: .985f, Angle: -2.2f, Opacity: 0), 150, 330, 38),
        ShellTransitionKind.SettingsLeave => new(
            new(Y: 34, Scale: .98f, Opacity: 0),
            new(Y: -12, Scale: .952f, Angle: 2.4f, Opacity: 0), 150, 315, 36),
        ShellTransitionKind.StageElevation => new(
            new(Scale: .95f, Angle: 2.2f, Opacity: 0),
            new(Y: 20, Scale: .975f, Opacity: 0), 145, 270, 36),
        _ => new(
            new(Y: -14 * direction, Scale: .955f, Angle: 2.2f * direction, Opacity: 0),
            new(Y: 28 * direction, Scale: .97f, Angle: -2 * direction, Opacity: 0), 140, 300, 38),
    };
}
