using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using OdooInvoiceIntake.Core.Extraction;
using OdooInvoiceIntake.Core.Processing;
using OdooInvoiceIntake.Core.Reading;
using OdooInvoiceIntake.Core.Validation;

namespace OdooInvoiceIntake.Core.Library;

/// <summary>An invoice as the library lists it.</summary>
public sealed record InvoiceSummary(
    string Id,
    string Name,
    string? FolderId,
    InvoiceStatus Status,
    string MediaType,
    long Size,
    DateTimeOffset UploadedAt,
    DateTimeOffset UpdatedAt,
    string? UploadedBy,
    string? SupplierName,
    string? SupplierNif,
    string? DocumentNumber,
    DateOnly? IssueDate,
    decimal? Total,
    ImmutableArray<ReviewReason> Reasons,
    int? OdooBillId,
    string? DuplicateOf,
    bool HasOriginal,
    ExtractionSource? ResolvedBy = null)
{
    /// <summary>In review or a duplicate, with its original stored, so it can be corrected and read again.</summary>
    public bool CanReview => Status is InvoiceStatus.NeedsReview or InvoiceStatus.Duplicate && HasOriginal;

    /// <summary>Still being read or waiting for a service.</summary>
    public bool InProgress => Status is InvoiceStatus.Queued or InvoiceStatus.Processing;

    public static InvoiceSummary From(InvoiceRecord record) => new(
        record.Id,
        record.Name,
        record.FolderId,
        record.Status,
        record.MediaType,
        record.Size,
        record.UploadedAt,
        record.UpdatedAt,
        record.UploadedBy,
        record.Data?.SupplierName?.Value ?? record.Plan?.SupplierName,
        record.Data?.SupplierNif?.Value,
        record.Data?.DocumentNumber?.Value,
        record.Data?.IssueDate?.Value,
        record.Data?.Total?.Value,
        [.. record.Issues.Select(i => i.Reason).Distinct()],
        record.OdooBillId,
        record.DuplicateOf,
        record.BlobName.Length > 0,
        record.ResolvedBy);
}

/// <summary>One field as read: the value as text, where it came from and how sure the source was.</summary>
public sealed record FieldValue(InvoiceField Field, string? Value, ExtractionSource? Source, double? Confidence);

/// <summary>Everything about one invoice, for the details pane and the review.</summary>
public sealed record InvoiceDetail(
    InvoiceSummary Summary,
    ImmutableArray<FieldValue> Fields,
    ImmutableArray<InvoiceField> Conflicts,
    ImmutableArray<ValidationIssue> Issues,
    ImmutableArray<LayerAttempt> Attempts,
    ImmutableArray<StatusChange> History,
    BillPlan? Plan,
    DateTimeOffset? NextAttemptAt,
    ImmutableArray<FieldCorrection> Corrections,
    ExtractionSource? ResolvedBy,
    ImmutableArray<VatLine> VatLines = default)
{
    /// <summary>
    /// Corrections can be made while the invoice waits for review and its original is stored: a
    /// duplicate refused at upload keeps no file to read again.
    /// </summary>
    public bool CanCorrect => Summary.CanReview;

    public static InvoiceDetail From(InvoiceRecord record)
    {
        var data = record.Data ?? InvoiceData.Empty;
        return new InvoiceDetail(
            InvoiceSummary.From(record),
            [.. Enum.GetValues<InvoiceField>().Select(field => Describe(data, field))],
            record.Conflicts,
            record.Issues,
            record.Attempts,
            record.History,
            record.Plan,
            record.NextAttemptAt,
            record.Corrections,
            record.ResolvedBy,
            data.Lines);
    }

    /// <summary>One field as text, with its source: dates as yyyy-MM-dd, amounts with a point.</summary>
    public static FieldValue Describe(InvoiceData data, InvoiceField field)
    {
        static FieldValue Of<T>(InvoiceField field, Extracted<T>? value, Func<T, string> text) =>
            value is null ? new(field, null, null, null) : new(field, text(value.Value), value.Source, value.Confidence);

        var invariant = CultureInfo.InvariantCulture;
        return field switch
        {
            InvoiceField.SupplierNif => Of(field, data.SupplierNif, v => v),
            InvoiceField.SupplierName => Of(field, data.SupplierName, v => v),
            InvoiceField.BuyerNif => Of(field, data.BuyerNif, v => v),
            InvoiceField.DocumentType => Of(field, data.DocumentType, v => v),
            InvoiceField.DocumentNumber => Of(field, data.DocumentNumber, v => v),
            InvoiceField.Atcud => Of(field, data.Atcud, v => v),
            InvoiceField.IssueDate => Of(field, data.IssueDate, v => v.ToString("yyyy-MM-dd", invariant)),
            InvoiceField.VatLines => Of(field, data.VatLines, v => string.Join("; ", v.Select(l =>
                string.Create(invariant, $"{l.Base:0.00} + {l.Vat:0.00}{(l.Rate is { } r ? $" ({r:0.##}%)" : "")}")))),
            InvoiceField.TotalVat => Of(field, data.TotalVat, v => v.ToString("0.00", invariant)),
            InvoiceField.Total => Of(field, data.Total, v => v.ToString("0.00", invariant)),
            InvoiceField.Currency => Of(field, data.Currency, v => v),
            InvoiceField.SupplyType => Of(field, data.SupplyType, v => v.ToString()),
            _ => new(field, null, null, null),
        };
    }
}

public sealed record FolderInfo(string Id, string Name, string? ParentId)
{
    public static FolderInfo From(Folder folder) => new(folder.Id, folder.Name, folder.ParentId);
}

/// <summary>The numbers the menu shows.</summary>
public sealed record LibraryCounts(int Review, int InProgress, int Recycle, int Posted, int Duplicate)
{
    public static LibraryCounts From(StatusCounts counts) => new(
        counts[InvoiceStatus.NeedsReview],
        counts[InvoiceStatus.Queued] + counts[InvoiceStatus.Processing],
        counts[InvoiceStatus.Discarded],
        counts[InvoiceStatus.Posted],
        counts[InvoiceStatus.Duplicate]);
}

/// <summary>The signed-in user, as the API sees them.</summary>
public sealed record CallerInfo(string Name, ImmutableArray<string> Roles)
{
    public bool IsAdmin => Roles.Contains("Admin");
}

public sealed record UploadAnswer(string Id, InvoiceStatus Status, string? DuplicateOf);

/// <summary>A machine-readable error code the site turns into a message.</summary>
public sealed record ApiError(string Error);

public sealed record RenameRequest(string Name);

/// <summary>Several invoices at once; <see cref="FolderId"/> is the target of a move (null: top of the library).</summary>
public sealed record BatchRequest(ImmutableArray<string> Ids, string? FolderId = null);

public sealed record BatchAnswer(ImmutableArray<BatchItemResult> Results);

public sealed record BatchItemResult(string Id, LibraryResult Result);

public sealed record FolderRequest(string? Name, string? ParentId = null, bool Move = false);

/// <summary>The JSON of the API, shared by the Functions and the site, without reflection.</summary>
[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, UseStringEnumConverter = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(InvoiceSummary))]
[JsonSerializable(typeof(ImmutableArray<InvoiceSummary>))]
[JsonSerializable(typeof(InvoiceDetail))]
[JsonSerializable(typeof(FolderInfo))]
[JsonSerializable(typeof(ImmutableArray<FolderInfo>))]
[JsonSerializable(typeof(LibraryCounts))]
[JsonSerializable(typeof(UploadAnswer))]
[JsonSerializable(typeof(ApiError))]
[JsonSerializable(typeof(RenameRequest))]
[JsonSerializable(typeof(BatchRequest))]
[JsonSerializable(typeof(BatchAnswer))]
[JsonSerializable(typeof(FolderRequest))]
[JsonSerializable(typeof(CorrectionRequest))]
[JsonSerializable(typeof(CorrectionAnswer))]
[JsonSerializable(typeof(DashboardReport))]
[JsonSerializable(typeof(CallerInfo))]
public sealed partial class ApiJsonContext : JsonSerializerContext;
