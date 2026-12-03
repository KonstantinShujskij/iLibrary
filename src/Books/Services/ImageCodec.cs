using Books.Documents;
using Windows.Foundation;
using Windows.Graphics.Imaging;

namespace Books.Services;

internal static class ImageCodec
{
    private const double JpegQuality = 0.88;

    public static Task SaveJpegAsync(RenderedPage page, string path) =>
        SaveJpegAsync(page.Pixels.AsSpan(0, page.Length).ToArray(), (uint)page.Width, (uint)page.Height, path);

    /// <summary>Decodes any image Windows can read, fits it into <paramref name="maxWidth"/> and saves it as JPEG.</summary>
    public static async Task SaveScaledJpegAsync(string sourcePath, string destPath, uint maxWidth) =>
        await SaveScaledJpegAsync(await File.ReadAllBytesAsync(sourcePath), destPath, maxWidth);

    public static async Task SaveScaledJpegAsync(byte[] image, string destPath, uint maxWidth)
    {
        byte[] pixels;
        uint width, height;

        using (var input = new MemoryStream(image, writable: false))
        {
            var decoder = await BitmapDecoder.CreateAsync(input.AsRandomAccessStream());
            double scale = Math.Min(1.0, Math.Min(maxWidth / (double)decoder.OrientedPixelWidth, maxWidth * 2.0 / decoder.OrientedPixelHeight));
            var transform = new BitmapTransform
            {
                ScaledWidth = Math.Max(1, (uint)Math.Round(decoder.PixelWidth * scale)),
                ScaledHeight = Math.Max(1, (uint)Math.Round(decoder.PixelHeight * scale)),
                InterpolationMode = BitmapInterpolationMode.Fant,
            };
            var data = await decoder.GetPixelDataAsync(
                BitmapPixelFormat.Bgra8,
                BitmapAlphaMode.Premultiplied,
                transform,
                ExifOrientationMode.RespectExifOrientation,
                ColorManagementMode.ColorManageToSRgb);
            pixels = data.DetachPixelData();

            bool rotated = decoder.OrientedPixelWidth != decoder.PixelWidth;
            (width, height) = rotated
                ? (transform.ScaledHeight, transform.ScaledWidth)
                : (transform.ScaledWidth, transform.ScaledHeight);
        }

        // Transparent areas go on white instead of turning black in JPEG.
        for (int i = 0; i < pixels.Length; i += 4)
        {
            int clear = 255 - pixels[i + 3];
            if (clear == 0)
                continue;
            pixels[i] = (byte)(pixels[i] + clear);
            pixels[i + 1] = (byte)(pixels[i + 1] + clear);
            pixels[i + 2] = (byte)(pixels[i + 2] + clear);
            pixels[i + 3] = 255;
        }

        await SaveJpegAsync(pixels, width, height, destPath);
    }

    private static async Task SaveJpegAsync(byte[] bgra, uint width, uint height, string path)
    {
        await using var file = new FileStream(path, FileMode.Create, FileAccess.ReadWrite, FileShare.None);
        var options = new BitmapPropertySet
        {
            ["ImageQuality"] = new BitmapTypedValue(JpegQuality, PropertyType.Single),
        };
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.JpegEncoderId, file.AsRandomAccessStream(), options);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore, width, height, 96, 96, bgra);
        await encoder.FlushAsync();
    }
}
