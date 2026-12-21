using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using OFPlayer.WinUI.Core.Appearance;
using OFPlayer_WinUI.ViewModels;
using OFPlayer_WinUI.Views;
using OFPlayer_WinUI.Views.Backdrop;

namespace OFPlayer.Community;

/// <summary>
/// Paints the D3D11/HLSL content backdrop (Plain, DeepAcrylic, or Cover) behind the pages
/// and manages seasonal Winter chrome in Community Edition.
/// </summary>
public sealed partial class MainWindow
{
    private readonly record struct BackdropPicture(string Source, int DecodeWidth, int BlurReferenceWidth, float Radius, bool Dark);

    private static readonly string[] BackdropSurfaceThemes = { "Default", "Light" };
    private readonly Windows.UI.ViewManagement.AccessibilitySettings backdropAccessibility = new();
    private CancellationTokenSource? contentBackdropLoad;
    private BackdropPicture? contentBackdropPicture;
    private bool contentBackdropVisible;
    private bool contentBackdropThemeHooked;
    private bool gpuPresentationSuspended;
    private (ElementTheme Theme, int Strength)? deepAcrylicState;
    private (double Tint, double Luminosity)? playbackBarFrost;

    private static bool AffectsContentBackdrop(string? property) => property is
        nameof(MainViewModel.ShownContentBackdrop)
        or nameof(MainViewModel.PlaybackArtwork) or nameof(MainViewModel.CurrentTrackDetail)
        or nameof(MainViewModel.IsChristmasThemeActive) or nameof(MainViewModel.ChristmasThemePreference);

    private bool IsChristmasDecorationActive =>
        model.IsChristmasThemeActive && !backdropAccessibility.HighContrast;

    private void ApplyChristmasChrome(bool active)
    {
        PlaybackBar.SetChristmasAccent(active);
        TitleBarSnowFlurry.SetSuspended(inTray);
        PlaybackSnowFlurry.SetSuspended(inTray);
    }

    private void ApplyContentBackdrop(string? property = null)
    {
        if (closing) return;

        if (!contentBackdropThemeHooked)
        {
            ShellRoot.ActualThemeChanged += (_, _) => ApplyBackdropAccessibility();
            AppWindow.Changed += BackdropWindowChanged;
            ContentBackdropPresentation.FrameReady += OnContentBackdropFrameReady;
            ContentBackdropPresentation.RenderFailed += () => ClearContentBackdrop(keepPicture: true);
            Closed += (_, _) =>
            {
                AppWindow.Changed -= BackdropWindowChanged;
                ClearContentBackdrop();
            };
            contentBackdropThemeHooked = true;
        }

        if (inTray || gpuPresentationSuspended ||
            AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized }) return;
        var backdrop = model.ShownContentBackdrop;
        ApplyChristmasChrome(IsChristmasDecorationActive);
        SetPlaybackBarFrost(backdrop.BarFrost);
        if (!backdropAccessibility.HighContrast && backdrop.Kind == ContentBackdrop.DeepAcrylic)
        {
            ShowDeepAcrylic(backdrop.Strength);
            return;
        }
        ApplyWindowAcrylicGlass(deep: false, ShellRoot.ActualTheme, 0);

        var source = backdropAccessibility.HighContrast ? null : backdrop.Kind switch
        {
            ContentBackdrop.Cover => model.PlaybackArtwork,
            _ => null,
        };
        if (string.IsNullOrWhiteSpace(source))
        {
            ClearContentBackdrop();
            return;
        }

        var picture = new BackdropPicture(source, BackdropPixels.CoverWidth, BackdropPixels.CoverWidth,
            BackdropPixels.CoverRadius, ShellRoot.ActualTheme == ElementTheme.Dark);
        var previous = contentBackdropPicture;
        contentBackdropPicture = picture;
        if (previous?.Source == source && previous.Value.DecodeWidth == picture.DecodeWidth)
        {
            ContentBackdropPresentation.UpdateAppearance(contentBackdropLoad is null ? picture.Radius : null, picture.Dark);
            if (contentBackdropVisible) SetPageSurfaceOpacity(backdrop.SurfaceOpacity);
            return;
        }

        ContentBackdropPresentation.CancelPending();
        ContentBackdropPresentation.UpdateAppearance(null, picture.Dark);
        _ = LoadContentBackdropAsync(picture);
    }

    private void ApplyBackdropAccessibility()
    {
        if (closing) return;
        ApplyContentBackdrop();
        OpenedPlayer.RefreshStageContrast();
    }

    private void BackdropWindowChanged(AppWindow sender, AppWindowChangedEventArgs args)
    {
        if (closing || (!args.DidVisibilityChange && !args.DidSizeChange && !args.DidPresenterChange)) return;
        var suspended = !sender.IsVisible || sender.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized };
        if (gpuPresentationSuspended == suspended) return;
        gpuPresentationSuspended = suspended;
        OpenedPlayer.SetPresentationSuspended(suspended);
        if (suspended) ClearContentBackdrop();
        else ApplyContentBackdrop();
    }

    private void ApplyWindowAcrylicGlass(bool deep, ElementTheme theme, int strength)
    {
        if (SystemBackdrop is ThinDesktopAcrylicBackdrop acrylic)
            acrylic.ApplyGlass(deep, theme, strength);
    }

    private void ShowDeepAcrylic(int strength)
    {
        var theme = ShellRoot.ActualTheme;
        ApplyWindowAcrylicGlass(deep: true, theme, strength);
        var next = (theme, strength);
        if (deepAcrylicState != next)
        {
            ClearContentBackdrop();
            deepAcrylicState = next;
        }
        SetPageSurfaceOpacity(1);
    }

    private async Task LoadContentBackdropAsync(BackdropPicture picture)
    {
        contentBackdropLoad?.Cancel();
        using var load = new CancellationTokenSource();
        contentBackdropLoad = load;
        try
        {
            var bytes = await ArtworkLoader.ReadBytesAsync(picture.Source, load.Token);
            var image = await BackdropBitmap.DecodeAsync(bytes, picture.DecodeWidth, load.Token);
            if (load.IsCancellationRequested || closing || inTray || gpuPresentationSuspended) return;
            if (image is null || contentBackdropPicture is not { } latest) ClearContentBackdrop(keepPicture: true);
            else ShowContentBackdrop(image, latest);
        }
        catch (OperationCanceledException) when (load.IsCancellationRequested) { }
        catch (Exception error)
        {
            OFPlayer_WinUI.Services.PreviewLog.Write($"content backdrop load failed: {error.GetType().Name}: {error.Message}");
            if (!load.IsCancellationRequested) ClearContentBackdrop(keepPicture: true);
        }
        finally
        {
            if (ReferenceEquals(contentBackdropLoad, load)) contentBackdropLoad = null;
        }
    }

    private void ShowContentBackdrop(BackdropImage image, BackdropPicture picture)
    {
        deepAcrylicState = null;
        ContentBackdropLayer.Visibility = Visibility.Visible;
        ContentBackdropPresentation.Show(image, picture.BlurReferenceWidth, picture.Radius, picture.Dark);
        if (contentBackdropVisible) OnContentBackdropFrameReady();
    }

    private void OnContentBackdropFrameReady()
    {
        contentBackdropVisible = true;
        SetPageSurfaceOpacity(model.ShownContentBackdrop.SurfaceOpacity);
    }

    private void ClearContentBackdrop(bool keepPicture = false)
    {
        if (inTray)
        {
            TitleBarSnowFlurry.SetSuspended(true);
            PlaybackSnowFlurry.SetSuspended(true);
        }
        contentBackdropLoad?.Cancel();
        deepAcrylicState = null;
        if (!keepPicture) contentBackdropPicture = null;
        ContentBackdropPresentation.Clear();
        ContentBackdropLayer.Visibility = Visibility.Collapsed;
        if (!contentBackdropVisible) return;
        contentBackdropVisible = false;
        SetPageSurfaceOpacity(1);
    }

    private static void SetPageSurfaceOpacity(double opacity)
    {
        var plain = opacity >= 1;
        var darkOpacity = plain ? 1 : Math.Round(0.24 + 0.76 * opacity, 3);
        foreach (var theme in BackdropSurfaceThemes)
        {
            if (!Application.Current.Resources.ThemeDictionaries.TryGetValue(theme, out var entry) ||
                entry is not ResourceDictionary surfaces) continue;
            var target = theme == "Default" ? darkOpacity : opacity;
            SetOpacity(surfaces, "OFPlayerContentSurfaceBrush", target);
            SetOpacity(surfaces, "OFPlayerChromeSurfaceBrush", target);
            SetOpacity(surfaces, "OFPlayerSheetSurfaceBrush", plain ? 1 : 0);
        }

        static void SetOpacity(ResourceDictionary surfaces, string key, double value)
        {
            if (surfaces.TryGetValue(key, out var brush) && brush is Brush surface) surface.Opacity = value;
        }
    }

    private void SetPlaybackBarFrost((double Tint, double Luminosity) frost)
    {
        if (playbackBarFrost == frost) return;
        playbackBarFrost = frost;
        foreach (var theme in BackdropSurfaceThemes)
        {
            if (!Application.Current.Resources.ThemeDictionaries.TryGetValue(theme, out var entry) ||
                entry is not ResourceDictionary surfaces ||
                !surfaces.TryGetValue("OFPlayerPlaybackSurfaceBrush", out var brush) ||
                brush is not AcrylicBrush glass) continue;
            if (theme == "Default")
            {
                glass.TintOpacity = Math.Max(0.34, frost.Tint);
                glass.TintLuminosityOpacity = Math.Max(0.56, frost.Luminosity);
            }
            else
            {
                glass.TintOpacity = frost.Tint;
                glass.TintLuminosityOpacity = frost.Luminosity;
            }
        }
    }
}
