using Microsoft.Extensions.Time.Testing;
using OdooInvoiceIntake.Core.Extraction;
using OdooInvoiceIntake.Core.Reading;
using OdooInvoiceIntake.Tests.Support;
using static OdooInvoiceIntake.Tests.Support.Readings;

namespace OdooInvoiceIntake.Tests;

public sealed class ReadingCascadeTests
{
    private const ExtractionSource Qr = ExtractionSource.Qr;
    private const ExtractionSource DocIntel = ExtractionSource.DocumentIntelligence;
    private const ExtractionSource Gemini = ExtractionSource.Gemini;
    private const ExtractionSource Groq = ExtractionSource.Groq;

    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2024, 6, 30, 10, 0, 0, TimeSpan.Zero));

    private ReadingCascade Cascade(IQrScanner qr, params IInvoiceReader[] readers) => Cascade(qr, new ServiceGate(_time), readers);

    private ReadingCascade Cascade(IQrScanner qr, ServiceGate gate, params IInvoiceReader[] readers) =>
        new(qr, readers, gate, _time, new CascadeSettings());

    private static Task<CascadeOutcome> Read(
        ReadingCascade cascade,
        InvoiceDocument document,
        IReadOnlyList<LayerReading>? previous = null,
        InvoiceData? manual = null) =>
        cascade.ReadAsync(document, Validate, previous, manual, TestContext.Current.CancellationToken);

    private static ReadOutcome Ok(ExtractionSource source) => ReadOutcome.Read(Complete(source));

    private static ReadOutcome Fail(ReadFailure failure, double? retryAfterSeconds = null) =>
        ReadOutcome.Failed(failure, "test", retryAfterSeconds is { } s ? TimeSpan.FromSeconds(s) : null);

    // ---------------------------------------------------------------- QR

    [Fact]
    public async Task A_complete_qr_code_needs_no_other_layer_for_a_pdf()
    {
        var docIntel = new FakeReader(DocIntel);
        var gemini = new FakeReader(Gemini);

        var outcome = await Read(Cascade(new FakeQrScanner(QrPayload), docIntel, gemini), Pdf);

        Assert.Equal([Qr], outcome.LayersUsed);
        Assert.Equal((0, 0), (docIntel.Calls, gemini.Calls));
        Assert.False(outcome.IsDeferred);
        Assert.Equal(123.00m, outcome.Merge.Data.Total?.Value);
    }

    [Fact]
    public async Task A_complete_qr_code_needs_no_other_layer_for_a_photo()
    {
        var gemini = new FakeReader(Gemini);

        var outcome = await Read(Cascade(new FakeQrScanner(QrPayload), gemini), Photo);

        Assert.Equal([Qr], outcome.LayersUsed);
        Assert.Equal(0, gemini.Calls);
    }

    [Fact]
    public async Task A_qr_code_that_is_not_from_the_tax_authority_is_ignored()
    {
        var docIntel = new FakeReader(DocIntel, Ok(DocIntel));

        var outcome = await Read(Cascade(new FakeQrScanner("https://example.com/menu", QrPayload), docIntel), Pdf);

        Assert.Equal([Qr], outcome.LayersUsed);
        Assert.Equal(0, docIntel.Calls);
    }

    [Fact]
    public async Task A_qr_code_whose_totals_fail_validation_sends_the_amounts_to_the_next_layer()
    {
        var wrongTotal = QrPayload.Replace("O:123.00", "O:150.00", StringComparison.Ordinal);
        var docIntel = new FakeReader(DocIntel, ReadOutcome.Read(InvoiceData.Empty));
        var gemini = new FakeReader(Gemini, ReadOutcome.Read(InvoiceData.Empty));

        await Read(Cascade(new FakeQrScanner(wrongTotal), docIntel, gemini), Pdf);

        var request = Assert.Single(docIntel.Requests);
        Assert.Contains(InvoiceField.Total, request.Pending);
        Assert.Contains(InvoiceField.VatLines, request.Pending);
        Assert.DoesNotContain(InvoiceField.IssueDate, request.Pending);
        Assert.Equal(150.00m, request.Known.Total?.Value);
    }

    // ---------------------------------------------------------------- PDF

    [Fact]
    public async Task A_pdf_without_qr_goes_to_document_intelligence_and_stops_when_complete()
    {
        var docIntel = new FakeReader(DocIntel, Ok(DocIntel));
        var gemini = new FakeReader(Gemini);

        var outcome = await Read(Cascade(new FakeQrScanner(), docIntel, gemini), Pdf);

        Assert.Equal([DocIntel], outcome.LayersUsed);
        Assert.Equal(0, gemini.Calls);
    }

    [Fact]
    public async Task Gemini_gets_only_what_document_intelligence_left_pending_or_doubtful()
    {
        var partial = Complete(DocIntel) with
        {
            SupplierName = new("Fornecedor", DocIntel, 0.4),
            Total = null,
        };
        var docIntel = new FakeReader(DocIntel, ReadOutcome.Read(partial));
        var gemini = new FakeReader(Gemini, ReadOutcome.Read(new InvoiceData
        {
            SupplierName = new("Fornecedor Exemplo", Gemini, 0.85),
            Total = new(123.00m, Gemini, 0.85),
        }));

        var outcome = await Read(Cascade(new FakeQrScanner(), docIntel, gemini), Pdf);

        Assert.Equal([InvoiceField.SupplierName, InvoiceField.Total], Assert.Single(gemini.Requests).Pending);
        Assert.Equal([DocIntel, Gemini], outcome.LayersUsed);
        Assert.Empty(Validate(outcome.Merge.Data));
    }

    [Theory]
    [InlineData(ReadFailure.QuotaExhausted)]
    [InlineData(ReadFailure.Rejected)]
    [InlineData(ReadFailure.NotConfigured)]
    public async Task Gemini_reads_the_pdf_when_document_intelligence_cannot(ReadFailure failure)
    {
        var docIntel = new FakeReader(DocIntel, Fail(failure));
        var gemini = new FakeReader(Gemini, Ok(Gemini));

        var outcome = await Read(Cascade(new FakeQrScanner(), docIntel, gemini), Pdf);

        Assert.Equal([Gemini], outcome.LayersUsed);
        Assert.False(outcome.IsDeferred);
    }

    [Theory]
    [InlineData(ReadFailure.RateLimited)]
    [InlineData(ReadFailure.Unavailable)]
    public async Task A_pdf_waits_when_document_intelligence_is_limited_or_down(ReadFailure failure)
    {
        var docIntel = new FakeReader(DocIntel, Fail(failure, 30));
        var gemini = new FakeReader(Gemini, Ok(Gemini));

        var outcome = await Read(Cascade(new FakeQrScanner(), docIntel, gemini), Pdf);

        Assert.Equal(new Deferral(DocIntel, failure, _time.GetUtcNow().AddSeconds(30)), outcome.Deferral);
        Assert.Equal(0, gemini.Calls);
    }

    [Theory]
    [InlineData(ReadFailure.RateLimited)]
    [InlineData(ReadFailure.QuotaExhausted)]
    [InlineData(ReadFailure.Unavailable)]
    public async Task A_pdf_waits_when_gemini_is_limited_or_down(ReadFailure failure)
    {
        var docIntel = new FakeReader(DocIntel, Fail(ReadFailure.QuotaExhausted));
        var gemini = new FakeReader(Gemini, Fail(failure));

        var outcome = await Read(Cascade(new FakeQrScanner(), docIntel, gemini), Pdf);

        Assert.Equal(Gemini, outcome.Deferral?.Source);
        Assert.Equal(failure, outcome.Deferral?.Reason);
    }

    [Fact]
    public async Task A_pdf_that_gemini_rejects_goes_on_with_what_was_read()
    {
        var docIntel = new FakeReader(DocIntel, ReadOutcome.Read(Complete(DocIntel) with { Total = null }));
        var gemini = new FakeReader(Gemini, Fail(ReadFailure.Rejected));

        var outcome = await Read(Cascade(new FakeQrScanner(), docIntel, gemini), Pdf);

        Assert.False(outcome.IsDeferred);
        Assert.Equal([DocIntel], outcome.LayersUsed);
        Assert.Contains(Validate(outcome.Merge.Data), i => i.Reason == Core.Validation.ReviewReason.MissingTotal);
    }

    [Fact]
    public async Task Trusted_values_in_conflict_are_reported_and_sent_to_the_next_layer()
    {
        var wrongTotal = QrPayload.Replace("O:123.00", "O:150.00", StringComparison.Ordinal);
        var docIntel = new FakeReader(DocIntel, ReadOutcome.Read(Complete(DocIntel)));
        var gemini = new FakeReader(Gemini, ReadOutcome.Read(InvoiceData.Empty));

        var outcome = await Read(Cascade(new FakeQrScanner(wrongTotal), docIntel, gemini), Pdf);

        Assert.Contains(InvoiceField.Total, outcome.Merge.Conflicts);
        Assert.Contains(InvoiceField.Total, Assert.Single(gemini.Requests).Pending);
    }

    // ---------------------------------------------------------------- photos

    [Fact]
    public async Task A_photo_without_qr_goes_to_gemini_only()
    {
        var gemini = new FakeReader(Gemini, Ok(Gemini));
        var groq = new FakeReader(Groq, Ok(Groq));
        var docIntel = new FakeReader(DocIntel, Ok(DocIntel));

        var outcome = await Read(Cascade(new FakeQrScanner(), docIntel, gemini, groq), Photo);

        Assert.Equal([Gemini], outcome.LayersUsed);
        Assert.Equal((0, 0), (groq.Calls, docIntel.Calls));
    }

    [Fact]
    public async Task An_incomplete_gemini_reading_of_a_photo_does_not_call_the_reserves()
    {
        var gemini = new FakeReader(Gemini, ReadOutcome.Read(Complete(Gemini) with { SupplierNif = null }));
        var groq = new FakeReader(Groq, Ok(Groq));

        var outcome = await Read(Cascade(new FakeQrScanner(), gemini, groq), Photo);

        Assert.Equal(0, groq.Calls);
        Assert.Contains(Validate(outcome.Merge.Data), i => i.Reason == Core.Validation.ReviewReason.MissingSupplier);
    }

    [Theory]
    [InlineData(ReadFailure.QuotaExhausted)]
    [InlineData(ReadFailure.RateLimited)]
    [InlineData(ReadFailure.Unavailable)]
    [InlineData(ReadFailure.Rejected)]
    [InlineData(ReadFailure.NotConfigured)]
    public async Task Groq_reads_the_photo_when_gemini_fails(ReadFailure failure)
    {
        var gemini = new FakeReader(Gemini, Fail(failure));
        var groq = new FakeReader(Groq, Ok(Groq));
        var docIntel = new FakeReader(DocIntel, Ok(DocIntel));

        var outcome = await Read(Cascade(new FakeQrScanner(), docIntel, gemini, groq), Photo);

        Assert.Equal([Groq], outcome.LayersUsed);
        Assert.Equal(0, docIntel.Calls);
        Assert.False(outcome.IsDeferred);
    }

    [Fact]
    public async Task Document_intelligence_reads_the_photo_when_gemini_and_groq_fail()
    {
        var gemini = new FakeReader(Gemini, Fail(ReadFailure.QuotaExhausted));
        var groq = new FakeReader(Groq, Fail(ReadFailure.QuotaExhausted));
        var docIntel = new FakeReader(DocIntel, Ok(DocIntel));

        var outcome = await Read(Cascade(new FakeQrScanner(), docIntel, gemini, groq), Photo);

        Assert.Equal([DocIntel], outcome.LayersUsed);
        Assert.False(outcome.IsDeferred);
    }

    [Fact]
    public async Task Document_intelligence_is_the_reserve_when_groq_is_not_configured()
    {
        var gemini = new FakeReader(Gemini, Fail(ReadFailure.Unavailable));
        var docIntel = new FakeReader(DocIntel, Ok(DocIntel));

        var outcome = await Read(Cascade(new FakeQrScanner(), docIntel, gemini), Photo);

        Assert.Equal([DocIntel], outcome.LayersUsed);
        Assert.Contains(outcome.Attempts, a => a is { Source: Groq, Failure: ReadFailure.NotConfigured });
    }

    public static TheoryData<InvoiceData> Inconclusive => new()
    {
        Complete(Groq) with { SupplierNif = null }, // no supplier NIF
        Complete(Groq) with { Total = new(150.00m, Groq, 0.95) }, // fails validation
        Complete(Groq, confidence: 0.5), // doubtful
    };

    [Theory]
    [MemberData(nameof(Inconclusive))]
    public async Task A_reserve_counts_only_when_complete_valid_and_with_the_supplier_nif(InvoiceData reading)
    {
        var gemini = new FakeReader(Gemini, Fail(ReadFailure.QuotaExhausted, 3600));
        var groq = new FakeReader(Groq, ReadOutcome.Read(reading));
        var docIntel = new FakeReader(DocIntel, ReadOutcome.Read(reading with { }));

        var outcome = await Read(Cascade(new FakeQrScanner(), docIntel, gemini, groq), Photo);

        Assert.Empty(outcome.LayersUsed);
        Assert.Empty(outcome.Readings);
        Assert.Equal(
            [AttemptResult.Failed, AttemptResult.NotConclusive, AttemptResult.NotConclusive],
            outcome.Attempts.Select(a => a.Result));
        Assert.Equal(new Deferral(Gemini, ReadFailure.QuotaExhausted, _time.GetUtcNow().AddHours(1)), outcome.Deferral);
    }

    [Fact]
    public async Task A_photo_that_gemini_rejects_and_no_reserve_reads_goes_to_review_without_waiting()
    {
        var gemini = new FakeReader(Gemini, Fail(ReadFailure.Rejected));
        var groq = new FakeReader(Groq, Fail(ReadFailure.Rejected));
        var docIntel = new FakeReader(DocIntel, Fail(ReadFailure.Rejected));

        var outcome = await Read(Cascade(new FakeQrScanner(), docIntel, gemini, groq), Photo);

        Assert.False(outcome.IsDeferred);
        Assert.True(outcome.Merge.Data.IsEmpty);
    }

    [Fact]
    public async Task A_reserve_gets_the_fields_gemini_was_asked_for()
    {
        var gemini = new FakeReader(Gemini, Fail(ReadFailure.Unavailable));
        var groq = new FakeReader(Groq, Ok(Groq));

        await Read(Cascade(new FakeQrScanner(), gemini, groq), Photo);

        Assert.Equal(gemini.Requests[0].Pending, groq.Requests[0].Pending);
    }

    // ---------------------------------------------------------------- limits and retries

    [Fact]
    public async Task A_service_out_of_quota_is_not_called_again_until_it_resets()
    {
        var gate = new ServiceGate(_time);
        var gemini = new FakeReader(Gemini, Fail(ReadFailure.QuotaExhausted, 3600), Ok(Gemini));
        var groq = new FakeReader(Groq, Ok(Groq), Ok(Groq));
        var cascade = Cascade(new FakeQrScanner(), gate, gemini, groq);

        await Read(cascade, Photo);
        var second = await Read(cascade, Photo);

        Assert.Equal(1, gemini.Calls);
        Assert.Contains(second.Attempts, a => a is { Source: Gemini, Result: AttemptResult.Skipped, Failure: ReadFailure.QuotaExhausted });
        Assert.Equal([Groq], second.LayersUsed);

        _time.Advance(TimeSpan.FromHours(1) + TimeSpan.FromSeconds(1));
        var third = await Read(cascade, Photo);
        Assert.Equal(2, gemini.Calls);
        Assert.Equal([Gemini], third.LayersUsed);
    }

    [Fact]
    public async Task A_rate_limit_without_a_wait_uses_the_default_wait()
    {
        var docIntel = new FakeReader(DocIntel, Fail(ReadFailure.RateLimited));

        var outcome = await Read(Cascade(new FakeQrScanner(), docIntel), Pdf);

        Assert.Equal(_time.GetUtcNow().AddMinutes(1), outcome.Deferral?.RetryAt);
    }

    [Fact]
    public async Task A_retry_reuses_readings_and_does_not_pay_twice()
    {
        var docIntel = new FakeReader(DocIntel, ReadOutcome.Read(Complete(DocIntel) with { Total = null }));
        var gemini = new FakeReader(Gemini, Fail(ReadFailure.RateLimited), ReadOutcome.Read(new InvoiceData { Total = new(123.00m, Gemini, 0.85) }));
        var cascade = Cascade(new FakeQrScanner(), docIntel, gemini);

        var first = await Read(cascade, Pdf);
        Assert.True(first.IsDeferred);

        _time.Advance(TimeSpan.FromMinutes(2));
        var second = await Read(cascade, Pdf, first.Readings);

        Assert.Equal(1, docIntel.Calls);
        Assert.Equal(2, gemini.Calls);
        Assert.Equal([DocIntel, Gemini], second.LayersUsed);
        Assert.Contains(second.Attempts, a => a is { Source: DocIntel, Result: AttemptResult.Reused });
        Assert.Empty(Validate(second.Merge.Data));
    }

    // ---------------------------------------------------------------- manual corrections

    [Fact]
    public async Task A_corrected_field_is_not_asked_of_another_layer()
    {
        var docIntel = new FakeReader(DocIntel, ReadOutcome.Read(Complete(DocIntel) with { Total = null }));
        var gemini = new FakeReader(Gemini, Ok(Gemini));
        var manual = new InvoiceData { Total = new(123.00m, ExtractionSource.Manual, 1) };

        var outcome = await Read(Cascade(new FakeQrScanner(), docIntel, gemini), Pdf, manual: manual);

        Assert.Equal(0, gemini.Calls);
        Assert.Equal(new Extracted<decimal>(123.00m, ExtractionSource.Manual, 1), outcome.Merge.Data.Total);
        Assert.Empty(Validate(outcome.Merge.Data));
    }

    [Fact]
    public async Task A_corrected_value_wins_and_ends_the_conflict_on_its_field()
    {
        var docIntel = new FakeReader(DocIntel, ReadOutcome.Read(Complete(DocIntel)));
        var gemini = new FakeReader(Gemini, ReadOutcome.Read(Complete(Gemini) with { Total = new(124.00m, Gemini, 0.95) }));
        var previous = new List<LayerReading>
        {
            new(DocIntel, Complete(DocIntel)),
            new(Gemini, Complete(Gemini) with { Total = new(124.00m, Gemini, 0.95) }),
        };
        var manual = new InvoiceData { Total = new(124.00m, ExtractionSource.Manual, 1) };

        var outcome = await Read(Cascade(new FakeQrScanner(), docIntel, gemini), Pdf, previous, manual);

        Assert.Equal((0, 0), (docIntel.Calls, gemini.Calls));
        Assert.Empty(outcome.Merge.Conflicts);
        Assert.Equal(124.00m, outcome.Merge.Data.Total?.Value);
    }

    [Fact]
    public async Task Readers_are_asked_for_every_field_when_nothing_was_read() =>
        Assert.Equal(
            Enum.GetValues<InvoiceField>(),
            await ReadAndCaptureFirstRequest());

    private async Task<InvoiceField[]> ReadAndCaptureFirstRequest()
    {
        var docIntel = new FakeReader(DocIntel, Ok(DocIntel));
        await Read(Cascade(new FakeQrScanner(), docIntel), Pdf);
        return [.. docIntel.Requests[0].Pending];
    }
}
