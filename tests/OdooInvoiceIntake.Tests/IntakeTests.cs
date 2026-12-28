using OdooInvoiceIntake.Core.Processing;
using OdooInvoiceIntake.Tests.Support;

namespace OdooInvoiceIntake.Tests;

public sealed class IntakeTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task An_upload_is_stored_recorded_and_queued()
    {
        var rig = new ProcessingRig();

        var result = await rig.Intake().AcceptAsync("pasta/Fatura Março.pdf", ProcessingRig.PdfBytes, "ana", null, Token);

        Assert.Equal(InvoiceStatus.Queued, result.Status);
        var record = rig[result.Id];
        Assert.Equal("Fatura Março.pdf", record.FileName);
        Assert.Equal(FileTypes.Pdf, record.MediaType);
        Assert.Equal("ana", record.UploadedBy);
        Assert.Equal(ProcessingRig.Start, record.UploadedAt);
        Assert.Equal(ProcessingRig.PdfBytes, rig.Files.Files[record.BlobName]);
        Assert.Equal([(result.Id, TimeSpan.Zero)], rig.Scheduler.Scheduled);
        Assert.Equal(result.Id, rig.Keys.Owners[DuplicateKeyNames.File(record.Sha256)]);
    }

    [Fact]
    public async Task The_same_file_again_is_recorded_as_a_duplicate_and_not_stored()
    {
        var rig = new ProcessingRig();
        var first = await rig.Intake().AcceptAsync("a.pdf", ProcessingRig.PdfBytes, null, null, Token);

        var second = await rig.Intake().AcceptAsync("b.pdf", ProcessingRig.PdfBytes, null, null, Token);

        Assert.Equal(InvoiceStatus.Duplicate, second.Status);
        Assert.Equal(first.Id, second.DuplicateOf);
        Assert.Equal(InvoiceStatus.Duplicate, rig[second.Id].Status);
        Assert.Single(rig.Files.Files);
        Assert.Single(rig.Scheduler.Scheduled);
    }

    [Fact]
    public async Task The_same_file_after_the_first_was_discarded_is_processed()
    {
        var rig = new ProcessingRig();
        var first = await rig.Intake().AcceptAsync("a.pdf", ProcessingRig.PdfBytes, null, null, Token);
        rig.Store.Change(first.Id, r => r.MoveTo(InvoiceStatus.Discarded, ProcessingRig.Start));

        var second = await rig.Intake().AcceptAsync("a.pdf", ProcessingRig.PdfBytes, null, null, Token);

        Assert.Equal(InvoiceStatus.Queued, second.Status);
        Assert.Equal(second.Id, rig.Keys.Owners[DuplicateKeyNames.File(rig[second.Id].Sha256)]);
    }

    [Theory]
    [InlineData(new byte[0], UploadRejection.Empty)]
    [InlineData(new byte[] { 0x50, 0x4B, 0x03, 0x04, 0, 0 }, UploadRejection.UnsupportedType)]
    public async Task Bad_files_are_refused_before_anything_is_stored(byte[] content, UploadRejection rejection)
    {
        var rig = new ProcessingRig();

        var error = await Assert.ThrowsAsync<UploadRejectedException>(() => rig.Intake().AcceptAsync("x", content, null, null, Token));

        Assert.Equal(rejection, error.Rejection);
        Assert.Empty(rig.Store.All);
        Assert.Empty(rig.Keys.Owners);
    }

    [Fact]
    public async Task A_file_over_the_limit_is_refused()
    {
        var rig = new ProcessingRig();
        var intake = rig.Intake();
        var big = new byte[intake.MaxBytes + 1];
        ProcessingRig.PdfBytes.CopyTo(big, 0);

        var error = await Assert.ThrowsAsync<UploadRejectedException>(() => intake.AcceptAsync("x.pdf", big, null, null, Token));

        Assert.Equal(UploadRejection.TooLarge, error.Rejection);
    }

    [Fact]
    public async Task When_the_queue_fails_the_upload_is_undone_so_it_can_be_sent_again()
    {
        var rig = new ProcessingRig();
        rig.Scheduler.Failure = new InvalidOperationException("queue down");

        await Assert.ThrowsAsync<InvalidOperationException>(() => rig.Intake().AcceptAsync("a.pdf", ProcessingRig.PdfBytes, null, null, Token));

        Assert.Empty(rig.Store.All);
        Assert.Empty(rig.Files.Files);
        Assert.Empty(rig.Keys.Owners);
    }

    [Theory]
    [InlineData(new byte[] { 0x25, 0x50, 0x44, 0x46, 0x2D, 0x31 }, FileTypes.Pdf)]
    [InlineData(new byte[] { 0xFF, 0xD8, 0xFF, 0xE1 }, FileTypes.Jpeg)]
    [InlineData(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0 }, FileTypes.Png)]
    [InlineData(new byte[] { 0x52, 0x49, 0x46, 0x46, 1, 2, 3, 4, 0x57, 0x45, 0x42, 0x50, 0x56 }, FileTypes.WebP)]
    [InlineData(new byte[] { 0x25, 0x50, 0x44 }, null)]
    [InlineData(new byte[] { 0x47, 0x49, 0x46, 0x38 }, null)]
    public void File_types_are_recognized_by_their_first_bytes(byte[] content, string? expected) =>
        Assert.Equal(expected, FileTypes.Detect(content));

    [Theory]
    [InlineData("C:\\Users\\x\\fatura.PDF", FileTypes.Pdf, "fatura.PDF")]
    [InlineData("../../etc/passwd", FileTypes.Pdf, "passwd.pdf")]
    [InlineData("foto", FileTypes.Jpeg, "foto.jpg")]
    [InlineData("", FileTypes.Png, "document.png")]
    [InlineData(null, FileTypes.WebP, "document.webp")]
    [InlineData("a\u0000b.pdf", FileTypes.Pdf, "ab.pdf")]
    public void File_names_lose_folders_and_control_characters(string? name, string mediaType, string expected) =>
        Assert.Equal(expected, FileTypes.SafeName(name, mediaType));

    [Fact]
    public void Duplicate_keys_become_storage_safe_ids()
    {
        var id = DuplicateKeyNames.StorageId("doc:501234560|FT A/1");

        Assert.Matches("^[0-9a-f]{64}$", id);
        Assert.NotEqual(id, DuplicateKeyNames.StorageId("doc:501234560|FT A/2"));
    }
}
