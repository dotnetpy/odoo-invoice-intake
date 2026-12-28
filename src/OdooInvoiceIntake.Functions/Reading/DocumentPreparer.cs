using Microsoft.Extensions.Options;
using OdooInvoiceIntake.Core.Reading;
using SkiaSharp;

namespace OdooInvoiceIntake.Functions.Reading;

/// <summary>
/// Prepares a file for the readers. Photos are turned upright (EXIF orientation), reduced and sent
/// as JPEG: phone photos are large and often stored sideways. PDFs go as they are. The original is
/// always kept for the QR code and the Odoo attachment.
/// </summary>
public sealed class DocumentPreparer(IOptions<ReadingOptions> options) : IDocumentPreparer
{
    private const int JpegQuality = 85;
    private const string Jpeg = "image/jpeg";

    public InvoiceDocument Prepare(ReadOnlyMemory<byte> content, string mediaType)
    {
        if (!mediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
        {
            return InvoiceDocument.AsIs(content, mediaType);
        }

        using var stream = new MemoryStream(content.ToArray(), writable: false);
        using var codec = SKCodec.Create(stream);
        if (codec is null)
        {
            // Not an image Skia can open; the readers will say so.
            return InvoiceDocument.AsIs(content, mediaType);
        }

        using var decoded = SKBitmap.Decode(codec);
        if (decoded is null)
        {
            return InvoiceDocument.AsIs(content, mediaType);
        }

        using var upright = Images.Upright(decoded, codec.EncodedOrigin);
        using var reduced = Images.Reduce(upright, options.Value.MaxImageSide);
        using var image = SKImage.FromBitmap(reduced);
        using var encoded = image.Encode(SKEncodedImageFormat.Jpeg, JpegQuality);
        return new InvoiceDocument(content, mediaType, encoded.ToArray(), Jpeg);
    }
}
