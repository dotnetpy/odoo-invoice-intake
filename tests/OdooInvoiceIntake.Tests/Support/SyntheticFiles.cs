using SkiaSharp;
using ZXingCpp;

namespace OdooInvoiceIntake.Tests.Support;

/// <summary>Synthetic photos and PDFs, drawn in the test. Nothing here comes from a real invoice.</summary>
internal static class SyntheticFiles
{
    /// <summary>A QR code with the given text, as a grayscale bitmap.</summary>
    public static SKBitmap QrBitmap(string text, int scale = 4)
    {
        using var barcode = new BarcodeCreator(BarcodeFormat.QRCode).From(text);
        using var image = barcode.ToImage(new WriterOptions { Scale = scale, AddQuietZones = true });
        var pixels = image.ToArray();
        var bitmap = new SKBitmap(new SKImageInfo(image.Width, image.Height, SKColorType.Gray8, SKAlphaType.Opaque));
        System.Runtime.InteropServices.Marshal.Copy(pixels, 0, bitmap.GetPixels(), pixels.Length);
        return bitmap;
    }

    /// <summary>A "photo": a white page with the QR code somewhere on it, optionally rotated.</summary>
    public static byte[] PhotoWithQr(string text, int width = 1200, int height = 1600, float degrees = 0, SKEncodedImageFormat format = SKEncodedImageFormat.Jpeg)
    {
        using var qr = QrBitmap(text);
        using var page = new SKBitmap(width, height);
        using (var canvas = new SKCanvas(page))
        {
            canvas.Clear(SKColors.White);
            canvas.RotateDegrees(degrees, width / 2f, height / 2f);
            canvas.DrawBitmap(qr, (width - qr.Width) / 2f, height * 0.6f, new SKSamplingOptions(SKFilterMode.Nearest), null);
        }

        return Encode(page, format);
    }

    /// <summary>An A4 PDF with the QR code on the given page (counted from 0).</summary>
    public static byte[] PdfWithQr(string text, int pages = 1, int qrPage = 0)
    {
        using var qr = QrBitmap(text);
        using var stream = new MemoryStream();
        using (var document = SKDocument.CreatePdf(stream))
        {
            for (var index = 0; index < pages; index++)
            {
                var canvas = document.BeginPage(595, 842);
                canvas.Clear(SKColors.White);
                if (index == qrPage)
                {
                    canvas.DrawBitmap(qr, new SKRect(400, 650, 520, 770), new SKSamplingOptions(SKFilterMode.Nearest), null);
                }

                document.EndPage();
            }
        }

        return stream.ToArray();
    }

    /// <summary>A plain image, left half black and right half white.</summary>
    public static SKBitmap HalfBlack(int width, int height)
    {
        var bitmap = new SKBitmap(width, height);
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(SKColors.White);
        using var black = new SKPaint { Color = SKColors.Black };
        canvas.DrawRect(0, 0, width / 2f, height, black);
        return bitmap;
    }

    public static byte[] Encode(SKBitmap bitmap, SKEncodedImageFormat format = SKEncodedImageFormat.Jpeg)
    {
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(format, 95);
        return data.ToArray();
    }

    /// <summary>Adds an EXIF block with the given orientation (1 to 8) to a JPEG.</summary>
    public static byte[] WithExifOrientation(byte[] jpeg, ushort orientation)
    {
        byte[] exif =
        [
            0xFF, 0xE1, 0x00, 0x22, // APP1, length 34
            (byte)'E', (byte)'x', (byte)'i', (byte)'f', 0, 0,
            (byte)'M', (byte)'M', 0x00, 0x2A, 0x00, 0x00, 0x00, 0x08, // big-endian TIFF header
            0x00, 0x01, // one entry
            0x01, 0x12, 0x00, 0x03, 0x00, 0x00, 0x00, 0x01, (byte)(orientation >> 8), (byte)orientation, 0x00, 0x00,
            0x00, 0x00, 0x00, 0x00, // no next IFD
        ];
        return [.. jpeg[..2], .. exif, .. jpeg[2..]];
    }
}
