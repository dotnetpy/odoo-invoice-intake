using System.Collections.Immutable;
using OdooInvoiceIntake.Core.Extraction;
using OdooInvoiceIntake.Core.Reading;

namespace OdooInvoiceIntake.Tests.Support;

/// <summary>A QR scanner that returns fixed payloads.</summary>
internal sealed class FakeQrScanner(params string[] payloads) : IQrScanner
{
    public IReadOnlyList<string> Scan(InvoiceDocument document, CancellationToken cancellationToken) => payloads;
}

/// <summary>A reader that answers from a queue and records each request.</summary>
internal sealed class FakeReader(ExtractionSource source, params ReadOutcome[] answers) : IInvoiceReader
{
    private readonly Queue<ReadOutcome> _answers = new(answers);

    public ExtractionSource Source => source;

    public List<ReadRequest> Requests { get; } = [];

    public int Calls => Requests.Count;

    public Task<ReadOutcome> ReadAsync(InvoiceDocument document, ReadRequest request, CancellationToken cancellationToken)
    {
        Requests.Add(request);
        return Task.FromResult(_answers.Count > 0 ? _answers.Dequeue() : ReadOutcome.Failed(ReadFailure.Rejected, "no answer left"));
    }
}

internal static class Readings
{
    public static readonly DateOnly Today = new(2024, 6, 30);

    /// <summary>A complete, valid invoice as a reader with the given source and confidence would read it.</summary>
    public static InvoiceData Complete(ExtractionSource source, double confidence = 0.95, string supplierNif = "501234560") => new()
    {
        SupplierNif = new(supplierNif, source, confidence),
        SupplierName = new("Fornecedor Exemplo", source, confidence),
        IssueDate = new(new DateOnly(2024, 6, 1), source, confidence),
        VatLines = new([new VatLine(100.00m, 23.00m, 23m)], source, confidence),
        TotalVat = new(23.00m, source, confidence),
        Total = new(123.00m, source, confidence),
    };

    /// <summary>An AT QR payload for <see cref="Complete"/>.</summary>
    public const string QrPayload =
        "A:501234560*B:999999990*C:PT*D:FT*E:N*F:20240601*G:FT A/1*H:ABCD1234-1*I1:PT*I7:100.00*I8:23.00*N:23.00*O:123.00*Q:abcd*R:9999";

    public static InvoiceDocument Pdf { get; } = InvoiceDocument.AsIs(new byte[] { 0x25, 0x50, 0x44, 0x46 }, InvoiceDocument.PdfMediaType);

    public static InvoiceDocument Photo { get; } = InvoiceDocument.AsIs(new byte[] { 0xFF, 0xD8, 0xFF }, "image/jpeg");

    public static ImmutableArray<Core.Validation.ValidationIssue> Validate(InvoiceData data) =>
        Core.Validation.InvoiceValidator.Validate(data, Today, new Core.Validation.ValidationSettings());
}
