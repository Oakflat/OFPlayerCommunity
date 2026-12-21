using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using OFPlayer_WinUI.Services;
using OFPlayer_WinUI.Views.Backdrop;

namespace OFPlayer_WinUI.Views;

public sealed partial class OpenedPlayerView
{
    private BackdropImage? audioAmbientPixels;
    private BackdropImageSurface? audioAmbientSurface;

    private async Task LoadAudioAmbientAsync(byte[] bytes, int request, CancellationToken cancellation)
    {
        if (accessibility.HighContrast) return;
        var pixels = await BackdropBitmap.DecodeAsync(bytes, 160, cancellation);
        if (request != generation || cancellation.IsCancellationRequested || pixels is null) return;
        audioAmbientPixels = pixels;
        RestoreAudioAmbient(animate: true);
    }

    private void RestoreAudioAmbient(bool animate = false)
    {
        if (audioAmbientSurface is not null || audioAmbientPixels is null || !CanRenderOpenedStage || accessibility.HighContrast) return;
        try
        {
            audioAmbientSurface = BackdropBitmap.CreateGpuImageSource(audioAmbientPixels, radius: 14);
            AudioAmbientImage.Source = audioAmbientSurface.Source;
            AudioAmbientImage.Opacity = 0.80;
            AudioAmbientImage.Visibility = Visibility.Visible;
            if (animate) Motion.FadeIn(AudioAmbientImage, Motion.SlowMs);
        }
        catch (Exception error) { PreviewLog.Write($"opened audio ambient failed: {error.Message}"); }
    }

    private void ReleaseAudioAmbient(bool keepPixels)
    {
        AudioAmbientImage.Source = null;
        AudioAmbientImage.Visibility = Visibility.Collapsed;
        audioAmbientSurface?.Dispose();
        audioAmbientSurface = null;
        if (!keepPixels) audioAmbientPixels = null;
    }
}
