using System.Collections.Immutable;
using OdooInvoiceIntake.Core.Extraction;
using OdooInvoiceIntake.Core.Library;
using OdooInvoiceIntake.Core.Processing;
using OdooInvoiceIntake.Core.Reading;
using OdooInvoiceIntake.Core.Tax;
using OdooInvoiceIntake.Core.Validation;
using OdooInvoiceIntake.Tests.Support;

namespace OdooInvoiceIntake.Tests;

public sealed class ProcessorTests
{
    private static readonly ProcessingSettings DryRun = new()
    {
        Live = false,
        Taxes = new TaxMap { Domestic = ImmutableDictionary<decimal, int>.Empty.Add(23m, 5) },
    };

    [Fact]
    public async Task A_complete_QR_posts_a_draft_with_the_original_attached()
    {
        var rig = new ProcessingRig();
        var id = await rig.KnownSupplierInvoiceAsync();

        Assert.Equal(ProcessResult.Settled, await rig.ProcessAsync(id));

        var record = rig[id];
        Assert.Equal(InvoiceStatus.Posted, record.Status);
        Assert.Equal(7001, record.OdooBillId);
        var bill = Assert.Single(rig.Odoo.Created);
        Assert.Equal(42, bill.PartnerId);
        Assert.Equal("FT A/1", bill.Reference);
        Assert.Equal(new DateOnly(2024, 6, 1), bill.InvoiceDate);
        var line = Assert.Single(bill.Lines);
        Assert.Equal(100.00m, line.Amount);
        Assert.Equal([5], line.TaxIds);
        Assert.Equal(ProcessingRig.PdfBytes, bill.Attachment.ToArray());
        Assert.Equal("fatura.pdf", bill.AttachmentName);
        Assert.Contains(BillNote.Marker(id), bill.Note, StringComparison.Ordinal);
        Assert.Contains("Read by: AT QR code.", bill.Note, StringComparison.Ordinal);
        Assert.Equal([ExtractionSource.Qr], record.Attempts.Select(a => a.Source));
        Assert.Equal(
            [InvoiceStatus.Queued, InvoiceStatus.Processing, InvoiceStatus.Posted],
            record.History.Select(h => h.Status));
    }

    [Fact]
    public async Task A_dry_run_prepares_the_draft_and_writes_nothing()
    {
        var rig = new ProcessingRig(DryRun);
        var id = await rig.KnownSupplierInvoiceAsync();

        await rig.ProcessAsync(id);

        var record = rig[id];
        RecordAssert.InReview(record, ReviewReason.DryRun);
        Assert.Equal(0, rig.Odoo.Writes);
        Assert.NotNull(record.Plan);
        Assert.Equal(42, record.Plan.PartnerId);
        Assert.Equal("FT A/1", record.Plan.Reference);
        Assert.Equal([5], Assert.Single(record.Plan.Lines).TaxIds);
    }

    [Fact]
    public async Task A_known_supplier_takes_its_name_from_Odoo_when_the_QR_code_has_none()
    {
        var rig = new ProcessingRig(DryRun);
        rig.Odoo.PartnerNames[42] = "Papelaria Exemplo, Lda";
        var id = await rig.KnownSupplierInvoiceAsync();

        await rig.ProcessAsync(id);

        var record = rig[id];
        Assert.Null(record.Data?.SupplierName);
        Assert.Equal("Papelaria Exemplo, Lda", record.Plan?.SupplierName);
        Assert.Equal("Papelaria Exemplo, Lda", InvoiceSummary.From(record).SupplierName);
    }

    [Fact]
    public async Task A_dry_run_plans_a_new_supplier_without_creating_it()
    {
        var rig = new ProcessingRig(DryRun, new FakeQrScanner(), new FakeReader(ExtractionSource.DocumentIntelligence, ReadOutcome.Read(Readings.Complete(ExtractionSource.DocumentIntelligence))));
        var id = await rig.UploadAsync();

        await rig.ProcessAsync(id);

        var plan = rig[id].Plan;
        Assert.NotNull(plan);
        Assert.Null(plan.PartnerId);
        Assert.Equal("501234560", plan.SupplierVatId);
        Assert.Equal("Fornecedor Exemplo", plan.SupplierName);
        Assert.Empty(rig.Odoo.CreatedPartners);
    }

    [Fact]
    public async Task A_new_supplier_is_created_with_its_name_and_valid_NIF()
    {
        var reader = new FakeReader(ExtractionSource.DocumentIntelligence, ReadOutcome.Read(Readings.Complete(ExtractionSource.DocumentIntelligence)));
        var rig = new ProcessingRig(qr: new FakeQrScanner(), readers: reader);
        var id = await rig.UploadAsync();

        await rig.ProcessAsync(id);

        var (vatId, name) = Assert.Single(rig.Odoo.CreatedPartners);
        Assert.Equal("501234560", vatId.Canonical);
        Assert.Equal("Fornecedor Exemplo", name);
        Assert.Equal(901, Assert.Single(rig.Odoo.Created).PartnerId);
        Assert.Equal(InvoiceStatus.Posted, rig[id].Status);
    }

    [Fact]
    public async Task A_new_supplier_without_a_name_goes_to_review()
    {
        // The QR code has the NIF but never the name.
        var rig = new ProcessingRig();
        var id = await rig.UploadAsync();

        await rig.ProcessAsync(id);

        RecordAssert.InReview(rig[id], ReviewReason.MissingSupplier);
        Assert.Equal(0, rig.Odoo.Writes);
    }

    [Fact]
    public async Task A_bill_with_the_same_supplier_and_number_in_Odoo_is_a_duplicate()
    {
        var rig = new ProcessingRig();
        rig.Odoo.ExistingBills.Add((42, "FT A/1"));
        var id = await rig.KnownSupplierInvoiceAsync();

        await rig.ProcessAsync(id);

        Assert.Equal(InvoiceStatus.Duplicate, rig[id].Status);
        Assert.Empty(rig.Odoo.Created);
    }

    [Fact]
    public async Task A_bill_created_before_a_lost_answer_is_not_created_again()
    {
        var rig = new ProcessingRig();
        var id = await rig.KnownSupplierInvoiceAsync();
        rig.Odoo.BillsByInvoice[id] = new ExistingBill(555, HasAttachment: true);

        await rig.ProcessAsync(id);

        Assert.Equal(InvoiceStatus.Posted, rig[id].Status);
        Assert.Equal(555, rig[id].OdooBillId);
        Assert.Empty(rig.Odoo.Created);
        Assert.Empty(rig.Odoo.Attached);
    }

    [Fact]
    public async Task A_bill_found_without_its_attachment_gets_it()
    {
        var rig = new ProcessingRig();
        var id = await rig.KnownSupplierInvoiceAsync();
        rig.Odoo.BillsByInvoice[id] = new ExistingBill(555, HasAttachment: false);

        await rig.ProcessAsync(id);

        Assert.Equal([555], rig.Odoo.Attached);
        Assert.Equal(InvoiceStatus.Posted, rig[id].Status);
    }

    [Fact]
    public async Task The_same_document_in_another_file_is_a_duplicate_of_the_posted_one()
    {
        var rig = new ProcessingRig();
        var first = await rig.KnownSupplierInvoiceAsync();
        await rig.ProcessAsync(first);
        var second = await rig.UploadAsync([.. ProcessingRig.PdfBytes, 0x20], "outra.pdf");

        await rig.ProcessAsync(second);

        Assert.Equal(InvoiceStatus.Duplicate, rig[second].Status);
        Assert.Equal(first, rig[second].DuplicateOf);
        Assert.Single(rig.Odoo.Created);
    }

    [Fact]
    public async Task A_resend_takes_the_place_of_an_invoice_left_in_review()
    {
        var rig = new ProcessingRig();
        var first = await rig.UploadAsync();
        await rig.ProcessAsync(first);
        RecordAssert.InReview(rig[first], ReviewReason.MissingSupplier);
        rig.Odoo.Partners["501234560"] = 42;
        var second = await rig.UploadAsync([.. ProcessingRig.PdfBytes, 0x20], "reenvio.pdf");

        await rig.ProcessAsync(second);

        Assert.Equal(InvoiceStatus.Posted, rig[second].Status);
        Assert.All(rig.Keys.Owners.Where(k => !k.Key.StartsWith("sha:", StringComparison.Ordinal)), k => Assert.Equal(second, k.Value));
    }

    [Fact]
    public async Task A_dry_run_also_reports_duplicates()
    {
        var rig = new ProcessingRig(DryRun);
        var first = await rig.KnownSupplierInvoiceAsync();
        await rig.ProcessAsync(first);
        var second = await rig.UploadAsync([.. ProcessingRig.PdfBytes, 0x20], "outra.pdf");

        await rig.ProcessAsync(second);

        Assert.Equal(InvoiceStatus.Duplicate, rig[second].Status);
    }

    [Fact]
    public async Task Taxes_missing_in_Odoo_stop_the_invoice_for_review()
    {
        var rig = new ProcessingRig(new ProcessingSettings
        {
            Live = true,
            Taxes = new TaxMap { Domestic = ImmutableDictionary<decimal, int>.Empty.Add(23m, 99) },
        });
        var id = await rig.KnownSupplierInvoiceAsync();

        await rig.ProcessAsync(id);

        RecordAssert.InReview(rig[id], ReviewReason.TaxSetupMismatch);
        Assert.Contains("99", rig[id].Issues[0].Detail, StringComparison.Ordinal);
        Assert.Empty(rig.Odoo.Created);
    }

    [Fact]
    public async Task Without_a_configured_map_only_unambiguous_Odoo_rates_are_used()
    {
        var rig = new ProcessingRig(new ProcessingSettings { Live = true, Taxes = null });
        rig.Odoo.Taxes = [new(5, "IVA 23%", 23m), new(15, "IVA 23% regional", 23m)];
        var id = await rig.KnownSupplierInvoiceAsync();

        await rig.ProcessAsync(id);

        RecordAssert.InReview(rig[id], ReviewReason.UnknownVatRate);
        Assert.Empty(rig.Odoo.Created);
    }

    [Fact]
    public async Task Odoo_taxes_are_read_once_per_refresh_period()
    {
        var rig = new ProcessingRig();
        rig.Odoo.Partners["501234560"] = 42;
        var processor = rig.Processor();
        var first = await rig.UploadAsync();
        var second = await rig.UploadAsync([.. ProcessingRig.PdfBytes, 0x20]);

        await processor.ProcessAsync(first, TestContext.Current.CancellationToken);
        await processor.ProcessAsync(second, TestContext.Current.CancellationToken);

        Assert.Equal(1, rig.Odoo.TaxReads);
    }

    [Fact]
    public async Task An_Odoo_outage_requeues_with_a_growing_delay_then_goes_to_review()
    {
        var rig = new ProcessingRig();
        var id = await rig.KnownSupplierInvoiceAsync();
        static AccountingException Outage() => new(AccountingFailure.Transient, "odoo account.tax.search_read: HTTP 503");

        rig.Odoo.Failures.Enqueue(Outage());
        Assert.Equal(ProcessResult.Requeued, await rig.ProcessAsync(id));
        Assert.Equal(InvoiceStatus.Queued, rig[id].Status);
        Assert.Equal(1, rig[id].TransientFailures);

        rig.Odoo.Failures.Enqueue(Outage());
        await rig.ProcessAsync(id);
        Assert.Equal([TimeSpan.Zero, TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(4)], rig.Scheduler.Scheduled.Select(s => s.Delay));

        rig.Odoo.Failures.Enqueue(Outage());
        Assert.Equal(ProcessResult.Settled, await rig.ProcessAsync(id));
        RecordAssert.InReview(rig[id], ReviewReason.RepeatedFailures);
        Assert.Equal(3, rig.Scheduler.Scheduled.Count);
    }

    [Fact]
    public async Task Odoo_asking_to_wait_sets_the_delay()
    {
        var rig = new ProcessingRig();
        var id = await rig.KnownSupplierInvoiceAsync();
        rig.Odoo.Failures.Enqueue(new AccountingException(AccountingFailure.Transient, "HTTP 429", TimeSpan.FromSeconds(30)));

        await rig.ProcessAsync(id);

        Assert.Equal(TimeSpan.FromSeconds(30), rig.Scheduler.Scheduled[^1].Delay);
    }

    [Theory]
    [InlineData(AccountingFailure.Unauthorized, ReviewReason.AccountingUnauthorized)]
    [InlineData(AccountingFailure.NotConfigured, ReviewReason.AccountingNotConfigured)]
    [InlineData(AccountingFailure.Rejected, ReviewReason.AccountingRejected)]
    [InlineData(AccountingFailure.WriteRefused, ReviewReason.AccountingRejected)]
    public async Task Other_Odoo_failures_go_to_review(AccountingFailure failure, ReviewReason reason)
    {
        var rig = new ProcessingRig();
        var id = await rig.KnownSupplierInvoiceAsync();
        rig.Odoo.Failures.Enqueue(new AccountingException(failure, "odoo: HTTP 4xx"));

        await rig.ProcessAsync(id);

        RecordAssert.InReview(rig[id], reason);
    }

    [Fact]
    public async Task A_rate_limited_reader_defers_without_counting_a_failure_and_keeps_its_readings()
    {
        var reader = new FakeReader(
            ExtractionSource.Gemini,
            ReadOutcome.Failed(ReadFailure.RateLimited, "HTTP 429", TimeSpan.FromSeconds(40)),
            ReadOutcome.Read(Readings.Complete(ExtractionSource.Gemini)));
        var rig = new ProcessingRig(qr: new FakeQrScanner(), readers: reader);
        rig.Odoo.Partners["501234560"] = 42;
        var id = await rig.UploadAsync(ProcessingRig.JpegBytes, "foto.jpg");

        Assert.Equal(ProcessResult.Requeued, await rig.ProcessAsync(id));
        Assert.Equal(0, rig[id].TransientFailures);
        Assert.Equal(TimeSpan.FromSeconds(40), rig.Scheduler.Scheduled[^1].Delay);
        Assert.Equal(rig.Time.GetUtcNow() + TimeSpan.FromSeconds(40), rig[id].NextAttemptAt);

        rig.Time.Advance(TimeSpan.FromSeconds(41));
        await rig.ProcessAsync(id);

        Assert.Equal(InvoiceStatus.Posted, rig[id].Status);
        Assert.Null(rig[id].NextAttemptAt);
        Assert.Contains(rig[id].Readings, r => r.Source == ExtractionSource.Gemini);
    }

    [Fact]
    public async Task Readings_from_an_earlier_attempt_are_not_paid_for_twice()
    {
        var docIntel = new FakeReader(ExtractionSource.DocumentIntelligence, ReadOutcome.Read(Readings.Complete(ExtractionSource.DocumentIntelligence)));
        var rig = new ProcessingRig(qr: new FakeQrScanner(), readers: docIntel);
        rig.Odoo.Partners["501234560"] = 42;
        var id = await rig.UploadAsync();
        // The taxes are read, then the lookup for an earlier bill fails, twice.
        rig.Odoo.Failures.Enqueue(null);
        rig.Odoo.Failures.Enqueue(new AccountingException(AccountingFailure.Transient, "HTTP 503"));
        rig.Odoo.Failures.Enqueue(new AccountingException(AccountingFailure.Transient, "HTTP 503"));
        await rig.ProcessAsync(id);
        await rig.ProcessAsync(id);
        Assert.Equal(InvoiceStatus.Queued, rig[id].Status);

        await rig.ProcessAsync(id);

        Assert.Equal(1, docIntel.Calls);
        Assert.Equal(InvoiceStatus.Posted, rig[id].Status);
    }

    [Fact]
    public async Task An_outage_of_a_reader_counts_as_a_transient_failure()
    {
        var gemini = new FakeReader(ExtractionSource.Gemini, ReadOutcome.Failed(ReadFailure.Unavailable, "HTTP 503"));
        var rig = new ProcessingRig(qr: new FakeQrScanner(), readers: gemini);
        var id = await rig.UploadAsync(ProcessingRig.JpegBytes, "foto.jpg");

        await rig.ProcessAsync(id);

        Assert.Equal(1, rig[id].TransientFailures);
        Assert.Equal(InvoiceStatus.Queued, rig[id].Status);
    }

    [Fact]
    public async Task A_quota_that_outlasts_the_maximum_wait_sends_the_invoice_to_review()
    {
        var gemini = new FakeReader(ExtractionSource.Gemini, ReadOutcome.Failed(ReadFailure.QuotaExhausted, "HTTP 429", TimeSpan.FromHours(30)));
        var rig = new ProcessingRig(qr: new FakeQrScanner(), readers: gemini);
        var id = await rig.UploadAsync(ProcessingRig.JpegBytes, "foto.jpg");

        await rig.ProcessAsync(id);

        RecordAssert.InReview(rig[id], ReviewReason.WaitedTooLong);
        Assert.Single(rig.Scheduler.Scheduled);
    }

    [Fact]
    public async Task Nothing_read_is_unreadable()
    {
        var gemini = new FakeReader(ExtractionSource.Gemini, ReadOutcome.Failed(ReadFailure.Rejected, "HTTP 400"));
        var rig = new ProcessingRig(qr: new FakeQrScanner(), readers: gemini);
        var id = await rig.UploadAsync(ProcessingRig.JpegBytes, "foto.jpg");

        await rig.ProcessAsync(id);

        RecordAssert.InReview(rig[id], ReviewReason.Unreadable);
    }

    [Fact]
    public async Task Trusted_layers_that_disagree_on_the_total_go_to_review()
    {
        // The QR says 123.00; Document Intelligence reads 124.00 with high confidence.
        var docIntel = new FakeReader(ExtractionSource.DocumentIntelligence, ReadOutcome.Read(Readings.Complete(ExtractionSource.DocumentIntelligence) with
        {
            Total = new(124.00m, ExtractionSource.DocumentIntelligence, 0.99),
            TotalVat = new(24.00m, ExtractionSource.DocumentIntelligence, 0.99),
            VatLines = new([new VatLine(100.00m, 24.00m, 23m)], ExtractionSource.DocumentIntelligence, 0.99),
        }));
        var rig = new ProcessingRig(qr: new FakeQrScanner(Readings.QrPayload.Replace("O:123.00", "O:124.00", StringComparison.Ordinal)), readers: docIntel);
        rig.Odoo.Partners["501234560"] = 42;
        var id = await rig.UploadAsync();

        await rig.ProcessAsync(id);

        Assert.Equal(InvoiceStatus.NeedsReview, rig[id].Status);
        Assert.Empty(rig.Odoo.Created);
    }

    [Fact]
    public async Task An_intra_EU_invoice_without_supply_type_is_flagged_in_the_note()
    {
        var data = Readings.Complete(ExtractionSource.Gemini, supplierNif: "ESB12345674") with
        {
            VatLines = null,
            TotalVat = new(0m, ExtractionSource.Gemini, 0.95),
            Total = new(100.00m, ExtractionSource.Gemini, 0.95),
        };
        var gemini = new FakeReader(ExtractionSource.Gemini, ReadOutcome.Read(data));
        var rig = new ProcessingRig(
            new ProcessingSettings
            {
                Live = true,
                Taxes = new TaxMap { Domestic = ImmutableDictionary<decimal, int>.Empty.Add(23m, 5), IntraEuGoods = 6, IntraEuServices = 7 },
            },
            new FakeQrScanner(),
            gemini);
        rig.Odoo.Partners["ESB12345674"] = 77;
        var id = await rig.UploadAsync(ProcessingRig.JpegBytes, "foto.jpg");

        await rig.ProcessAsync(id);

        var bill = Assert.Single(rig.Odoo.Created);
        Assert.Contains("Review: goods or services", bill.Note, StringComparison.Ordinal);
        Assert.Equal([6], Assert.Single(bill.Lines).TaxIds);
    }

    [Fact]
    public async Task Settled_and_missing_invoices_are_left_alone()
    {
        var rig = new ProcessingRig();
        var id = await rig.KnownSupplierInvoiceAsync();
        await rig.ProcessAsync(id);

        Assert.Equal(ProcessResult.Skipped, await rig.ProcessAsync(id));
        Assert.Equal(ProcessResult.Skipped, await rig.ProcessAsync("missing"));
        Assert.Single(rig.Odoo.Created);
    }

    [Fact]
    public async Task A_record_changed_elsewhere_while_processing_is_left_to_the_change()
    {
        var rig = new ProcessingRig();
        var id = await rig.KnownSupplierInvoiceAsync();
        var changed = false;
        rig.Store.BeforeReplace = _ =>
        {
            if (!changed)
            {
                changed = true;
                rig.Store.Change(id, r => r.MoveTo(InvoiceStatus.Discarded, rig.Time.GetUtcNow(), "by a person"));
            }
        };

        Assert.Equal(ProcessResult.Skipped, await rig.ProcessAsync(id));
        Assert.Equal(InvoiceStatus.Discarded, rig[id].Status);
        Assert.Empty(rig.Odoo.Created);
    }

    [Fact]
    public async Task A_poison_message_sends_the_invoice_to_review()
    {
        var rig = new ProcessingRig();
        var id = await rig.UploadAsync();

        await rig.Processor().MarkFailedAsync(id, TestContext.Current.CancellationToken);

        RecordAssert.InReview(rig[id], ReviewReason.ProcessingFailed);
    }

    [Fact]
    public async Task A_poison_message_for_a_posted_invoice_changes_nothing()
    {
        var rig = new ProcessingRig();
        var id = await rig.KnownSupplierInvoiceAsync();
        await rig.ProcessAsync(id);

        await rig.Processor().MarkFailedAsync(id, TestContext.Current.CancellationToken);

        Assert.Equal(InvoiceStatus.Posted, rig[id].Status);
    }

    [Fact]
    public async Task Without_a_document_number_the_reference_is_the_app_id()
    {
        var data = Readings.Complete(ExtractionSource.Gemini);
        var rig = new ProcessingRig(qr: new FakeQrScanner(), readers: new FakeReader(ExtractionSource.Gemini, ReadOutcome.Read(data)));
        rig.Odoo.Partners["501234560"] = 42;
        var id = await rig.UploadAsync(ProcessingRig.JpegBytes, "foto.jpg");

        await rig.ProcessAsync(id);

        Assert.Equal($"Odoo Invoice Intake {id[^12..]}", Assert.Single(rig.Odoo.Created).Reference);
    }
}
