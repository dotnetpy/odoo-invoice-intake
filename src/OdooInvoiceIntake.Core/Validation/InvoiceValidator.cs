using System.Collections.Immutable;
using System.Globalization;
using OdooInvoiceIntake.Core.Extraction;
using OdooInvoiceIntake.Core.Tax;

namespace OdooInvoiceIntake.Core.Validation;

/// <summary>Why an invoice cannot be posted and needs review.</summary>
public enum ReviewReason
{
    Unreadable,
    MissingSupplier,
    InvalidSupplierNif,
    InvalidBuyerNif,
    MissingDate,
    DateInFuture,
    DateTooOld,
    MissingTotal,
    MissingVat,
    UnknownVatRate,
    TotalsMismatch,
    ConflictingValues,
    ForeignCurrency,
    ForeignVatCharged,

    /// <summary>A service stayed limited or unavailable for longer than the processing allows.</summary>
    WaitedTooLong,

    /// <summary>The same temporary failure happened too many times.</summary>
    RepeatedFailures,

    /// <summary>Odoo refused the request.</summary>
    AccountingRejected,

    /// <summary>Odoo refused the API key or its rights.</summary>
    AccountingUnauthorized,

    /// <summary>The Odoo connection is not configured.</summary>
    AccountingNotConfigured,

    /// <summary>The configured taxes do not match the purchase taxes in Odoo.</summary>
    TaxSetupMismatch,

    /// <summary>Dry run: the draft was prepared but not written to Odoo.</summary>
    DryRun,

    /// <summary>Processing failed for an unexpected reason.</summary>
    ProcessingFailed,
}

/// <summary>A broken rule, with an optional technical detail that is never shown as is.</summary>
public sealed record ValidationIssue(ReviewReason Reason, string Detail = "");

/// <summary>
/// Thresholds for validation. <see cref="AllowedVatRates"/> are the rates (percent) of the Odoo
/// purchase taxes; when empty, rates are not checked.
/// </summary>
public sealed record ValidationSettings
{
    public decimal TotalTolerance { get; init; } = 0.02m;

    public int MaxAgeDays { get; init; } = 365;

    public ImmutableHashSet<decimal> AllowedVatRates { get; init; } = [];
}

/// <summary>
/// Deterministic checks of the minimum needed to post a draft bill. No AI and no I/O: the
/// business date and the allowed rates are passed in.
/// </summary>
public static class InvoiceValidator
{
    public const string BookingCurrency = "EUR";

    /// <summary>All issues found; empty means the invoice may be posted.</summary>
    public static ImmutableArray<ValidationIssue> Validate(InvoiceData data, DateOnly today, ValidationSettings settings) =>
    [
        .. CheckSupplier(data),
        .. CheckBuyer(data),
        .. CheckDate(data, today, settings),
        .. CheckCurrency(data),
        .. CheckForeignVat(data),
        .. CheckAmounts(data, settings),
    ];

    /// <summary>Bases plus VAT across lines, rounded to cents.</summary>
    public static decimal SumLines(IEnumerable<VatLine> lines) => Money.ToCents(lines.Sum(line => line.Base + line.Vat));

    // The supplier is always identified by a valid NIF or VAT id; a name alone is not enough.
    private static IEnumerable<ValidationIssue> CheckSupplier(InvoiceData data)
    {
        if (string.IsNullOrWhiteSpace(data.SupplierNif?.Value))
        {
            yield return new(ReviewReason.MissingSupplier);
        }
        else if (!VatId.TryParse(data.SupplierNif.Value, out _))
        {
            yield return new(ReviewReason.InvalidSupplierNif);
        }
    }

    // A missing buyer NIF, or the final-consumer NIF, is fine; a present but invalid one is not.
    private static IEnumerable<ValidationIssue> CheckBuyer(InvoiceData data)
    {
        if (data.BuyerNif is { } buyer && Nif.Normalize(buyer.Value) is var nif && nif != Nif.FinalConsumer && !Nif.IsValid(nif))
        {
            yield return new(ReviewReason.InvalidBuyerNif);
        }
    }

    private static IEnumerable<ValidationIssue> CheckDate(InvoiceData data, DateOnly today, ValidationSettings settings)
    {
        if (data.IssueDate is not { } date)
        {
            yield return new(ReviewReason.MissingDate);
        }
        else if (date.Value > today)
        {
            yield return new(ReviewReason.DateInFuture, date.Value.ToString("O", CultureInfo.InvariantCulture));
        }
        else if (date.Value < today.AddDays(-settings.MaxAgeDays))
        {
            yield return new(ReviewReason.DateTooOld, date.Value.ToString("O", CultureInfo.InvariantCulture));
        }
    }

    // Bills are booked in euros only.
    private static IEnumerable<ValidationIssue> CheckCurrency(InvoiceData data)
    {
        if (data.Currency is { } currency && !string.Equals(currency.Value.Trim(), BookingCurrency, StringComparison.OrdinalIgnoreCase))
        {
            yield return new(ReviewReason.ForeignCurrency, currency.Value.Trim().ToUpperInvariant());
        }
    }

    // Foreign VAT charged on the invoice is not deductible in Portugal: it is booked by hand.
    private static IEnumerable<ValidationIssue> CheckForeignVat(InvoiceData data)
    {
        if (data.SupplierRegime != TaxRegime.Domestic
            && (data.Lines.Any(line => line.Vat > 0) || data.TotalVat?.Value > 0))
        {
            yield return new(ReviewReason.ForeignVatCharged);
        }
    }

    private static IEnumerable<ValidationIssue> CheckAmounts(InvoiceData data, ValidationSettings settings)
    {
        var lines = data.Lines;
        if (data.Total is null)
        {
            yield return new(ReviewReason.MissingTotal);
        }

        // Reverse-charge and non-EU invoices often print no VAT at all.
        if (lines.IsEmpty && data.TotalVat is null && data.SupplierRegime == TaxRegime.Domestic)
        {
            yield return new(ReviewReason.MissingVat);
        }

        if (!settings.AllowedVatRates.IsEmpty)
        {
            foreach (var line in lines.Where(l => l.Rate is { } rate && !settings.AllowedVatRates.Contains(rate)))
            {
                yield return new(ReviewReason.UnknownVatRate, $"{line.Rate}");
            }
        }

        if (!lines.IsEmpty && data.Total is { } total)
        {
            var computed = SumLines(lines);
            if (Math.Abs(computed - total.Value) > settings.TotalTolerance)
            {
                yield return new(ReviewReason.TotalsMismatch, $"lines={computed} total={total.Value}");
            }
        }

        if (!lines.IsEmpty && data.TotalVat is { } totalVat)
        {
            var vatSum = Money.ToCents(lines.Sum(line => line.Vat));
            if (Math.Abs(vatSum - totalVat.Value) > settings.TotalTolerance)
            {
                yield return new(ReviewReason.TotalsMismatch, $"vat_lines={vatSum} total_vat={totalVat.Value}");
            }
        }
    }
}
