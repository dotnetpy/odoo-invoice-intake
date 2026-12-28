using System.Collections.Immutable;
using System.Net;
using System.Text;
using Microsoft.Extensions.Logging;
using OdooInvoiceIntake.Core.Extraction;
using OdooInvoiceIntake.Core.Reading;
using OdooInvoiceIntake.Core.Tax;
using OdooInvoiceIntake.Core.Validation;

namespace OdooInvoiceIntake.Core.Processing;

public sealed record ProcessingSettings
{
    /// <summary>Temporary failures (outages, timeouts) before the invoice goes to review.</summary>
    public int MaxTransientFailures { get; init; } = 3;

    /// <summary>Longest an invoice may wait for a service, counted from the upload.</summary>
    public TimeSpan MaxWait { get; init; } = TimeSpan.FromHours(24);

    /// <summary>First wait after a temporary failure; doubles with each failure.</summary>
    public TimeSpan TransientWait { get; init; } = TimeSpan.FromMinutes(2);

    /// <summary>How long the Odoo purchase taxes are kept before they are read again.</summary>
    public TimeSpan TaxRefresh { get; init; } = TimeSpan.FromHours(1);

    public SupplyType DefaultSupply { get; init; } = SupplyType.Goods;

    /// <summary>False (dry run): the draft is prepared and kept on the record, and nothing is written to Odoo.</summary>
    public bool Live { get; init; }

    /// <summary>The configured taxes, checked against Odoo; null uses only rates held by a single Odoo tax.</summary>
    public TaxMap? Taxes { get; init; }

    public ValidationSettings Validation { get; init; } = new();
}

public enum ProcessResult
{
    /// <summary>Posted, duplicate or in review.</summary>
    Settled,

    /// <summary>Back in the queue, with a delay.</summary>
    Requeued,

    /// <summary>Nothing to do: missing, already settled or changed by someone else.</summary>
    Skipped,
}

/// <summary>The note of a draft bill, with the marker that ties the bill to its invoice.</summary>
public static class BillNote
{
    public static string Marker(string invoiceId) => $"Odoo Invoice Intake: {invoiceId}";

    public static string Build(InvoiceRecord record, IEnumerable<ExtractionSource> layers, bool reviewSupply)
    {
        var note = new StringBuilder()
            .Append("<p>Created by Odoo Invoice Intake from ")
            .Append(WebUtility.HtmlEncode(record.FileName))
            .Append(". Read by: ")
            .Append(layers.Any() ? string.Join(", ", layers.Select(Label)) : Label(ExtractionSource.Manual))
            .Append(".</p>");
        if (ManualValues.Fields(record.Manual) is { IsEmpty: false } corrected)
        {
            note.Append("<p>Corrected by hand: ")
                .Append(WebUtility.HtmlEncode(string.Join(", ", corrected.Select(FieldNames.Of))))
                .Append(".</p>");
        }

        if (reviewSupply)
        {
            note.Append("<p>Review: goods or services (intra-EU).</p>");
        }

        return note.Append("<p>").Append(Marker(record.Id)).Append("</p>").ToString();
    }

    private static string Label(ExtractionSource source) => source switch
    {
        ExtractionSource.Qr => "AT QR code",
        ExtractionSource.DocumentIntelligence => "Document Intelligence",
        ExtractionSource.Manual => "manual",
        _ => source.ToString(),
    };
}

/// <summary>
/// Processes one queued invoice: reads it, validates it, checks duplicates and creates the draft
/// vendor bill in Odoo. Nothing waits inside: a limited or failing service puts the invoice back
/// in the queue with a delay, and after <see cref="ProcessingSettings.MaxWait"/> or
/// <see cref="ProcessingSettings.MaxTransientFailures"/> failures it goes to review.
/// Before creating a bill the processor looks in Odoo for one carrying the invoice's id, so a retry
/// after a lost answer does not create a second bill.
/// </summary>
public sealed partial class InvoiceProcessor(
    IInvoiceStore invoices,
    IDuplicateRegistry keys,
    IFileStore files,
    IProcessingScheduler scheduler,
    IAccounting accounting,
    ReadingCascade cascade,
    IDocumentPreparer preparer,
    TimeProvider time,
    ProcessingSettings settings,
    ILogger<InvoiceProcessor> logger)
{
    private TaxSetup? _taxes;

    public async Task<ProcessResult> ProcessAsync(string invoiceId, CancellationToken cancellationToken)
    {
        var stored = await invoices.GetAsync(invoiceId, cancellationToken).ConfigureAwait(false);
        if (stored is null)
        {
            LogMissing(invoiceId);
            return ProcessResult.Skipped;
        }

        if (stored.Value.IsSettled)
        {
            return ProcessResult.Skipped;
        }

        var work = new Work(stored);
        try
        {
            await SaveAsync(work, work.Record.MoveTo(InvoiceStatus.Processing, Now), cancellationToken).ConfigureAwait(false);
            try
            {
                return await RunAsync(work, cancellationToken).ConfigureAwait(false);
            }
            catch (AccountingException error)
            {
                return await AccountingFailedAsync(work, error, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (InvoiceChangedException)
        {
            LogChanged(invoiceId);
            return ProcessResult.Skipped;
        }
    }

    /// <summary>The queue gave up on the invoice (poison message): it goes to review.</summary>
    public async Task MarkFailedAsync(string invoiceId, CancellationToken cancellationToken)
    {
        var stored = await invoices.GetAsync(invoiceId, cancellationToken).ConfigureAwait(false);
        if (stored is null || stored.Value.IsSettled)
        {
            return;
        }

        try
        {
            await ReviewAsync(new Work(stored), [new(ReviewReason.ProcessingFailed, "the queue gave up")], cancellationToken).ConfigureAwait(false);
        }
        catch (InvoiceChangedException)
        {
            LogChanged(invoiceId);
        }
    }

    private DateTimeOffset Now => time.GetUtcNow();

    private async Task<ProcessResult> RunAsync(Work work, CancellationToken cancellationToken)
    {
        var content = await files.GetAsync(work.Record.BlobName, cancellationToken).ConfigureAwait(false);
        var taxes = await TaxesAsync(cancellationToken).ConfigureAwait(false);
        if (taxes.Error is { } setupError)
        {
            return await ReviewAsync(work, [new(ReviewReason.TaxSetupMismatch, setupError)], cancellationToken).ConfigureAwait(false);
        }

        var today = BusinessClock.FiscalToday(time);
        var validation = settings.Validation with { AllowedVatRates = taxes.Rates };
        ImmutableArray<ValidationIssue> Validate(InvoiceData data) => InvoiceValidator.Validate(data, today, validation);

        var document = preparer.Prepare(content, work.Record.MediaType);
        var manual = work.Record.Manual;
        var outcome = await cascade.ReadAsync(document, Validate, work.Record.Readings, manual, cancellationToken).ConfigureAwait(false);
        var data = outcome.Merge.Data;
        var now = Now;
        work.Record = work.Record with
        {
            Readings = outcome.Readings,
            Attempts = outcome.Attempts,
            Data = data,
            Conflicts = outcome.Merge.Conflicts,
            ResolvedBy = manual is not null ? ExtractionSource.Manual : outcome.LayersUsed is [.., var last] ? last : null,
            Calls = work.Record.Calls.AddRange(outcome.Attempts.Where(CalledService).Select(a => new ServiceCall(a.Source, now))),
        };

        if (outcome.Deferral is { } deferral)
        {
            var note = $"{deferral.Source}: {deferral.Reason}";
            return await DeferAsync(work, deferral.RetryAt, transient: deferral.Reason == ReadFailure.Unavailable, note, cancellationToken).ConfigureAwait(false);
        }

        if (data.IsEmpty)
        {
            return await ReviewAsync(work, [new(ReviewReason.Unreadable, "nothing was read")], cancellationToken).ConfigureAwait(false);
        }

        if (outcome.Merge.HasConflicts)
        {
            var fields = string.Join(", ", outcome.Merge.Conflicts);
            return await ReviewAsync(work, [new(ReviewReason.ConflictingValues, fields)], cancellationToken).ConfigureAwait(false);
        }

        var issues = Validate(data);
        if (!issues.IsEmpty)
        {
            return await ReviewAsync(work, issues, cancellationToken).ConfigureAwait(false);
        }

        if (await ClaimKeysAsync(work.Record, data, cancellationToken).ConfigureAwait(false) is { } earlier)
        {
            work.Record = work.Record with { DuplicateOf = earlier };
            return await SettleAsync(work, InvoiceStatus.Duplicate, "same document as an earlier invoice", cancellationToken).ConfigureAwait(false);
        }

        return await PostAsync(work, data, content, taxes.Map, outcome.LayersUsed, cancellationToken).ConfigureAwait(false);
    }

    private async Task<ProcessResult> PostAsync(
        Work work,
        InvoiceData data,
        byte[] content,
        TaxMap taxes,
        ImmutableArray<ExtractionSource> layers,
        CancellationToken cancellationToken)
    {
        var record = work.Record;
        if (await accounting.FindBillAsync(record.Id, cancellationToken).ConfigureAwait(false) is { } existing)
        {
            // An earlier attempt created the bill and its answer was lost.
            if (!existing.HasAttachment && settings.Live)
            {
                await accounting.AttachAsync(existing.Id, record.FileName, content, cancellationToken).ConfigureAwait(false);
            }

            work.Record = record with { OdooBillId = existing.Id };
            return await SettleAsync(work, InvoiceStatus.Posted, "bill already in Odoo", cancellationToken).ConfigureAwait(false);
        }

        // Validation guarantees a valid supplier VAT id, an issue date and a total.
        if (!VatId.TryParse(data.SupplierNif?.Value, out var vatId) || data.IssueDate is not { } issueDate)
        {
            return await ReviewAsync(work, [new(ReviewReason.InvalidSupplierNif)], cancellationToken).ConfigureAwait(false);
        }

        // A known supplier keeps its name from Odoo; the AT QR code carries no name at all.
        var partner = await accounting.FindPartnerAsync(vatId, cancellationToken).ConfigureAwait(false);
        var partnerId = partner?.Id;
        var name = !string.IsNullOrWhiteSpace(partner?.Name)
            ? partner.Name
            : data.SupplierName?.Value is { } read ? SupplierName.Clean(read) : null;
        if (partnerId is null && string.IsNullOrWhiteSpace(name))
        {
            return await ReviewAsync(work, [new(ReviewReason.MissingSupplier, "new supplier without a name")], cancellationToken).ConfigureAwait(false);
        }

        var reference = string.IsNullOrWhiteSpace(data.DocumentNumber?.Value)
            ? $"Odoo Invoice Intake {record.Id[^12..]}"
            : data.DocumentNumber.Value.Trim();
        if (partnerId is { } known && await accounting.BillExistsAsync(known, reference, cancellationToken).ConfigureAwait(false))
        {
            return await SettleAsync(work, InvoiceStatus.Duplicate, "bill with this supplier and number already in Odoo", cancellationToken).ConfigureAwait(false);
        }

        var lines = BillLines.Build(data, taxes, settings.DefaultSupply);
        if (!lines.IsValid)
        {
            return await ReviewAsync(work, [lines.Issue], cancellationToken).ConfigureAwait(false);
        }

        var reviewSupply = data.SupplierRegime == TaxRegime.IntraEu && data.SupplyType is null;
        var note = BillNote.Build(record, layers, reviewSupply);
        var plan = new BillPlan(partnerId, vatId.Canonical, name, reference, issueDate.Value, lines.Lines, note);
        work.Record = record with { Plan = plan };
        if (!settings.Live)
        {
            return await ReviewAsync(work, [new(ReviewReason.DryRun, "draft prepared, not written")], cancellationToken).ConfigureAwait(false);
        }

        partnerId ??= await accounting.CreatePartnerAsync(vatId, name!, cancellationToken).ConfigureAwait(false);
        work.Record = work.Record with { Plan = plan with { PartnerId = partnerId } };
        var billId = await accounting.CreateDraftBillAsync(
            new DraftBillRequest(record.Id, partnerId.Value, reference, issueDate.Value, lines.Lines, plan.Note, record.FileName, content),
            cancellationToken).ConfigureAwait(false);
        work.Record = work.Record with { OdooBillId = billId };
        return await SettleAsync(work, InvoiceStatus.Posted, "draft created", cancellationToken).ConfigureAwait(false);
    }

    // QR codes are read on the machine; every other attempt that got an answer, even a refusal, was a call.
    private static bool CalledService(LayerAttempt attempt) =>
        attempt.Source != ExtractionSource.Qr
        && (attempt.Result is AttemptResult.Used or AttemptResult.NotConclusive
            || (attempt.Result == AttemptResult.Failed && attempt.Failure != ReadFailure.NotConfigured));

    /// <summary>Claims the document's keys; returns the earlier invoice holding one of them, if any.</summary>
    private async Task<string?> ClaimKeysAsync(InvoiceRecord record, InvoiceData data, CancellationToken cancellationToken)
    {
        foreach (var key in DuplicateKeyNames.From(DuplicateKeys.From(data)))
        {
            var owner = await keys.ClaimAsync(key, record.Id, cancellationToken).ConfigureAwait(false);
            if (owner == record.Id)
            {
                continue;
            }

            var earlier = await invoices.GetAsync(owner, cancellationToken).ConfigureAwait(false);
            if (earlier is not null && HoldsKeys(earlier.Value))
            {
                return owner;
            }

            // The earlier one is not booked and will not be: a resend takes its place.
            await keys.AssignAsync(key, record.Id, cancellationToken).ConfigureAwait(false);
        }

        return null;
    }

    // An invoice keeps its document keys while it is or may become a bill. A dry run counts, so
    // the dry run shows duplicates as the live run would.
    private static bool HoldsKeys(InvoiceRecord record) =>
        record.Status is InvoiceStatus.Queued or InvoiceStatus.Processing or InvoiceStatus.Posted
        || (record.Status == InvoiceStatus.NeedsReview && record.Issues.Any(i => i.Reason == ReviewReason.DryRun));

    private async Task<ProcessResult> AccountingFailedAsync(Work work, AccountingException error, CancellationToken cancellationToken)
    {
        if (error.Failure == AccountingFailure.Transient)
        {
            var wait = error.RetryAfter ?? settings.TransientWait * Math.Pow(2, work.Record.TransientFailures);
            return await DeferAsync(work, Now + wait, transient: true, error.Message, cancellationToken).ConfigureAwait(false);
        }

        var reason = error.Failure switch
        {
            AccountingFailure.Unauthorized => ReviewReason.AccountingUnauthorized,
            AccountingFailure.NotConfigured => ReviewReason.AccountingNotConfigured,
            _ => ReviewReason.AccountingRejected,
        };
        return await ReviewAsync(work, [new(reason, error.Message)], cancellationToken).ConfigureAwait(false);
    }

    private async Task<ProcessResult> DeferAsync(Work work, DateTimeOffset retryAt, bool transient, string note, CancellationToken cancellationToken)
    {
        var failures = work.Record.TransientFailures + (transient ? 1 : 0);
        work.Record = work.Record with { TransientFailures = failures };
        if (transient && failures >= settings.MaxTransientFailures)
        {
            return await ReviewAsync(work, [new(ReviewReason.RepeatedFailures, note)], cancellationToken).ConfigureAwait(false);
        }

        if (retryAt - (work.Record.ProcessingSince ?? work.Record.UploadedAt) > settings.MaxWait)
        {
            return await ReviewAsync(work, [new(ReviewReason.WaitedTooLong, note)], cancellationToken).ConfigureAwait(false);
        }

        var now = Now;
        await SaveAsync(work, work.Record.MoveTo(InvoiceStatus.Queued, now, note) with { NextAttemptAt = retryAt }, cancellationToken).ConfigureAwait(false);
        var delay = retryAt > now ? retryAt - now : TimeSpan.Zero;
        await scheduler.ScheduleAsync(work.Record.Id, delay, cancellationToken).ConfigureAwait(false);
        LogDeferred(work.Record.Id, note, delay);
        return ProcessResult.Requeued;
    }

    private async Task<ProcessResult> ReviewAsync(Work work, ImmutableArray<ValidationIssue> issues, CancellationToken cancellationToken)
    {
        work.Record = work.Record with { Issues = issues, NextAttemptAt = null };
        return await SettleAsync(work, InvoiceStatus.NeedsReview, string.Join(", ", issues.Select(i => i.Reason)), cancellationToken).ConfigureAwait(false);
    }

    private async Task<ProcessResult> SettleAsync(Work work, InvoiceStatus status, string note, CancellationToken cancellationToken)
    {
        await SaveAsync(work, work.Record.MoveTo(status, Now, note) with { NextAttemptAt = null }, cancellationToken).ConfigureAwait(false);
        LogSettled(work.Record.Id, status, note);
        return ProcessResult.Settled;
    }

    private async Task SaveAsync(Work work, InvoiceRecord updated, CancellationToken cancellationToken)
    {
        var saved = await invoices.TryReplaceAsync(work.Stored, updated, cancellationToken).ConfigureAwait(false)
            ?? throw new InvoiceChangedException();
        work.Stored = saved;
        work.Record = saved.Value;
    }

    private async Task<TaxSetup> TaxesAsync(CancellationToken cancellationToken)
    {
        if (_taxes is { } cached && Now - cached.LoadedAt < settings.TaxRefresh)
        {
            return cached;
        }

        var odoo = await accounting.PurchaseTaxesAsync(cancellationToken).ConfigureAwait(false);
        string? error = null;
        var map = settings.Taxes ?? TaxMap.Unambiguous(odoo);
        if (settings.Taxes is { } configured)
        {
            var unknown = configured.ConfiguredIds.Except(odoo.Select(tax => tax.TaxId)).Order().ToList();
            if (unknown.Count > 0)
            {
                error = $"not purchase taxes in Odoo: {string.Join(", ", unknown)}";
            }
        }

        var setup = new TaxSetup(map, [.. map.Domestic.Keys], error, Now);
        _taxes = error is null ? setup : null;
        return setup;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Invoice {InvoiceId} not found")]
    private partial void LogMissing(string invoiceId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Invoice {InvoiceId} was changed elsewhere; left as it is")]
    private partial void LogChanged(string invoiceId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Invoice {InvoiceId} deferred ({Reason}) for {Delay}")]
    private partial void LogDeferred(string invoiceId, string reason, TimeSpan delay);

    [LoggerMessage(Level = LogLevel.Information, Message = "Invoice {InvoiceId} is {Status} ({Note})")]
    private partial void LogSettled(string invoiceId, InvoiceStatus status, string note);

    private sealed class Work(Versioned<InvoiceRecord> stored)
    {
        public Versioned<InvoiceRecord> Stored { get; set; } = stored;

        public InvoiceRecord Record { get; set; } = stored.Value;
    }

    private sealed record TaxSetup(TaxMap Map, ImmutableHashSet<decimal> Rates, string? Error, DateTimeOffset LoadedAt);

    private sealed class InvoiceChangedException : Exception;
}
