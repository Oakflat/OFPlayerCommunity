using Microsoft.UI.Composition;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace OFPlayer_WinUI.Views;

/// <summary>
/// Desktop glass that reveals windows behind the player. WinUI 1.8 exposes
/// the Thin variant on the controller, and supports switching to a deeper
/// smoked/frosted acrylic when the user chooses Deep Acrylic in Appearance.
/// </summary>
public sealed class ThinDesktopAcrylicBackdrop : SystemBackdrop
{
    private readonly Dictionary<ICompositionSupportsSystemBackdrop, DesktopAcrylicController> controllers = new();
    private bool deepGlass;
    private ElementTheme glassTheme = ElementTheme.Light;
    private int glassStrength = 35;

    /// <summary>Switches the window's acrylic glass between default Thin glass and Deep Acrylic.</summary>
    public void ApplyGlass(bool deep, ElementTheme theme, int strength)
    {
        var clamped = Math.Clamp(strength, 10, 100);
        if (deepGlass == deep && glassTheme == theme && glassStrength == clamped) return;
        deepGlass = deep;
        glassTheme = theme;
        glassStrength = clamped;
        foreach (var controller in controllers.Values) ApplyToController(controller);
    }

    protected override void OnTargetConnected(ICompositionSupportsSystemBackdrop connectedTarget, XamlRoot xamlRoot)
    {
        base.OnTargetConnected(connectedTarget, xamlRoot);
        var controller = new DesktopAcrylicController { Kind = DesktopAcrylicKind.Thin };
        try
        {
            // Keep native theme, activation, transparency and high-contrast policy.
            controller.SetSystemBackdropConfiguration(GetDefaultSystemBackdropConfiguration(connectedTarget, xamlRoot));
            ApplyToController(controller);
            controller.AddSystemBackdropTarget(connectedTarget);
            controllers.Add(connectedTarget, controller);
        }
        catch
        {
            controller.Dispose();
            throw;
        }
    }

    protected override void OnDefaultSystemBackdropConfigurationChanged(
        ICompositionSupportsSystemBackdrop target, XamlRoot xamlRoot)
    {
        base.OnDefaultSystemBackdropConfigurationChanged(target, xamlRoot);
        if (controllers.TryGetValue(target, out var controller))
        {
            controller.SetSystemBackdropConfiguration(GetDefaultSystemBackdropConfiguration(target, xamlRoot));
            ApplyToController(controller);
        }
    }

    protected override void OnTargetDisconnected(ICompositionSupportsSystemBackdrop disconnectedTarget)
    {
        if (controllers.Remove(disconnectedTarget, out var controller))
        {
            controller.RemoveSystemBackdropTarget(disconnectedTarget);
            controller.Dispose();
        }
        base.OnTargetDisconnected(disconnectedTarget);
    }

    private void ApplyToController(DesktopAcrylicController controller)
    {
        if (!deepGlass)
        {
            controller.ResetProperties();
            controller.Kind = DesktopAcrylicKind.Thin;
            return;
        }

        // Map the user's Strength slider (10..100) onto smoked acrylic depth while keeping
        // sidebar and title-bar typography cleanly readable in both Light and Dark themes.
        var t = (glassStrength - 10.0) / 90.0;
        controller.Kind = DesktopAcrylicKind.Base;
        if (glassTheme == ElementTheme.Dark)
        {
            var tint = LerpColor(0x14, 0x17, 0x1E, 0x06, 0x07, 0x0A, t);
            controller.TintColor = tint;
            controller.FallbackColor = LerpColor(0x18, 0x1B, 0x23, 0x0B, 0x0D, 0x11, t);
            controller.TintOpacity = (float)(0.64 + t * 0.30);
            controller.LuminosityOpacity = (float)(0.78 + t * 0.18);
        }
        else
        {
            var tint = LerpColor(0xC2, 0xC9, 0xD4, 0x8E, 0x99, 0xAA, t);
            controller.TintColor = tint;
            controller.FallbackColor = LerpColor(0xD4, 0xDA, 0xE2, 0xA8, 0xB2, 0xC0, t);
            controller.TintOpacity = (float)(0.48 + t * 0.38);
            controller.LuminosityOpacity = (float)(0.70 + t * 0.24);
        }
    }

    private static Windows.UI.Color LerpColor(byte r0, byte g0, byte b0, byte r1, byte g1, byte b1, double t) =>
        Windows.UI.Color.FromArgb(
            255,
            (byte)Math.Round(r0 + (r1 - r0) * t),
            (byte)Math.Round(g0 + (g1 - g0) * t),
            (byte)Math.Round(b0 + (b1 - b0) * t));
}
