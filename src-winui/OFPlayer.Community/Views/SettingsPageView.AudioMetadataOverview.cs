using Microsoft.UI.Xaml;
using OFPlayer_WinUI.Services;

namespace OFPlayer_WinUI.Views;

public sealed partial class SettingsPageView
{
    private AudioMetadataOverviewDialog? audioMetadataOverviewDialog;

    private void ApplyAudioMetadataOverviewEntry() => AudioMetadataOverviewButton.IsEnabled =
        audioMetadataOverviewDialog is null && viewModel?.AudioMetadataOverviewAvailable == true;

    private void CloseAudioMetadataOverviewDialog() => audioMetadataOverviewDialog?.Dismiss();

    private async void OpenAudioMetadataOverview(object sender, RoutedEventArgs args)
    {
        if (viewModel is not { } model || !pageLoaded || Visibility != Visibility.Visible ||
            XamlRoot is null || audioMetadataOverviewDialog is not null || !model.AudioMetadataOverviewAvailable) return;
        var dialog = new AudioMetadataOverviewDialog(model) { XamlRoot = XamlRoot };
        audioMetadataOverviewDialog = dialog;
        ApplyAudioMetadataOverviewEntry();
        try { await dialog.ShowAsync(); }
        catch (Exception error) { PreviewLog.Write($"stored metadata dialog deferred: {error.GetType().Name}"); }
        finally
        {
            dialog.Dismiss();
            if (ReferenceEquals(audioMetadataOverviewDialog, dialog)) audioMetadataOverviewDialog = null;
            if (pageLoaded && Visibility == Visibility.Visible) ApplyAudioMetadataOverviewEntry();
        }
    }
}
