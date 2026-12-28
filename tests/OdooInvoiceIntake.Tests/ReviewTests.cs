using OdooInvoiceIntake.Core.Extraction;
using OdooInvoiceIntake.Core.Library;
using OdooInvoiceIntake.Core.Processing;
using OdooInvoiceIntake.Core.Reading;
using OdooInvoiceIntake.Core.Validation;
using OdooInvoiceIntake.Tests.Support;
using static OdooInvoiceIntake.Tests.Support.Readings;

namespace OdooInvoiceIntake.Tests;

public sealed class ReviewTests
{
    private const ExtractionSource DocIntel = ExtractionSource.DocumentIntelligence;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    /// <summary>A PDF without QR whose total does not match its VAT lines: it goes to review.</summary>
    private static async Task<(ProcessingRig Rig, FakeReader Reader, string Id)> MismatchAsync()
    {
        var reader = new FakeReader(DocIntel, ReadOutcome.Read(Complete(DocIntel) with { Total = new(150.00m, DocIntel, 0.95) }));
        var rig = new ProcessingRig(qr: new FakeQrScanner(), readers: reader);
        var id = await rig.KnownSupplierInvoiceAsync();
        await rig.ProcessAsync(id);
        Assert.Equal(InvoiceStatus.NeedsReview, rig[id].Status);
        Assert.Contains(rig[id].Issues, i => i.Reason == ReviewReason.TotalsMismatch);
        return (rig, reader, id);
    }

    private static CorrectionRequest Edit(InvoiceField field, string value, bool submit = false) =>
        new([new FieldEdit(field, value)], Submit: submit);

    [Fact]
    public async Task Checking_saves_nothing_and_says_what_is_still_wrong()
    {
        var (rig, _, id) = await MismatchAsync();
        var before = rig[id];

        var answer = await rig.ReviewService().CorrectAsync(id, new CorrectionRequest([]), "ana", Token);

        Assert.Equal(LibraryResult.Invalid, answer.Result);
        Assert.Contains(answer.Issues, i => i.Reason == ReviewReason.TotalsMismatch);
        Assert.Same(before, rig[id]);
    }

    [Fact]
    public async Task A_good_value_checks_clean_before_it_is_sent()
    {
        var (rig, _, id) = await MismatchAsync();

        var answer = await rig.ReviewService().CorrectAsync(id, Edit(InvoiceField.Total, "123,00"), "ana", Token);

        Assert.Equal(LibraryResult.Done, answer.Result);
        Assert.Empty(answer.Issues);
        Assert.Equal(new FieldValue(InvoiceField.Total, "123.00", ExtractionSource.Manual, 1), answer.Detail!.Fields.Single(f => f.Field == InvoiceField.Total));
        Assert.Equal(InvoiceStatus.NeedsReview, rig[id].Status);
        Assert.Empty(rig.Scheduler.Scheduled.Where(s => s.Id == id).Skip(1));
    }

    [Fact]
    public async Task Values_that_cannot_be_used_are_named_field_by_field()
    {
        var (rig, _, id) = await MismatchAsync();
        var request = new CorrectionRequest(
        [
            new(InvoiceField.IssueDate, "31/02/2024"),
            new(InvoiceField.Total, "cento e vinte"),
            new(InvoiceField.Currency, "EURO"),
            new(InvoiceField.SupplierNif, "  "),
            new(InvoiceField.SupplyType, "both"),
        ],
        [new VatLineEdit("100", "23", "230")],
        Submit: true);

        var answer = await rig.ReviewService().CorrectAsync(id, request, "ana", Token);

        Assert.Equal(LibraryResult.Invalid, answer.Result);
        Assert.Equal(
            [
                new FieldError(InvoiceField.IssueDate, "invalid_date"),
                new FieldError(InvoiceField.Total, "invalid_amount"),
                new FieldError(InvoiceField.Currency, "invalid_currency"),
                new FieldError(InvoiceField.SupplierNif, "required"),
                new FieldError(InvoiceField.SupplyType, "invalid_choice"),
                new FieldError(InvoiceField.VatLines, "invalid_rate"),
            ],
            answer.FieldErrors);
        Assert.Equal(InvoiceStatus.NeedsReview, rig[id].Status);
    }

    [Fact]
    public async Task Sending_a_correction_records_who_and_when_and_the_draft_follows_the_usual_checks()
    {
        var (rig, reader, id) = await MismatchAsync();
        rig.Time.Advance(TimeSpan.FromMinutes(5));

        var answer = await rig.ReviewService().CorrectAsync(id, Edit(InvoiceField.Total, "123.00", submit: true), "ana", Token);

        Assert.Equal(LibraryResult.Done, answer.Result);
        var queued = rig[id];
        Assert.Equal(InvoiceStatus.Queued, queued.Status);
        Assert.Equal([new FieldCorrection(InvoiceField.Total, "150.00", "123.00", "ana", rig.Time.GetUtcNow())], queued.Corrections);
        Assert.Empty(queued.Issues);
        Assert.Contains((id, TimeSpan.Zero), rig.Scheduler.Scheduled);

        await rig.ProcessAsync(id);

        var posted = rig[id];
        Assert.Equal(InvoiceStatus.Posted, posted.Status);
        Assert.Equal(ExtractionSource.Manual, posted.ResolvedBy);
        Assert.Equal(123.00m, posted.Data!.Total!.Value);
        Assert.Contains("Corrected by hand: Total.", rig.Odoo.Created.Single().Note, StringComparison.Ordinal);

        // The reading is reused: the service is not paid for twice.
        Assert.Equal(1, reader.Calls);
        Assert.Single(posted.Calls);
    }

    [Fact]
    public async Task A_correction_that_still_breaks_a_rule_is_not_sent()
    {
        var (rig, _, id) = await MismatchAsync();

        var answer = await rig.ReviewService().CorrectAsync(id, Edit(InvoiceField.Total, "140", submit: true), "ana", Token);

        Assert.Equal(LibraryResult.Invalid, answer.Result);
        Assert.Contains(answer.Issues, i => i.Reason == ReviewReason.TotalsMismatch);
        Assert.Equal(InvoiceStatus.NeedsReview, rig[id].Status);
        Assert.Empty(rig[id].Corrections);
    }

    [Fact]
    public async Task Typing_the_value_already_there_is_not_a_correction()
    {
        var (rig, _, id) = await MismatchAsync();

        await rig.ReviewService().CorrectAsync(
            id,
            new CorrectionRequest([new(InvoiceField.Total, "123"), new(InvoiceField.SupplierName, "Fornecedor Exemplo")], Submit: true),
            "ana",
            Token);

        Assert.Equal([InvoiceField.Total], rig[id].Corrections.Select(c => c.Field));
        Assert.Equal([InvoiceField.Total], ManualValues.Fields(rig[id].Manual));
    }

    [Fact]
    public async Task Corrected_vat_lines_replace_the_read_ones()
    {
        var (rig, _, id) = await MismatchAsync();
        var request = new CorrectionRequest(
            [new(InvoiceField.TotalVat, "28,05")],
            [new VatLineEdit("100,00", "23,00", "23"), new VatLineEdit("21,95", "5,05", null)],
            Submit: true);

        var answer = await rig.ReviewService().CorrectAsync(id, request, "ana", Token);

        Assert.Equal(LibraryResult.Done, answer.Result);
        Assert.Equal([new VatLine(100.00m, 23.00m, 23m), new VatLine(21.95m, 5.05m)], rig[id].Data!.Lines);
        Assert.Equal([InvoiceField.VatLines, InvoiceField.TotalVat], rig[id].Corrections.Select(c => c.Field));
    }

    [Fact]
    public async Task Only_invoices_in_review_or_duplicates_can_be_corrected()
    {
        var rig = new ProcessingRig();
        var id = await rig.KnownSupplierInvoiceAsync();
        await rig.ProcessAsync(id);

        var answer = await rig.ReviewService().CorrectAsync(id, Edit(InvoiceField.Total, "1", submit: true), "ana", Token);

        Assert.Equal(LibraryResult.NotAllowed, answer.Result);
        Assert.Equal(LibraryResult.NotFound, (await rig.ReviewService().CorrectAsync("missing", Edit(InvoiceField.Total, "1"), null, Token)).Result);
    }

    [Fact]
    public async Task A_duplicate_refused_at_upload_has_no_file_and_cannot_be_corrected()
    {
        var rig = new ProcessingRig();
        await rig.KnownSupplierInvoiceAsync();
        var copy = await rig.UploadAsync(name: "copia.pdf");
        Assert.Equal(InvoiceStatus.Duplicate, rig[copy].Status);
        Assert.Empty(rig[copy].BlobName);

        var answer = await rig.ReviewService().CorrectAsync(copy, Edit(InvoiceField.Total, "1", submit: true), "ana", Token);

        Assert.Equal(LibraryResult.NotAllowed, answer.Result);
        Assert.False(answer.Detail!.CanCorrect);
        Assert.Equal(InvoiceStatus.Duplicate, rig[copy].Status);
    }

    [Fact]
    public async Task A_conflict_on_a_corrected_field_ends_with_the_correction()
    {
        var (rig, _, id) = await MismatchAsync();
        var stored = await rig.Store.GetAsync(id, Token);
        await rig.Store.TryReplaceAsync(stored!, stored!.Value with
        {
            Conflicts = [InvoiceField.Total],
            Issues = [new(ReviewReason.ConflictingValues, "Total")],
        }, Token);

        var preview = await rig.ReviewService().CorrectAsync(id, new CorrectionRequest([]), "ana", Token);
        var answer = await rig.ReviewService().CorrectAsync(id, Edit(InvoiceField.Total, "123,00", submit: true), "ana", Token);

        Assert.Contains(preview.Issues, i => i.Reason == ReviewReason.ConflictingValues);
        Assert.Equal(LibraryResult.Done, answer.Result);
        Assert.Empty(rig[id].Conflicts);
    }

    [Theory]
    [InlineData("123", "123")]
    [InlineData("123,4", "123.4")]
    [InlineData("1.234,56", "1234.56")]
    [InlineData("1234.56", "1234.56")]
    [InlineData("€ 10,00", "10.00")]
    [InlineData("10,005", "10.00")]
    [InlineData("-1", null)]
    [InlineData("1,2,3", null)]
    [InlineData("abc", null)]
    public void Amounts_take_a_comma_or_a_point(string text, string? expected) =>
        Assert.Equal(expected is null ? null : decimal.Parse(expected, System.Globalization.CultureInfo.InvariantCulture), CorrectionParser.Amount(text));
}
