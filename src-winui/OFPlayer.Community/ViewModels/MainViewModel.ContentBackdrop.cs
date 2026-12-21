using System.Text.Json;
using OFPlayer.WinUI.Core.Appearance;

namespace OFPlayer_WinUI.ViewModels;

/// <summary>
/// Community Edition content area backdrop: Plain, Deep Acrylic, or Cover artwork wash.
/// Commercial custom background images and plan previews are excluded.
/// </summary>
public sealed partial class MainViewModel
{
    private CancellationTokenSource? contentBackdropSave;

    public ContentBackdrop ContentBackdrop { get; private set; } = ContentBackdrop.Default;

    public ContentBackdrop ShownContentBackdrop =>
        ContentBackdrop.Kind == ContentBackdrop.Image
            ? ContentBackdrop with { Kind = ContentBackdrop.Cover }
            : ContentBackdrop;

    public async Task ChooseContentBackdropAsync(ContentBackdrop requested)
    {
        var normalized = requested.Normalize();
        if (normalized.Kind == ContentBackdrop.Image)
            normalized = normalized with { Kind = ContentBackdrop.Cover, ImageFile = "" };
        if (normalized == ContentBackdrop) return;
        ContentBackdrop = normalized;
        RaiseContentBackdropChanged();

        contentBackdropSave?.Cancel();
        var save = contentBackdropSave = new CancellationTokenSource();
        try
        {
            await Task.Delay(300, save.Token);
            await PersistPreferencesAsync(new { contentBackdrop = normalized.ToJson() });
        }
        catch (OperationCanceledException)
        {
        }
    }

    private void LoadContentBackdrop(JsonElement preferences)
    {
        var loaded = ContentBackdrop.FromPreferences(preferences);
        ContentBackdrop = loaded.Kind == ContentBackdrop.Image
            ? loaded with { Kind = ContentBackdrop.Cover, ImageFile = "" }
            : loaded;
        RaiseContentBackdropChanged();
    }

    private void RaiseContentBackdropChanged()
    {
        RaisePropertyChanged(nameof(ContentBackdrop));
        RaisePropertyChanged(nameof(ShownContentBackdrop));
    }
}
