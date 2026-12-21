using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using OFPlayer_WinUI.Services;

namespace OFPlayer.Community;

public sealed partial class MainWindow
{
    private bool missingTracksDialogOpen;

    private void ApplyMissingTracksReviewState()
    {
        var review = model.PendingMissingTracksReview;
        SetInfoBarOpen(MissingTracksInfoBar, review is not null && !closing);
        if (review is null) return;

        var elsewhere = model.IsRemoteMode || model.ActiveLibraryId != review.LibraryId;
        MissingTracksInfoBar.Message = Localization.Format(elsewhere ? "missing.message.other" : "missing.message",
            ("count", review.MissingTotal.ToString("N0", Localization.Culture)));
        MissingReviewButton.IsEnabled = !model.IsMissingCleanupRunning;
        MissingKeepButton.IsEnabled = !model.IsMissingCleanupRunning;
    }

    private void KeepMissingTracksClick(object sender, RoutedEventArgs args) => model.KeepMissingTracks();

    private async void ReviewMissingTracksClick(object sender, RoutedEventArgs args)
    {
        if (model.PendingMissingTracksReview is not { } review || closing || missingTracksDialogOpen) return;

        if (model.IsRemoteMode || model.ActiveLibraryId != review.LibraryId)
        {
            MissingTracksInfoBar.Message = Localization.Get("missing.switchBack");
            return;
        }

        if (ShellRoot.XamlRoot is null) return;

        missingTracksDialogOpen = true;
        try
        {
            var lines = new List<string> { Localization.Get("missing.dialog.intro") };
            lines.AddRange(review.Tracks.Take(8).Select(track =>
                "  " + (string.IsNullOrWhiteSpace(track.Title) ? track.TrackId : track.Title)));
            if (review.Tracks.Count > 8)
                lines.Add("  " + Localization.Format("missing.dialog.more", ("count", review.Tracks.Count.ToString())));
            lines.Add(string.Empty);
            if (review.IsTruncated)
                lines.Add(Localization.Format("missing.dialog.batch", ("shown", review.Tracks.Count.ToString()), ("total", review.MissingTotal.ToString())));
            else if (review.AffectedPlaylistCount is int playlists and > 0)
                lines.Add(Localization.Format("missing.dialog.playlists", ("playlists", playlists.ToString())));
            lines.Add(Localization.Get("missing.dialog.outcome"));

            var dialog = new ContentDialog
            {
                Title = Localization.Get("missing.dialog.title"),
                Content = new ScrollViewer
                {
                    MaxHeight = 360,
                    Content = new TextBlock { Text = string.Join("\n", lines), TextWrapping = TextWrapping.Wrap, MaxWidth = 480 },
                },
                PrimaryButtonText = Localization.Get("missing.dialog.remove"),
                CloseButtonText = Localization.Get("missing.keep"),
                DefaultButton = ContentDialogButton.Close,
                XamlRoot = ShellRoot.XamlRoot,
            };

            if (await dialog.ShowAsync() == ContentDialogResult.Primary)
                await model.ConfirmMissingTracksCleanupAsync(review);
            else
                model.KeepMissingTracks(review);
        }
        catch (Exception error)
        {
            PreviewLog.Write($"missing-track review deferred: {error.GetType().Name}: {error.Message}");
        }
        finally
        {
            missingTracksDialogOpen = false;
        }
    }
}
