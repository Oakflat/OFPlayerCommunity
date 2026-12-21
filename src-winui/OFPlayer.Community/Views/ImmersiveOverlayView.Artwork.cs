using System.Numerics;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using OFPlayer_WinUI.Services;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using Windows.UI;

namespace OFPlayer_WinUI.Views;

/// <summary>
/// Track metadata heading, clickable artist links, hero cover Composition drop shadow,
/// and high-DPI native WIC cover decoder for <see cref="ImmersiveOverlayView"/>.
/// </summary>
public sealed partial class ImmersiveOverlayView
{
    private void SetMetadata(string title, string artist, IReadOnlyList<string> artists, bool canNavigate, string? artwork, bool animateCover)
    {
        currentTitle = title;
        currentArtist = artist;
        UpdateMetadataHeading();
        RebuildArtistLinks(artist, artists, canNavigate);

        var nextArt = string.IsNullOrWhiteSpace(artwork) ? null : artwork;
        if (!string.Equals(currentArtwork, nextArt, StringComparison.Ordinal))
        {
            currentArtwork = nextArt;
            backdrop.UpdateArtwork(nextArt);
            _ = ApplyCoverArtworkAsync(nextArt, animateCover);
        }
    }

    private void UpdateMetadataHeading()
    {
        TrackTitleText.Text = !string.IsNullOrWhiteSpace(currentTitle)
            ? currentTitle
            : activeTrackId is not null ? Localization.Get("immersive.unknownTrack") : "OFPlayer";

        var trimmed = currentTitle.Trim();
        ArtworkMonogramText.Text = trimmed.Length == 0
            ? "♪"
            : char.IsAsciiLetter(trimmed[0]) ? char.ToUpperInvariant(trimmed[0]).ToString() : trimmed[..1];
    }

    private void RebuildArtistLinks(string artist, IReadOnlyList<string> artists, bool canNavigate)
    {
        ArtistLinksHost.Children.Clear();
        if (canNavigate && artists.Count > 0)
        {
            ArtistLinksHost.Visibility = Visibility.Visible;
            ArtistPlainText.Visibility = Visibility.Collapsed;
            var font = (FontFamily)Resources["ImmersiveTextFont"];
            for (var i = 0; i < artists.Count; i++)
            {
                if (i > 0)
                {
                    ArtistLinksHost.Children.Add(new TextBlock
                    {
                        Text = " / ",
                        FontFamily = font,
                        FontSize = 13.5,
                        Foreground = artistLinkBrush,
                        VerticalAlignment = VerticalAlignment.Center,
                        IsTextScaleFactorEnabled = false,
                    });
                }

                var name = artists[i];
                var linkText = new TextBlock
                {
                    Text = name,
                    FontFamily = font,
                    FontSize = 13.5,
                    Foreground = artistLinkBrush,
                    VerticalAlignment = VerticalAlignment.Center,
                    IsTextScaleFactorEnabled = false,
                };
                var btn = new Button
                {
                    Padding = new Thickness(0),
                    MinWidth = 0,
                    MinHeight = 0,
                    BorderThickness = new Thickness(0),
                    Background = new SolidColorBrush(Color.FromArgb(0, 0, 0, 0)),
                    IsTabStop = false,
                    Content = linkText,
                };
                btn.PointerEntered += (_, _) => linkText.Foreground = artistLinkHoverBrush;
                btn.PointerExited += (_, _) => linkText.Foreground = artistLinkBrush;
                btn.Click += async (_, _) =>
                {
                    if (viewModel is { CanNavigateLocalMetadata: true } vm)
                    {
                        CloseRequested?.Invoke(this, EventArgs.Empty);
                        await vm.NavigateToArtistAsync(name);
                    }
                };
                ArtistLinksHost.Children.Add(btn);
            }
        }
        else
        {
            ArtistLinksHost.Visibility = Visibility.Collapsed;
            ArtistPlainText.Visibility = string.IsNullOrWhiteSpace(artist) ? Visibility.Collapsed : Visibility.Visible;
            ArtistPlainText.Text = artist;
        }
    }

    private void InitializeArtworkShadow()
    {
        var compositor = ElementCompositionPreview.GetElementVisual(ArtworkShadowHost).Compositor;
        var shadow = compositor.CreateDropShadow();
        shadow.Color = Color.FromArgb(145, 0, 0, 0);
        shadow.BlurRadius = 56f;
        shadow.Offset = new Vector3(0f, 18f, 0f);
        artworkShadowVisual = compositor.CreateSpriteVisual();
        artworkShadowVisual.Shadow = shadow;
        UpdateArtworkShadowSize(ArtworkCard.Width);
        ElementCompositionPreview.SetElementChildVisual(ArtworkShadowHost, artworkShadowVisual);
    }

    private void UpdateArtworkShadowSize(double artSize)
    {
        if (artworkShadowVisual is null) return;
        const float inset = 6f;
        var side = (float)Math.Max(0, artSize - inset * 2);
        artworkShadowVisual.Size = new Vector2(side, side);
        artworkShadowVisual.Offset = new Vector3(inset, inset, 0f);
    }

    private void ReleaseHeroCoverBitmap()
    {
        artworkLoadCts?.Cancel();
        artworkLoadCts?.Dispose();
        artworkLoadCts = null;
        ArtworkImageBrush.ImageSource = null;
        ArtworkImageLayer.Visibility = Visibility.Collapsed;
        ArtworkPlaceholder.Visibility = Visibility.Visible;
    }

    private void EnsureHeroCoverLoaded()
    {
        if (currentArtwork is not null && ArtworkImageBrush.ImageSource is null)
            _ = ApplyCoverArtworkAsync(currentArtwork, animate: false);
    }

    private async Task ApplyCoverArtworkAsync(string? source, bool animate)
    {
        artworkLoadCts?.Cancel();
        artworkLoadCts?.Dispose();
        artworkLoadCts = null;

        if (source is null)
        {
            ArtworkImageBrush.ImageSource = null;
            ArtworkImageLayer.Visibility = Visibility.Collapsed;
            ArtworkPlaceholder.Visibility = Visibility.Visible;
            return;
        }

        var cts = new CancellationTokenSource();
        artworkLoadCts = cts;
        var bitmap = await DecodeHeroCoverAsync(source, cts.Token);
        if (closed || cts.IsCancellationRequested || !string.Equals(currentArtwork, source, StringComparison.Ordinal)) return;

        ArtworkImageBrush.ImageSource = bitmap;
        var loaded = bitmap is not null;
        ArtworkImageLayer.Visibility = loaded ? Visibility.Visible : Visibility.Collapsed;
        ArtworkPlaceholder.Visibility = loaded ? Visibility.Collapsed : Visibility.Visible;

        if (animate && loaded && Motion.Enabled && presentationActive)
        {
            var v = ElementCompositionPreview.GetElementVisual(ArtworkCard);
            var c = v.Compositor;
            var ease = Motion.Ease(c, EnterEase);
            var op = c.CreateScalarKeyFrameAnimation();
            op.InsertKeyFrame(0f, 0.2f);
            op.InsertKeyFrame(1f, 1f, ease);
            op.Duration = TimeSpan.FromMilliseconds(320);
            var tr = c.CreateVector3KeyFrameAnimation();
            tr.InsertKeyFrame(0f, new Vector3(0f, 10f, 0f));
            tr.InsertKeyFrame(1f, Vector3.Zero, ease);
            tr.Duration = TimeSpan.FromMilliseconds(320);
            v.StartAnimation("Opacity", op);
            v.StartAnimation("Translation", tr);
        }
    }

    private async Task<BitmapImage?> DecodeHeroCoverAsync(string source, CancellationToken cancellation)
    {
        try
        {
            var bytes = await ArtworkLoader.ReadBytesAsync(source, cancellation);
            cancellation.ThrowIfCancellationRequested();
            using var stream = new InMemoryRandomAccessStream();
            await stream.WriteAsync(bytes.AsBuffer());
            cancellation.ThrowIfCancellationRequested();
            stream.Seek(0);

            int decodeWidth = 0;
            int decodeHeight = 0;
            try
            {
                var decoder = await BitmapDecoder.CreateAsync(stream);
                var natW = (int)decoder.PixelWidth;
                var natH = (int)decoder.PixelHeight;
                var scale = XamlRoot?.RasterizationScale ?? 1.5;
                var maxShortSide = Math.Clamp((int)Math.Ceiling(Math.Max(ArtworkCard.Width, 440) * scale * 1.25), 768, 1200);
                if (natW > 0 && natH > 0 && Math.Min(natW, natH) > maxShortSide)
                {
                    if (natW <= natH) decodeWidth = maxShortSide;
                    else decodeHeight = maxShortSide;
                }
            }
            catch
            {
                decodeWidth = 1024;
            }

            cancellation.ThrowIfCancellationRequested();
            stream.Seek(0);
            var bitmap = new BitmapImage { DecodePixelType = DecodePixelType.Physical };
            if (decodeWidth > 0) bitmap.DecodePixelWidth = decodeWidth;
            else if (decodeHeight > 0) bitmap.DecodePixelHeight = decodeHeight;
            await bitmap.SetSourceAsync(stream);
            return bitmap;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception error)
        {
            PreviewLog.Write($"immersive hero cover decode failed: {error.GetType().Name}: {error.Message}");
            return null;
        }
    }
}
