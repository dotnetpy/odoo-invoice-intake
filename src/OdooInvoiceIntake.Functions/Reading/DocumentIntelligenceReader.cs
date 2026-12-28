using System.Collections.Immutable;
using Azure;
using Azure.AI.DocumentIntelligence;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OdooInvoiceIntake.Core;
using OdooInvoiceIntake.Core.Extraction;
using OdooInvoiceIntake.Core.Reading;
using OdooInvoiceIntake.Core.Tax;

namespace OdooInvoiceIntake.Functions.Reading;

/// <summary>
/// Azure AI Document Intelligence: prebuilt-invoice for PDFs, prebuilt-receipt for photos. The
/// client does not retry: a limited or failing call defers the invoice instead of waiting here.
/// </summary>
public sealed partial class DocumentIntelligenceReader(
    DocumentIntelligenceClient client,
    IOptions<DocumentIntelligenceOptions> options,
    ILogger<DocumentIntelligenceReader> logger) : IInvoiceReader
{
    public ExtractionSource Source => ExtractionSource.DocumentIntelligence;

    public async Task<ReadOutcome> ReadAsync(InvoiceDocument document, ReadRequest request, CancellationToken cancellationToken)
    {
        var model = document.IsPhoto ? "prebuilt-receipt" : "prebuilt-invoice";
        var analyze = new AnalyzeDocumentOptions(model, BinaryData.FromBytes(document.ForReading))
        {
            Pages = options.Value.Pages,
        };
        try
        {
            var operation = await client.AnalyzeDocumentAsync(WaitUntil.Completed, analyze, cancellationToken).ConfigureAwait(false);
            return ReadOutcome.Read(DocumentIntelligenceMapping.ToInvoiceData(operation.Value));
        }
        catch (RequestFailedException exception)
        {
            var outcome = Classify(exception);
            LogFailed(logger, model, outcome.Failure, exception.Status);
            return outcome;
        }
    }

    internal static ReadOutcome Classify(RequestFailedException exception)
    {
        var retryAfter = RetryAfter(exception.GetRawResponse());
        return exception.Status switch
        {
            429 => ReadOutcome.Failed(ReadFailure.RateLimited, "HTTP 429", retryAfter),
            403 when exception.Message.Contains("quota", StringComparison.OrdinalIgnoreCase) =>
                ReadOutcome.Failed(ReadFailure.QuotaExhausted, "HTTP 403 quota", retryAfter),
            0 or 408 or >= 500 => ReadOutcome.Failed(ReadFailure.Unavailable, $"HTTP {exception.Status}", retryAfter),
            _ => ReadOutcome.Failed(ReadFailure.Rejected, $"HTTP {exception.Status} {exception.ErrorCode}"),
        };
    }

    private static TimeSpan? RetryAfter(Response? response) =>
        response is not null && response.Headers.TryGetValue("Retry-After", out var value) && int.TryParse(value, out var seconds)
            ? TimeSpan.FromSeconds(seconds)
            : null;

    [LoggerMessage(Level = LogLevel.Warning, Message = "Document Intelligence {Model} gave no reading: {Failure} (HTTP {Status})")]
    private static partial void LogFailed(ILogger logger, string model, ReadFailure? failure, int status);
}

/// <summary>Maps a Document Intelligence result to invoice data, with each field's own confidence.</summary>
public static class DocumentIntelligenceMapping
{
    public static InvoiceData ToInvoiceData(AnalyzeResult result)
    {
        if (result.Documents is not [var document, ..])
        {
            return InvoiceData.Empty;
        }

        IReadOnlyDictionary<string, DocumentField> fields = document.Fields;
        const ExtractionSource source = ExtractionSource.DocumentIntelligence;

        DocumentField? Find(params string[] names) =>
            names.Select(n => fields.GetValueOrDefault(n)).FirstOrDefault(f => f is not null);

        Extracted<T>? Take<T>(DocumentField? field, T? value)
            where T : class =>
            field is not null && value is not null ? new Extracted<T>(value, source, Confidence(field)) : null;

        Extracted<T>? TakeValue<T>(DocumentField? field, T? value)
            where T : struct =>
            field is not null && value is { } v ? new Extracted<T>(v, source, Confidence(field)) : null;

        var supplierNif = Find("VendorTaxId", "MerchantTaxId");
        var supplierName = Find("VendorName", "MerchantName");
        var buyerNif = Find("CustomerTaxId");
        var number = Find("InvoiceId");
        var date = Find("InvoiceDate", "TransactionDate");
        var total = Find("InvoiceTotal", "Total");
        var totalVat = Find("TotalTax");
        var buyer = buyerNif is null ? null : Nif.Normalize(Text(buyerNif));
        var currency = total?.ValueCurrency?.CurrencyCode?.Trim().ToUpperInvariant();

        return new InvoiceData
        {
            SupplierNif = Take(supplierNif, supplierNif is null ? null : VatId.Canonicalize(Text(supplierNif))),
            SupplierName = Take(supplierName, supplierName is null ? null : SupplierName.Clean(Text(supplierName))),
            BuyerNif = Take(buyerNif, buyer is { Length: 9 } && buyer.All(char.IsAsciiDigit) ? buyer : null),
            DocumentNumber = Take(number, number is null || Text(number).Length == 0 ? null : Text(number)),
            IssueDate = TakeValue(date, date?.ValueDate is { } d ? DateOnly.FromDateTime(d.Date) : (DateOnly?)null),
            Total = TakeValue(total, Amount(total)),
            TotalVat = TakeValue(totalVat, Amount(totalVat)),
            Currency = Take(total, string.IsNullOrEmpty(currency) ? null : currency),
            VatLines = VatLines(fields.GetValueOrDefault("TaxDetails")),
        };
    }

    private static Extracted<ImmutableArray<VatLine>>? VatLines(DocumentField? details)
    {
        if (details?.ValueList is not { Count: > 0 } items)
        {
            return null;
        }

        var lines = ImmutableArray.CreateBuilder<VatLine>(items.Count);
        foreach (var item in items)
        {
            var detail = item.ValueDictionary;
            if (detail is null
                || Amount(detail.GetValueOrDefault("NetAmount")) is not { } lineBase
                || Amount(detail.GetValueOrDefault("Amount")) is not { } vat)
            {
                return null;
            }

            lines.Add(new VatLine(lineBase, vat, Rate(detail.GetValueOrDefault("Rate"))));
        }

        return new Extracted<ImmutableArray<VatLine>>(lines.MoveToImmutable(), ExtractionSource.DocumentIntelligence, items.Min(Confidence));
    }

    private static string Text(DocumentField field) => (field.ValueString ?? field.Content ?? "").Trim();

    // The service gives float confidences; three places avoid artefacts such as 0.9300000071.
    private static double Confidence(DocumentField field) => Math.Round(Math.Clamp(field.Confidence ?? 0, 0, 1), 3);

    private static decimal? Amount(DocumentField? field) =>
        (field?.ValueCurrency?.Amount ?? field?.ValueDouble) is { } amount && double.IsFinite(amount)
            ? Money.ToCents((decimal)amount)
            : null;

    private static decimal? Rate(DocumentField? field)
    {
        if (field?.ValueDouble is { } number && double.IsFinite(number))
        {
            var rate = (decimal)number;
            return rate < 1 ? rate * 100 : rate;
        }

        var text = field is null ? "" : Text(field).Replace("%", "", StringComparison.Ordinal);
        return Money.TryParse(text, out var parsed) ? parsed : null;
    }
}
