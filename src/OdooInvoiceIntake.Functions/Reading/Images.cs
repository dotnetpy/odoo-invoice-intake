using SkiaSharp;

namespace OdooInvoiceIntake.Functions.Reading;

/// <summary>Small bitmap helpers shared by the QR scanner and the photo preparation.</summary>
internal static class Images
{
    private static readonly SKSamplingOptions Smooth = new(SKFilterMode.Linear, SKMipmapMode.Linear);

    /// <summary>A copy whose longest side is at most <paramref name="maxSide"/> pixels.</summary>
    public static SKBitmap Reduce(SKBitmap bitmap, int maxSide)
    {
        var scale = Math.Min(1.0, maxSide / (double)Math.Max(bitmap.Width, bitmap.Height));
        var info = new SKImageInfo(
            Math.Max(1, (int)Math.Round(bitmap.Width * scale)),
            Math.Max(1, (int)Math.Round(bitmap.Height * scale)),
            bitmap.ColorType,
            bitmap.AlphaType);
        return bitmap.Resize(info, Smooth) ?? throw new InvalidOperationException("Could not resize the image.");
    }

    public static SKBitmap ToGray(SKBitmap bitmap)
    {
        var gray = new SKBitmap(new SKImageInfo(bitmap.Width, bitmap.Height, SKColorType.Gray8, SKAlphaType.Opaque));
        using var canvas = new SKCanvas(gray);
        canvas.Clear(SKColors.White);
        canvas.DrawBitmap(bitmap, 0, 0, Smooth, null);
        return gray;
    }

    /// <summary>Turns a photo upright according to its EXIF orientation.</summary>
    public static SKBitmap Upright(SKBitmap bitmap, SKEncodedOrigin origin)
    {
        float w = bitmap.Width, h = bitmap.Height;
        var swap = origin is SKEncodedOrigin.LeftTop or SKEncodedOrigin.RightTop or SKEncodedOrigin.RightBottom or SKEncodedOrigin.LeftBottom;

        // Maps a source pixel (x, y) to its place in the upright image.
        SKMatrix? matrix = origin switch
        {
            SKEncodedOrigin.TopRight => new SKMatrix(-1, 0, w, 0, 1, 0, 0, 0, 1),
            SKEncodedOrigin.BottomRight => new SKMatrix(-1, 0, w, 0, -1, h, 0, 0, 1),
            SKEncodedOrigin.BottomLeft => new SKMatrix(1, 0, 0, 0, -1, h, 0, 0, 1),
            SKEncodedOrigin.LeftTop => new SKMatrix(0, 1, 0, 1, 0, 0, 0, 0, 1),
            SKEncodedOrigin.RightTop => new SKMatrix(0, -1, h, 1, 0, 0, 0, 0, 1),
            SKEncodedOrigin.RightBottom => new SKMatrix(0, -1, h, -1, 0, w, 0, 0, 1),
            SKEncodedOrigin.LeftBottom => new SKMatrix(0, 1, 0, -1, 0, w, 0, 0, 1),
            _ => null,
        };
        if (matrix is not { } transform)
        {
            return bitmap.Copy();
        }

        var upright = new SKBitmap(swap ? bitmap.Height : bitmap.Width, swap ? bitmap.Width : bitmap.Height, bitmap.ColorType, bitmap.AlphaType);
        using var canvas = new SKCanvas(upright);
        canvas.SetMatrix(transform);
        canvas.DrawBitmap(bitmap, 0, 0, Smooth, null);
        return upright;
    }
}
