using System.Globalization;
using OdooInvoiceIntake.Core;
using OdooInvoiceIntake.Core.Extraction;
using OdooInvoiceIntake.Core.Library;
using OdooInvoiceIntake.Core.Processing;
using OdooInvoiceIntake.Core.Reading;
using OdooInvoiceIntake.Core.Validation;

namespace OdooInvoiceIntake.Web.Services;

/// <summary>The interface texts, in English. Numbers and dates keep the Portuguese format of the invoices.</summary>
public static class Texts
{
    public static readonly CultureInfo Culture = CultureInfo.GetCultureInfo("pt-PT");

    public static string Status(InvoiceStatus status) => status switch
    {
        InvoiceStatus.Queued => "Queued",
        InvoiceStatus.Processing => "Reading",
        InvoiceStatus.Posted => "Sent to Odoo",
        InvoiceStatus.NeedsReview => "Needs review",
        InvoiceStatus.Duplicate => "Duplicate",
        InvoiceStatus.Discarded => "Discarded",
        _ => status.ToString(),
    };

    /// <summary>The reason in plain words, and what to do next.</summary>
    public static (string Reason, string NextStep) Reason(ReviewReason reason) => reason switch
    {
        ReviewReason.Unreadable => ("The document could not be read.", "Upload a sharper scan or photo."),
        ReviewReason.MissingSupplier => ("The supplier's name is missing, and the supplier is not in Odoo yet.", "In Review, type the supplier's name and send."),
        ReviewReason.InvalidSupplierNif => ("The supplier's VAT number is invalid or was not found.", "In Review, correct it from the document."),
        ReviewReason.InvalidBuyerNif => ("The buyer's VAT number is invalid.", "Check that the invoice was issued to the company, and correct the number in Review."),
        ReviewReason.MissingDate => ("The invoice date is missing.", "In Review, type the date from the document."),
        ReviewReason.DateInFuture => ("The invoice date is in the future.", "In Review, correct it from the document."),
        ReviewReason.DateTooOld => ("The invoice is too old.", "Check whether it should still be entered; if not, discard it."),
        ReviewReason.MissingTotal => ("The invoice total is missing.", "In Review, type the total from the document."),
        ReviewReason.MissingVat => ("The VAT lines are missing.", "In Review, fill in the VAT lines from the document."),
        ReviewReason.UnknownVatRate => ("A VAT rate has no matching tax in Odoo.", "Correct the rate in Review; if it is right, ask the administrator to check the tax map."),
        ReviewReason.TotalsMismatch => ("The net amounts plus VAT do not add up to the total.", "In Review, correct the net amounts, the VAT or the total from the document."),
        ReviewReason.ConflictingValues => ("The readings gave different values.", "In Review, choose the right value for the marked fields."),
        ReviewReason.ForeignCurrency => ("The invoice is not in euros.", "Enter it in Odoo by hand."),
        ReviewReason.ForeignVatCharged => ("A foreign supplier charged VAT.", "Check how to handle it with accounting."),
        ReviewReason.WaitedTooLong => ("A reading service was unavailable for too long.", "Reprocess it later."),
        ReviewReason.RepeatedFailures => ("The same temporary error happened several times.", "Reprocess it later."),
        ReviewReason.AccountingRejected => ("Odoo refused the draft.", "Correct the data in Review; if it is right, tell the administrator."),
        ReviewReason.AccountingUnauthorized => ("Odoo refused access.", "Ask the administrator to check the Odoo key."),
        ReviewReason.AccountingNotConfigured => ("The connection to Odoo is not configured.", "Ask the administrator to configure Odoo."),
        ReviewReason.TaxSetupMismatch => ("The configured taxes do not match the taxes in Odoo.", "Ask the administrator to check the tax map."),
        ReviewReason.DryRun => ("Dry run: the draft was prepared but not saved in Odoo.", "Nothing to do until live mode is turned on."),
        ReviewReason.ProcessingFailed => ("Processing failed for an unexpected reason.", "Reprocess it; if it happens again, tell the administrator."),
        _ => (reason.ToString(), "Review the invoice."),
    };

    /// <summary>A short name for the reason, for lists and counts.</summary>
    public static string ReasonLabel(ReviewReason reason) => reason switch
    {
        ReviewReason.Unreadable => "Unreadable",
        ReviewReason.MissingSupplier => "No supplier",
        ReviewReason.InvalidSupplierNif => "Invalid supplier VAT number",
        ReviewReason.InvalidBuyerNif => "Invalid buyer VAT number",
        ReviewReason.MissingDate => "No date",
        ReviewReason.DateInFuture => "Date in the future",
        ReviewReason.DateTooOld => "Old invoice",
        ReviewReason.MissingTotal => "No total",
        ReviewReason.MissingVat => "No VAT lines",
        ReviewReason.UnknownVatRate => "VAT rate without a tax",
        ReviewReason.TotalsMismatch => "Totals do not match",
        ReviewReason.ConflictingValues => "Conflicting readings",
        ReviewReason.ForeignCurrency => "Foreign currency",
        ReviewReason.ForeignVatCharged => "Foreign VAT charged",
        ReviewReason.WaitedTooLong => "Waited too long",
        ReviewReason.RepeatedFailures => "Repeated failures",
        ReviewReason.AccountingRejected => "Refused by Odoo",
        ReviewReason.AccountingUnauthorized => "No access to Odoo",
        ReviewReason.AccountingNotConfigured => "Odoo not configured",
        ReviewReason.TaxSetupMismatch => "Tax setup mismatch",
        ReviewReason.DryRun => "Dry run",
        ReviewReason.ProcessingFailed => "Unexpected error",
        _ => reason.ToString(),
    };

    public static string Group(ReportGroup group) => group switch
    {
        ReportGroup.Received => "Received",
        ReportGroup.Posted => "Sent to Odoo",
        ReportGroup.Review => "Needs review",
        ReportGroup.Duplicate => "Duplicates",
        ReportGroup.Waiting => "Waiting",
        ReportGroup.Discarded => "Discarded",
        _ => group.ToString(),
    };

    /// <summary>Why a typed value cannot be used, and how to write it.</summary>
    public static string FieldError(string code) => code switch
    {
        CorrectionParser.Codes.Required => "This field cannot be empty.",
        CorrectionParser.Codes.TooLong => "The text is too long (200 characters at most).",
        CorrectionParser.Codes.InvalidDate => "Invalid date. Use the calendar or the format yyyy-mm-dd.",
        CorrectionParser.Codes.InvalidAmount => "Invalid amount. Type a positive amount, such as 123,45.",
        CorrectionParser.Codes.InvalidCurrency => "Use the 3-letter code, such as EUR.",
        CorrectionParser.Codes.InvalidRate => "Invalid rate. Type a percentage from 0 to 100.",
        CorrectionParser.Codes.InvalidChoice => "Choose goods or services.",
        _ => "Invalid value.",
    };

    public static string Supply(SupplyType supply) => supply switch
    {
        SupplyType.Goods => "Goods",
        SupplyType.Services => "Services",
        _ => supply.ToString(),
    };

    public static string Field(InvoiceField field) => FieldNames.Of(field);

    public static string Source(ExtractionSource source) => source switch
    {
        ExtractionSource.Qr => "AT QR code",
        ExtractionSource.DocumentIntelligence => "Document Intelligence",
        ExtractionSource.Gemini => "Gemini",
        ExtractionSource.Groq => "Groq",
        ExtractionSource.Manual => "Manual correction",
        _ => source.ToString(),
    };

    public static string Attempt(LayerAttempt attempt) => attempt.Result switch
    {
        AttemptResult.Used => "used",
        AttemptResult.Reused => "reused",
        AttemptResult.NotConclusive => "inconclusive",
        AttemptResult.Failed => attempt.Failure switch
        {
            ReadFailure.RateLimited => "rate limited",
            ReadFailure.QuotaExhausted => "quota used up",
            ReadFailure.Unavailable => "unavailable",
            ReadFailure.Rejected => "refused",
            _ => "failed",
        },
        _ => attempt.Result.ToString(),
    };

    public static string Money(decimal? value) => value is { } v ? v.ToString("#,##0.00 €", Culture) : "";

    /// <summary>Turns decimal points between digits into commas: the API sends invariant numbers.</summary>
    public static string DecimalCommas(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return "";
        }

        var chars = text.ToCharArray();
        for (var i = 1; i < chars.Length - 1; i++)
        {
            if (chars[i] == '.' && char.IsAsciiDigit(chars[i - 1]) && char.IsAsciiDigit(chars[i + 1]))
            {
                chars[i] = ',';
            }
        }

        return new string(chars);
    }

    public static string Date(DateOnly? value) => value is { } v ? v.ToString("dd/MM/yyyy", Culture) : "";

    public static string Time(DateTimeOffset value) =>
        TimeZoneInfo.ConvertTime(value, BusinessClock.DisplayZone).ToString("dd/MM/yyyy HH:mm", Culture);

    public static string Size(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => string.Create(Culture, $"{bytes / 1024d:0} KB"),
        _ => string.Create(Culture, $"{bytes / 1024d / 1024d:0.0} MB"),
    };

    public static string Count(int count, string one, string many) =>
        count == 1 ? $"1 {one}" : $"{count.ToString(Culture)} {many}";

    /// <summary>The message for an API error code.</summary>
    public static string Error(string code) => code switch
    {
        "unauthorized" => "Your session has expired. Sign in again.",
        "forbidden" => "You are not allowed to do this. Ask the administrator for the role you need.",
        "offline" => "The server could not be reached. Check your connection and try again.",
        "too_large" => "The file is larger than 20 MB. Make it smaller or scan at a lower resolution.",
        "unsupported_type" => "This file type is not supported. Save it as PDF, JPEG, PNG or WebP and upload it again.",
        "empty" => "The file is empty. Choose the file again.",
        "unknown_folder" or "not_found" => "The item no longer exists. Refresh the page.",
        "not_allowed" => "This action is not possible in the current state. Refresh the page to see it.",
        "changed" => "The item has changed in the meantime. Refresh the page and try again.",
        "invalid" => "The name is not valid. Use up to 120 characters, without / or \\.",
        "not_empty" => "The folder is not empty. Move or discard its contents first.",
        "invalid_period" => "The period is not valid. Choose another period.",
        _ => "Something went wrong. Try again; if it happens again, tell the administrator.",
    };
}
