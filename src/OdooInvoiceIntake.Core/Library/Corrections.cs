using System.Collections.Immutable;
using System.Globalization;
using Microsoft.Extensions.Logging;
using OdooInvoiceIntake.Core.Extraction;
using OdooInvoiceIntake.Core.Processing;
using OdooInvoiceIntake.Core.Validation;

namespace OdooInvoiceIntake.Core.Library;

/// <summary>A value typed in review, as text. Amounts take a comma or a point.</summary>
public sealed record FieldEdit(InvoiceField Field, string? Value);

/// <summary>A VAT line typed in review, as text.</summary>
public sealed record VatLineEdit(string? Base, string? Vat, string? Rate);

/// <summary>
/// Corrections to an invoice in review. Without <see cref="Submit"/> the values are only checked;
/// with it they are saved and the invoice goes back to processing.
/// </summary>
public sealed record CorrectionRequest(ImmutableArray<FieldEdit> Fields, ImmutableArray<VatLineEdit>? VatLines = null, bool Submit = false);

/// <summary>A typed value that cannot be used, with a code the site turns into a message.</summary>
public sealed record FieldError(InvoiceField Field, string Code);

/// <summary>
/// The outcome of a correction: the typed values that cannot be used, the rules still broken and
/// the invoice as it would be (or now is) with the corrections.
/// </summary>
public sealed record CorrectionAnswer(
    LibraryResult Result,
    ImmutableArray<FieldError> FieldErrors,
    ImmutableArray<ValidationIssue> Issues,
    InvoiceDetail? Detail);

/// <summary>Turns typed text into values, or into field errors.</summary>
public static class CorrectionParser
{
    public const int MaxTextLength = 200;

    public static class Codes
    {
        public const string Required = "required";
        public const string TooLong = "too_long";
        public const string InvalidDate = "invalid_date";
        public const string InvalidAmount = "invalid_amount";
        public const string InvalidCurrency = "invalid_currency";
        public const string InvalidRate = "invalid_rate";
        public const string InvalidChoice = "invalid_choice";
    }

    /// <summary>
    /// The values that differ from <paramref name="current"/>, as manual values. A field left empty
    /// that has a value is an error: a read value can be replaced, not removed.
    /// </summary>
    public static (InvoiceData Manual, ImmutableArray<FieldError> Errors) Parse(CorrectionRequest request, InvoiceData current)
    {
        var errors = ImmutableArray.CreateBuilder<FieldError>();
        var manual = InvoiceData.Empty;
        const ExtractionSource source = ExtractionSource.Manual;

        foreach (var edit in request.Fields.IsDefault ? [] : request.Fields.DistinctBy(e => e.Field))
        {
            var text = (edit.Value ?? "").Trim();
            var before = InvoiceDetail.Describe(current, edit.Field).Value;
            if (text.Length == 0)
            {
                if (before is not null)
                {
                    errors.Add(new(edit.Field, Codes.Required));
                }

                continue;
            }

            if (text.Length > MaxTextLength)
            {
                errors.Add(new(edit.Field, Codes.TooLong));
                continue;
            }

            string? error = null;
            switch (edit.Field)
            {
                case InvoiceField.SupplierNif:
                    manual = manual with { SupplierNif = new(Compact(text), source, 1) };
                    break;
                case InvoiceField.BuyerNif:
                    manual = manual with { BuyerNif = new(Compact(text), source, 1) };
                    break;
                case InvoiceField.SupplierName:
                    manual = manual with { SupplierName = new(text, source, 1) };
                    break;
                case InvoiceField.DocumentType:
                    manual = manual with { DocumentType = new(text.ToUpperInvariant(), source, 1) };
                    break;
                case InvoiceField.DocumentNumber:
                    manual = manual with { DocumentNumber = new(text, source, 1) };
                    break;
                case InvoiceField.Atcud:
                    manual = manual with { Atcud = new(text, source, 1) };
                    break;
                case InvoiceField.IssueDate when DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date):
                    manual = manual with { IssueDate = new(date, source, 1) };
                    break;
                case InvoiceField.IssueDate:
                    error = Codes.InvalidDate;
                    break;
                case InvoiceField.TotalVat when Amount(text) is { } vat:
                    manual = manual with { TotalVat = new(vat, source, 1) };
                    break;
                case InvoiceField.Total when Amount(text) is { } total:
                    manual = manual with { Total = new(total, source, 1) };
                    break;
                case InvoiceField.TotalVat or InvoiceField.Total:
                    error = Codes.InvalidAmount;
                    break;
                case InvoiceField.Currency when text.Length == 3 && text.All(char.IsAsciiLetter):
                    manual = manual with { Currency = new(text.ToUpperInvariant(), source, 1) };
                    break;
                case InvoiceField.Currency:
                    error = Codes.InvalidCurrency;
                    break;
                case InvoiceField.SupplyType when Enum.TryParse<SupplyType>(text, ignoreCase: true, out var supply) && Enum.IsDefined(supply):
                    manual = manual with { SupplyType = new(supply, source, 1) };
                    break;
                case InvoiceField.SupplyType:
                    error = Codes.InvalidChoice;
                    break;
                default:
                    // VAT lines come as lines, not as text.
                    continue;
            }

            if (error is not null)
            {
                errors.Add(new(edit.Field, error));
            }
        }

        if (request.VatLines is { IsDefault: false } edits)
        {
            var lines = ImmutableArray.CreateBuilder<VatLine>();
            string? error = edits.IsEmpty && current.VatLines is not null ? Codes.Required : null;
            foreach (var edit in edits)
            {
                var rateText = (edit.Rate ?? "").Trim().TrimEnd('%').Trim();
                decimal? rate = rateText.Length == 0 ? null : Amount(rateText);
                if (Amount(edit.Base ?? "") is not { } amount || Amount(edit.Vat ?? "") is not { } vat)
                {
                    error ??= Codes.InvalidAmount;
                }
                else if (rateText.Length > 0 && rate is not (>= 0 and <= 100))
                {
                    error ??= Codes.InvalidRate;
                }
                else
                {
                    lines.Add(new VatLine(amount, vat, rate));
                }
            }

            if (error is not null)
            {
                errors.Add(new(InvoiceField.VatLines, error));
            }
            else if (!edits.IsEmpty)
            {
                manual = manual with { VatLines = new(lines.ToImmutable(), source, 1) };
            }
        }

        return (WithoutUnchanged(manual, current), errors.ToImmutable());
    }

    /// <summary>An amount of money or a rate, zero or more, with a comma or a point for the decimals.</summary>
    public static decimal? Amount(string text)
    {
        var clean = text.Trim().Replace(" ", "", StringComparison.Ordinal).Replace("€", "", StringComparison.Ordinal);
        if (clean.Contains(',', StringComparison.Ordinal))
        {
            // 1.234,56 or 12,5: the comma is the decimal mark.
            clean = clean.Replace(".", "", StringComparison.Ordinal).Replace(',', '.');
        }

        return decimal.TryParse(clean, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var value) && value >= 0
            ? decimal.Round(value, 2)
            : null;
    }

    private static string Compact(string text) => new([.. text.Where(c => !char.IsWhiteSpace(c) && c is not '.' and not '-').Select(char.ToUpperInvariant)]);

    // A typed value equal to what is already there is not a correction.
    private static InvoiceData WithoutUnchanged(InvoiceData manual, InvoiceData current)
    {
        foreach (var field in ManualValues.Fields(manual))
        {
            if (InvoiceDetail.Describe(manual, field).Value == InvoiceDetail.Describe(current, field).Value)
            {
                manual = ManualValues.Without(manual, field);
            }
        }

        return manual;
    }
}

/// <summary>
/// Corrections in review. A corrected value is kept on the invoice and wins over every reading
/// from then on; each correction records who made it and when. Submitting sends the invoice back to
/// processing, which validates it again with the Odoo taxes before any draft is prepared.
/// </summary>
public sealed partial class ReviewService(
    IInvoiceStore invoices,
    IProcessingScheduler scheduler,
    TimeProvider time,
    ValidationSettings validation,
    ILogger<ReviewService> logger)
{
    public async Task<CorrectionAnswer> CorrectAsync(string id, CorrectionRequest request, string? by, CancellationToken cancellationToken)
    {
        var stored = await invoices.GetAsync(id, cancellationToken).ConfigureAwait(false);
        if (stored is null)
        {
            return new(LibraryResult.NotFound, [], [], null);
        }

        var record = stored.Value;
        if (record.Status is not (InvoiceStatus.NeedsReview or InvoiceStatus.Duplicate) || record.BlobName.Length == 0)
        {
            return new(LibraryResult.NotAllowed, [], [], InvoiceDetail.From(record));
        }

        var current = record.Data ?? InvoiceData.Empty;
        var (typed, errors) = CorrectionParser.Parse(request, current);
        var manual = ManualValues.Combine(record.Manual, typed);
        var data = ManualValues.Apply(current, manual);
        var corrected = ManualValues.Fields(manual);
        var conflicts = record.Conflicts.Where(field => !corrected.Contains(field)).ToImmutableArray();

        // The VAT rates are checked again in processing, against the Odoo taxes.
        var issues = InvoiceValidator.Validate(data, BusinessClock.FiscalToday(time), validation with { AllowedVatRates = [] });
        if (!conflicts.IsEmpty)
        {
            issues = issues.Add(new(ReviewReason.ConflictingValues, string.Join(", ", conflicts)));
        }

        var preview = record with { Data = data, Conflicts = conflicts, Manual = manual.IsEmpty ? null : manual };
        if (!request.Submit || !errors.IsEmpty || !issues.IsEmpty)
        {
            return new(errors.IsEmpty && issues.IsEmpty ? LibraryResult.Done : LibraryResult.Invalid, errors, issues, InvoiceDetail.From(preview));
        }

        var now = time.GetUtcNow();
        var changes = ManualValues.Fields(typed).Select(field => new FieldCorrection(
            field,
            InvoiceDetail.Describe(current, field).Value,
            InvoiceDetail.Describe(typed, field).Value ?? "",
            by,
            now));
        var note = typed.IsEmpty ? "sent again from review" : $"corrected: {string.Join(", ", ManualValues.Fields(typed))}";
        var updated = preview.MoveTo(InvoiceStatus.Queued, now, by is null ? note : $"{note} by {by}") with
        {
            Corrections = record.Corrections.AddRange(changes),
            Issues = [],
            Plan = null,
            DuplicateOf = null,
            TransientFailures = 0,
            NextAttemptAt = null,
            ProcessingSince = now,
            UpdatedAt = now,
        };
        var saved = await invoices.TryReplaceAsync(stored, updated, cancellationToken).ConfigureAwait(false);
        if (saved is null)
        {
            return new(LibraryResult.Conflict, [], [], null);
        }

        await scheduler.ScheduleAsync(id, TimeSpan.Zero, cancellationToken).ConfigureAwait(false);
        LogCorrected(id, corrected.Length);
        return new(LibraryResult.Done, [], [], InvoiceDetail.From(saved.Value));
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Invoice {InvoiceId} corrected ({Fields} fields typed) and sent back to processing")]
    private partial void LogCorrected(string invoiceId, int fields);
}
