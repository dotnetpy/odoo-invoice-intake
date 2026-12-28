using System.Collections.Immutable;
using System.Text.Json.Serialization;
using OdooInvoiceIntake.Core.Extraction;
using OdooInvoiceIntake.Core.Reading;
using OdooInvoiceIntake.Core.Tax;
using OdooInvoiceIntake.Core.Validation;

namespace OdooInvoiceIntake.Core.Processing;

/// <summary>Where an invoice is in its processing.</summary>
public enum InvoiceStatus
{
    /// <summary>Waiting in the queue, for the first time or after a deferral.</summary>
    Queued,

    Processing,

    /// <summary>The draft bill exists in Odoo.</summary>
    Posted,

    /// <summary>A person must look at it; see the issues.</summary>
    NeedsReview,

    /// <summary>The same document was already received or is already in Odoo.</summary>
    Duplicate,

    /// <summary>Set aside by a person.</summary>
    Discarded,
}

/// <summary>One step in an invoice's history.</summary>
public sealed record StatusChange(DateTimeOffset At, InvoiceStatus Status, string Note = "");

/// <summary>A value a person typed in review: what was there before, who changed it and when.</summary>
public sealed record FieldCorrection(InvoiceField Field, string? Before, string After, string? By, DateTimeOffset At);

/// <summary>One call to a reading service, for the quota figures.</summary>
public sealed record ServiceCall(ExtractionSource Source, DateTimeOffset At);

/// <summary>
/// The draft bill prepared for Odoo. Kept on the record, so a dry run shows what would have been
/// written. <see cref="PartnerId"/> is null when the supplier would be created.
/// </summary>
public sealed record BillPlan(
    int? PartnerId,
    string SupplierVatId,
    string? SupplierName,
    string Reference,
    DateOnly InvoiceDate,
    ImmutableArray<BillLine> Lines,
    string Note);

/// <summary>An invoice received by Odoo Invoice Intake, as stored.</summary>
public sealed record InvoiceRecord
{
    public const int CurrentSchema = 1;

    /// <summary>The kind of document, shared by everything in the one storage container.</summary>
    public const string DocumentKind = "invoice";

    public string Kind { get; init; } = DocumentKind;

    public int Schema { get; init; } = CurrentSchema;

    public required string Id { get; init; }

    /// <summary>The file name as uploaded, without folders. It is the name of the Odoo attachment.</summary>
    public required string FileName { get; init; }

    /// <summary>The name shown in the library; starts as the file name and can be renamed.</summary>
    public string Name { get => string.IsNullOrEmpty(field) ? FileName : field; init; } = "";

    /// <summary>The folder holding the invoice; null is the top of the library.</summary>
    public string? FolderId { get; init; }

    /// <summary>The status before the invoice was discarded, to restore it.</summary>
    public InvoiceStatus? StatusBeforeDiscard { get; init; }

    public required string MediaType { get; init; }

    public long Size { get; init; }

    public required string Sha256 { get; init; }

    /// <summary>Where the original is stored; empty for a duplicate that was not stored.</summary>
    public string BlobName { get; init; } = "";

    public string? UploadedBy { get; init; }

    public required DateTimeOffset UploadedAt { get; init; }

    /// <summary>When the current round of processing started: the upload, or the last reprocess.</summary>
    public DateTimeOffset? ProcessingSince { get; init; }

    public InvoiceStatus Status { get; init; } = InvoiceStatus.Queued;

    public DateTimeOffset UpdatedAt { get; init; }

    /// <summary>Temporary failures so far (outages, timeouts). Rate limits and quotas do not count.</summary>
    public int TransientFailures { get; init; }

    public DateTimeOffset? NextAttemptAt { get; init; }

    /// <summary>Readings kept across attempts, so a retry does not pay for the same service twice.</summary>
    public ImmutableArray<LayerReading> Readings { get; init; } = [];

    /// <summary>What each layer did in the last attempt.</summary>
    public ImmutableArray<LayerAttempt> Attempts { get; init; } = [];

    /// <summary>The merged data, with each field's source and confidence.</summary>
    public InvoiceData? Data { get; init; }

    public ImmutableArray<InvoiceField> Conflicts { get; init; } = [];

    /// <summary>Values typed in review. They win over every reading, and processing keeps them.</summary>
    public InvoiceData? Manual { get; init; }

    /// <summary>Every correction made in review, oldest first.</summary>
    public ImmutableArray<FieldCorrection> Corrections { get; init; } = [];

    /// <summary>The layer that completed the reading: the last one used, or manual after a correction.</summary>
    public ExtractionSource? ResolvedBy { get; init; }

    /// <summary>Calls made to reading services for this invoice, across all attempts.</summary>
    public ImmutableArray<ServiceCall> Calls { get; init; } = [];

    /// <summary>Why the invoice needs review; empty otherwise.</summary>
    public ImmutableArray<ValidationIssue> Issues { get; init; } = [];

    /// <summary>The invoice this one repeats, when known.</summary>
    public string? DuplicateOf { get; init; }

    public BillPlan? Plan { get; init; }

    public int? OdooBillId { get; init; }

    public ImmutableArray<StatusChange> History { get; init; } = [];

    /// <summary>No more processing: posted, duplicate, in review or discarded.</summary>
    [JsonIgnore]
    public bool IsSettled => Status is not (InvoiceStatus.Queued or InvoiceStatus.Processing);

    /// <summary>The record moved to a new status, with the change in its history.</summary>
    public InvoiceRecord MoveTo(InvoiceStatus status, DateTimeOffset at, string note = "") => this with
    {
        Status = status,
        UpdatedAt = at,
        History = History.Add(new StatusChange(at, status, note)),
    };
}
