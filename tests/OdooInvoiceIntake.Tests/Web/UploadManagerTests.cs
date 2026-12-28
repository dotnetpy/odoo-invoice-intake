using Bunit;
using OdooInvoiceIntake.Web.Services;

namespace OdooInvoiceIntake.Tests.Web;

public sealed class UploadManagerTests : IAsyncDisposable
{
    private static readonly byte[] Pdf = "%PDF-1.7 synthetic"u8.ToArray();
    private static readonly byte[] Heic = [0, 0, 0, 0x18, (byte)'f', (byte)'t', (byte)'y', (byte)'p', (byte)'h', (byte)'e', (byte)'i', (byte)'c', 0, 0, 0, 0];
    private static readonly byte[] Zip = [0x50, 0x4B, 0x03, 0x04, 0, 0, 0, 0];

    private readonly BunitContext _context = new();

    public UploadManagerTests() => _context.JSInterop.Mode = JSRuntimeMode.Loose;

    private UploadManager Manager() =>
        new(
            new LibraryScript(_context.JSInterop.JSRuntime),
            new ApiSettings(new Uri("http://localhost:7071/api/")),
            new ApiToken(new SiteAuthSettings(null, null, null), _context.Services));

    private static PickedFile File(string name, byte[] head, long? size = null) =>
        new("k1", name, size ?? head.Length, null, Convert.ToBase64String(head));

    [Fact]
    public async Task A_file_over_20_MB_is_refused_before_sending()
    {
        var item = new UploadItem(File("grande.pdf", Pdf, UploadManager.MaxBytes + 1), null);
        await Manager().CheckAsync(item);

        Assert.Equal(UploadState.Failed, item.State);
        Assert.False(item.CanRetry);
        Assert.Contains("20 MB", item.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_content_decides_the_type_not_the_extension()
    {
        var item = new UploadItem(File("fatura.pdf", Zip), null);
        await Manager().CheckAsync(item);
        Assert.Equal(UploadState.Failed, item.State);

        var real = new UploadItem(File("sem-extensao", Pdf), null);
        await Manager().CheckAsync(real);
        Assert.Equal(UploadState.Waiting, real.State);
    }

    [Fact]
    public async Task A_heic_photo_the_browser_cannot_convert_is_refused_with_an_explanation()
    {
        var item = new UploadItem(File("IMG_0001.HEIC", Heic), null);
        await Manager().CheckAsync(item);

        Assert.Equal(UploadState.Failed, item.State);
        Assert.Contains("HEIC", item.Error, StringComparison.Ordinal);
        Assert.Contains("JPEG", item.Error, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("foto.heic", false)]
    [InlineData("foto.jpg", true)]
    public void Heic_is_recognized_by_content_or_extension(string name, bool byContent)
    {
        Assert.True(UploadManager.IsHeic(byContent ? Heic : [], name));
        Assert.False(UploadManager.IsHeic(Pdf, "fatura.pdf"));
    }

    [Fact]
    public void An_accepted_upload_is_done()
    {
        var item = new UploadItem(File("a.pdf", Pdf), null);
        UploadManager.Finish(item, 202, """{"id":"abc","status":"Queued"}""");

        Assert.Equal(UploadState.Done, item.State);
        Assert.Equal("abc", item.InvoiceId);
    }

    [Fact]
    public void A_duplicate_points_to_the_invoice_it_repeats()
    {
        var item = new UploadItem(File("a.pdf", Pdf), null);
        UploadManager.Finish(item, 200, """{"id":"new","status":"Duplicate","duplicateOf":"old"}""");

        Assert.Equal(UploadState.Duplicate, item.State);
        Assert.Equal("old", item.InvoiceId);
    }

    [Theory]
    [InlineData(0, null, true, "server")]
    [InlineData(503, null, true, "Something went wrong")]
    [InlineData(415, """{"error":"unsupported_type"}""", false, "PDF, JPEG, PNG or WebP")]
    [InlineData(413, """{"error":"too_large"}""", false, "20 MB")]
    public void Failures_say_why_and_only_network_or_server_ones_can_be_retried(int status, string? body, bool retry, string text)
    {
        var item = new UploadItem(File("a.pdf", Pdf), null);
        UploadManager.Finish(item, status, body);

        Assert.Equal(UploadState.Failed, item.State);
        Assert.Equal(retry, item.CanRetry);
        Assert.Contains(text, item.Error, StringComparison.Ordinal);
    }

    public ValueTask DisposeAsync() => _context.DisposeAsync();
}
