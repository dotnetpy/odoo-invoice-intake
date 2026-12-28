using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using OdooInvoiceIntake.Core.Extraction;

namespace OdooInvoiceIntake.Core.Reading;

/// <summary>
/// A file to read. <see cref="Original"/> is the file as received, used for QR codes and kept as
/// the attachment; <see cref="ForReading"/> is what the readers get (for photos: upright and
/// reduced; for PDFs: the original).
/// </summary>
public sealed record InvoiceDocument(
    ReadOnlyMemory<byte> Original,
    string MediaType,
    ReadOnlyMemory<byte> ForReading,
    string ReadingMediaType)
{
    public const string PdfMediaType = "application/pdf";

    public bool IsPhoto => MediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase);

    /// <summary>A document read as it is, without preparation.</summary>
    public static InvoiceDocument AsIs(ReadOnlyMemory<byte> content, string mediaType) => new(content, mediaType, content, mediaType);
}

/// <summary>What a reader is asked for: the fields still pending, and what is already known.</summary>
public sealed record ReadRequest(InvoiceData Known, ImmutableArray<InvoiceField> Pending);

/// <summary>Why a reader gave no reading.</summary>
public enum ReadFailure
{
    /// <summary>Per-minute limit: try again shortly.</summary>
    RateLimited,

    /// <summary>Daily or monthly quota used up.</summary>
    QuotaExhausted,

    /// <summary>Network error, timeout or server error.</summary>
    Unavailable,

    /// <summary>The service refused the file or answered something unusable. Trying again will not help.</summary>
    Rejected,

    /// <summary>The reader is turned off in the configuration.</summary>
    NotConfigured,
}

/// <summary>A reader's answer: the data it read, or why it could not read.</summary>
public sealed record ReadOutcome
{
    private ReadOutcome(InvoiceData? data, ReadFailure? failure, TimeSpan? retryAfter, string detail)
    {
        Data = data;
        Failure = failure;
        RetryAfter = retryAfter;
        Detail = detail;
    }

    public InvoiceData? Data { get; }

    public ReadFailure? Failure { get; }

    /// <summary>How long the service asked to wait, when it said.</summary>
    public TimeSpan? RetryAfter { get; }

    /// <summary>A technical detail for the logs; never document content.</summary>
    public string Detail { get; }

    [MemberNotNullWhen(true, nameof(Data))]
    [MemberNotNullWhen(false, nameof(Failure))]
    public bool IsRead => Data is not null;

    public static ReadOutcome Read(InvoiceData data) => new(data, null, null, "");

    public static ReadOutcome Failed(ReadFailure failure, string detail, TimeSpan? retryAfter = null) =>
        new(null, failure, retryAfter, detail);
}

/// <summary>Turns a received file into what the readers get.</summary>
public interface IDocumentPreparer
{
    InvoiceDocument Prepare(ReadOnlyMemory<byte> content, string mediaType);
}

/// <summary>Finds the text of QR codes in a document.</summary>
public interface IQrScanner
{
    IReadOnlyList<string> Scan(InvoiceDocument document, CancellationToken cancellationToken);
}

/// <summary>A reading layer: Document Intelligence, Gemini or Groq.</summary>
public interface IInvoiceReader
{
    ExtractionSource Source { get; }

    Task<ReadOutcome> ReadAsync(InvoiceDocument document, ReadRequest request, CancellationToken cancellationToken);
}
