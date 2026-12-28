using Microsoft.Extensions.Options;
using OdooInvoiceIntake.Core.Reading;
using OdooInvoiceIntake.Functions.Reading;
using OdooInvoiceIntake.Tests.Support;
using SkiaSharp;

namespace OdooInvoiceIntake.Tests;

public sealed class DocumentPreparerTests
{
    private static readonly DocumentPreparer Preparer = new(Options.Create(new ReadingOptions { MaxImageSide = 2048 }));

    private static SKBitmap Decode(InvoiceDocument document) => SKBitmap.Decode(document.ForReading.ToArray());

    private static bool IsDark(SKBitmap bitmap, int x, int y) => bitmap.GetPixel(x, y).Red < 64;

    [Theory]
    [InlineData((ushort)6, 20, 40, true, false)] // rotate 90° clockwise: the black left side is now on top
    [InlineData((ushort)8, 20, 40, false, true)] // rotate 90° anticlockwise: the black left side is now at the bottom
    [InlineData((ushort)3, 40, 20, false, true)] // rotate 180°: black is now on the right
    [InlineData((ushort)1, 40, 20, true, false)] // already upright
    public void Photos_are_turned_upright(ushort orientation, int width, int height, bool firstHalfDark, bool secondHalfDark)
    {
        var jpeg = SyntheticFiles.WithExifOrientation(SyntheticFiles.Encode(SyntheticFiles.HalfBlack(40, 20)), orientation);

        var document = Preparer.Prepare(jpeg, "image/jpeg");

        using var upright = Decode(document);
        Assert.Equal((width, height), (upright.Width, upright.Height));
        var (first, second) = width > height ? ((5, 10), (35, 10)) : ((10, 5), (10, 35));
        Assert.Equal(firstHalfDark, IsDark(upright, first.Item1, first.Item2));
        Assert.Equal(secondHalfDark, IsDark(upright, second.Item1, second.Item2));
    }

    [Fact]
    public void Large_photos_are_reduced_and_sent_as_jpeg_while_the_original_is_kept()
    {
        var png = SyntheticFiles.Encode(SyntheticFiles.HalfBlack(4000, 1000), SKEncodedImageFormat.Png);

        var document = Preparer.Prepare(png, "image/png");

        using var reduced = Decode(document);
        Assert.Equal((2048, 512), (reduced.Width, reduced.Height));
        Assert.Equal("image/jpeg", document.ReadingMediaType);
        Assert.Equal("image/png", document.MediaType);
        Assert.Equal(png, document.Original.ToArray());
    }

    [Fact]
    public void Pdfs_and_unreadable_images_are_read_as_they_are()
    {
        var pdf = SyntheticFiles.PdfWithQr(Readings.QrPayload);
        var asIs = Preparer.Prepare(pdf, InvoiceDocument.PdfMediaType);
        Assert.Equal(pdf, asIs.ForReading.ToArray());

        var damaged = Preparer.Prepare("not an image"u8.ToArray(), "image/jpeg");
        Assert.Equal("image/jpeg", damaged.ReadingMediaType);
        Assert.Equal("not an image"u8.ToArray(), damaged.ForReading.ToArray());
    }
}
