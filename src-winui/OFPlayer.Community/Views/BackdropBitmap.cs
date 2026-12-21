using System.Numerics;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml.Media.Imaging;
using OFPlayer_WinUI.Views.Backdrop;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace OFPlayer_WinUI.Views;

internal static class BackdropBitmap
{
    public static Task<BackdropImage?> DecodeAsync(byte[] bytes, int maxWidth, CancellationToken cancellation) =>
        Task.Run(async () =>
        {
            using var stream = new InMemoryRandomAccessStream();
            await stream.WriteAsync(bytes.AsBuffer()).AsTask(cancellation);
            stream.Seek(0);
            return await DecodeAsync(stream, maxWidth, cancellation);
        }, cancellation);

    public static async Task<BackdropImage?> DecodeAsync(IRandomAccessStream stream, int maxWidth, CancellationToken cancellation)
    {
        var decoder = await BitmapDecoder.CreateAsync(stream).AsTask(cancellation);
        var originalWidth = decoder.OrientedPixelWidth;
        var originalHeight = decoder.OrientedPixelHeight;
        if (originalWidth == 0 || originalHeight == 0) return null;

        // WIC scales before applying EXIF. Bound the long side as well for extreme portrait images.
        var scale = Math.Min(1, Math.Min((double)maxWidth / originalWidth, 4096.0 / originalHeight));
        var width = Math.Max(1, (int)Math.Round(originalWidth * scale));
        var height = Math.Max(1, (int)Math.Round(originalHeight * scale));
        var rotated = originalWidth != decoder.PixelWidth;
        var transform = new BitmapTransform
        {
            ScaledWidth = (uint)(rotated ? height : width),
            ScaledHeight = (uint)(rotated ? width : height),
            InterpolationMode = BitmapInterpolationMode.Fant,
        };
        var data = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
            transform, ExifOrientationMode.RespectExifOrientation, ColorManagementMode.ColorManageToSRgb).AsTask(cancellation);
        return new(data.DetachPixelData(), width, height);
    }

    // Settings thumbnails do not need a Direct3D device or any pixel processing.
    public static async Task<BitmapImage> CreateThumbnailAsync(byte[] bytes, int maxWidth, CancellationToken cancellation)
    {
        using var stream = new InMemoryRandomAccessStream();
        await stream.WriteAsync(bytes.AsBuffer()).AsTask(cancellation);
        stream.Seek(0);
        var bitmap = new BitmapImage { DecodePixelWidth = maxWidth, DecodePixelType = DecodePixelType.Physical };
        await bitmap.SetSourceAsync(stream).AsTask(cancellation);
        return bitmap;
    }

    public static BackdropImageSurface CreateGpuImageSource(BackdropImage image, int radius, bool darkMode = false)
    {
        try { return Draw(); }
        catch (Exception error) when (BackdropInterop.IsDeviceLost(error)) { return Draw(); }

        BackdropImageSurface Draw()
        {
            using var gpu = new BackdropDevice();
            using var input = gpu.Upload(image);
            using var blur = new BackdropBlur();
            using var target = gpu.CreateTexture(image.Width, image.Height, sample: false);
            var softened = blur.Render(gpu, input, MathF.Sqrt(radius * (radius + 1)));
            gpu.Composite(softened, target.Target, target.Width, target.Height, Vector2.One, dark: darkMode);
            var output = new BackdropImageSurface(gpu, target.Width, target.Height, opaque: darkMode);
            try
            {
                output.Publish(gpu, target);
                return output;
            }
            catch
            {
                output.Dispose();
                throw;
            }
        }
    }
}
