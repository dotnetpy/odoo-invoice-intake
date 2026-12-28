using OdooInvoiceIntake.Core.Reading;
using PDFtoImage;
using SkiaSharp;
using ZXingCpp;

namespace OdooInvoiceIntake.Functions.Reading;

/// <summary>
/// Finds QR codes with zxing-cpp, the same engine as the previous system. PDF pages are rendered
/// first; only the first pages are scanned, because the AT code sits on the first page. Photos are
/// tried at full size and then reduced, which helps with large, noisy photos.
/// </summary>
public sealed class QrScanner : IQrScanner
{
    private const int MaxPdfPages = 3;
    private const int RenderDpi = 216;
    private static readonly int[] PhotoSides = [1600, 1000];

    public IReadOnlyList<string> Scan(InvoiceDocument document, CancellationToken cancellationToken)
    {
        var content = document.Original.ToArray();
        return document.IsPhoto ? ScanPhoto(content, cancellationToken) : ScanPdf(content, cancellationToken);
    }

    private static List<string> ScanPhoto(byte[] content, CancellationToken cancellationToken)
    {
        using var stream = new MemoryStream(content, writable: false);
        using var codec = SKCodec.Create(stream);
        using var photo = codec is null ? null : SKBitmap.Decode(codec);
        if (photo is null)
        {
            return [];
        }

        var found = Read(photo);
        foreach (var side in PhotoSides)
        {
            if (found.Count > 0 || Math.Max(photo.Width, photo.Height) <= side)
            {
                break;
            }

            cancellationToken.ThrowIfCancellationRequested();
            using var reduced = Images.Reduce(photo, side);
            found = Read(reduced);
        }

        return found;
    }

    private static List<string> ScanPdf(byte[] content, CancellationToken cancellationToken)
    {
        if (!(OperatingSystem.IsLinux() || OperatingSystem.IsMacOS() || OperatingSystem.IsWindows()))
        {
            return [];
        }

        int pages;
        try
        {
            pages = Conversion.GetPageCount(content);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // Not a PDF PDFium can open: there is no QR to find.
            return [];
        }

        var found = new List<string>();
        var options = new RenderOptions(Dpi: RenderDpi, Grayscale: true);
        for (var page = 0; page < Math.Min(pages, MaxPdfPages) && found.Count == 0; page++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var image = Conversion.ToImage(content, page, options: options);
            found.AddRange(Read(image));
        }

        return found;
    }

    private static List<string> Read(SKBitmap bitmap)
    {
        using var gray = bitmap.ColorType == SKColorType.Gray8 ? null : Images.ToGray(bitmap);
        var source = gray ?? bitmap;
        using var options = new ReaderOptions
        {
            Formats = BarcodeFormat.QRCode,
            TryHarder = true,
            TryRotate = true,
            TryInvert = true,
            TryDownscale = true,
        };
        var barcodes = BarcodeReader.Read(source.GetPixelSpan(), source.Width, source.Height, ImageFormat.Lum, source.RowBytes, 1, options);
        try
        {
            return [.. barcodes.Where(b => b.IsValid && !string.IsNullOrEmpty(b.Text)).Select(b => b.Text)];
        }
        finally
        {
            foreach (var barcode in barcodes)
            {
                barcode.Dispose();
            }
        }
    }
}
