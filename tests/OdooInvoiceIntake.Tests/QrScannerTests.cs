using OdooInvoiceIntake.Core.Reading;
using OdooInvoiceIntake.Functions.Reading;
using OdooInvoiceIntake.Tests.Support;
using SkiaSharp;

namespace OdooInvoiceIntake.Tests;

public sealed class QrScannerTests
{
    private static readonly QrScanner Scanner = new();

    private static IReadOnlyList<string> Scan(byte[] content, string mediaType) =>
        Scanner.Scan(InvoiceDocument.AsIs(content, mediaType), TestContext.Current.CancellationToken);

    [Theory]
    [InlineData(0f)]
    [InlineData(90f)]
    [InlineData(180f)]
    public void Finds_the_qr_code_in_a_photo(float degrees) =>
        Assert.Equal([Readings.QrPayload], Scan(SyntheticFiles.PhotoWithQr(Readings.QrPayload, degrees: degrees), "image/jpeg"));

    [Fact]
    public void Finds_the_qr_code_in_a_png_and_in_a_large_photo()
    {
        Assert.Equal([Readings.QrPayload], Scan(SyntheticFiles.PhotoWithQr(Readings.QrPayload, format: SKEncodedImageFormat.Png), "image/png"));
        Assert.Equal([Readings.QrPayload], Scan(SyntheticFiles.PhotoWithQr(Readings.QrPayload, 3000, 4000), "image/jpeg"));
    }

    [Fact]
    public void Synthetic_qr_payloads_survive_the_round_trip() =>
        Generators.Invoices.Sample(
            invoice =>
            {
                var payload = invoice.QrPayload();
                Assert.Equal([payload], Scan(SyntheticFiles.PhotoWithQr(payload, format: SKEncodedImageFormat.Png), "image/png"));
            },
            iter: 20);

    [Fact]
    public void Finds_the_qr_code_in_a_pdf() =>
        Assert.Equal([Readings.QrPayload], Scan(SyntheticFiles.PdfWithQr(Readings.QrPayload), InvoiceDocument.PdfMediaType));

    [Fact]
    public void Scans_only_the_first_three_pages_of_a_pdf()
    {
        Assert.Equal([Readings.QrPayload], Scan(SyntheticFiles.PdfWithQr(Readings.QrPayload, pages: 4, qrPage: 2), InvoiceDocument.PdfMediaType));
        Assert.Empty(Scan(SyntheticFiles.PdfWithQr(Readings.QrPayload, pages: 4, qrPage: 3), InvoiceDocument.PdfMediaType));
    }

    [Fact]
    public void A_photo_without_a_qr_code_gives_nothing() =>
        Assert.Empty(Scan(SyntheticFiles.Encode(SyntheticFiles.HalfBlack(800, 600)), "image/jpeg"));

    [Theory]
    [InlineData("image/jpeg")]
    [InlineData(InvoiceDocument.PdfMediaType)]
    public void A_damaged_file_gives_nothing(string mediaType) =>
        Assert.Empty(Scan("not really a file"u8.ToArray(), mediaType));
}
