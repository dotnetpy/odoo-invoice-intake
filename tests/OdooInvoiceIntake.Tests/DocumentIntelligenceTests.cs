using System.ClientModel.Primitives;
using Azure;
using Azure.AI.DocumentIntelligence;
using OdooInvoiceIntake.Core.Extraction;
using OdooInvoiceIntake.Core.Reading;
using OdooInvoiceIntake.Functions.Reading;

namespace OdooInvoiceIntake.Tests;

public sealed class DocumentIntelligenceTests
{
    // Shape of an analyzeResult from the REST API (prebuilt-invoice); all values are synthetic.
    private const string InvoiceResult = """
        {
          "apiVersion": "2024-11-30", "modelId": "prebuilt-invoice", "content": "",
          "pages": [], "documents": [{
            "docType": "invoice", "confidence": 0.9, "spans": [],
            "fields": {
              "VendorName": { "type": "string", "valueString": "AT\nAutoridade Tributária", "confidence": 0.9 },
              "VendorTaxId": { "type": "string", "valueString": "PT 501 234 560", "confidence": 0.93 },
              "CustomerTaxId": { "type": "string", "valueString": "509876544", "confidence": 0.7 },
              "InvoiceId": { "type": "string", "valueString": " FT A/1 ", "confidence": 0.88 },
              "InvoiceDate": { "type": "date", "valueDate": "2024-06-01", "confidence": 0.96 },
              "InvoiceTotal": { "type": "currency", "valueCurrency": { "amount": 123.0, "currencyCode": "EUR" }, "confidence": 0.97 },
              "TotalTax": { "type": "currency", "valueCurrency": { "amount": 23.0, "currencyCode": "EUR" }, "confidence": 0.91 },
              "TaxDetails": { "type": "array", "valueArray": [
                { "type": "object", "confidence": 0.8, "valueObject": {
                  "NetAmount": { "type": "currency", "valueCurrency": { "amount": 100.0 } },
                  "Amount": { "type": "currency", "valueCurrency": { "amount": 23.0 } },
                  "Rate": { "type": "number", "valueNumber": 0.23 } } },
                { "type": "object", "confidence": 0.6, "valueObject": {
                  "NetAmount": { "type": "currency", "valueCurrency": { "amount": 10.0 } },
                  "Amount": { "type": "currency", "valueCurrency": { "amount": 0.6 } },
                  "Rate": { "type": "string", "valueString": "6%" } } } ] }
            }
          }]
        }
        """;

    private static AnalyzeResult Result(string json) =>
        ModelReaderWriter.Read<AnalyzeResult>(BinaryData.FromString(json))!;

    [Fact]
    public void Maps_the_invoice_fields_with_their_own_confidence()
    {
        var data = DocumentIntelligenceMapping.ToInvoiceData(Result(InvoiceResult));

        Assert.Equal(new Extracted<string>("501234560", ExtractionSource.DocumentIntelligence, 0.93), data.SupplierNif);
        Assert.Equal("509876544", data.BuyerNif?.Value);
        Assert.Equal("FT A/1", data.DocumentNumber?.Value);
        Assert.Equal(new DateOnly(2024, 6, 1), data.IssueDate?.Value);
        Assert.Equal((123.00m, 0.97), (data.Total?.Value, data.Total?.Confidence));
        Assert.Equal(23.00m, data.TotalVat?.Value);
        Assert.Equal("EUR", data.Currency?.Value);
    }

    [Fact]
    public void The_tax_authority_logo_is_not_the_supplier() =>
        Assert.Null(DocumentIntelligenceMapping.ToInvoiceData(Result(InvoiceResult)).SupplierName);

    [Fact]
    public void Tax_details_become_vat_lines_with_rates_in_percent_and_the_lowest_confidence()
    {
        var lines = DocumentIntelligenceMapping.ToInvoiceData(Result(InvoiceResult)).VatLines;

        Assert.Equal([new VatLine(100.00m, 23.00m, 23m), new VatLine(10.00m, 0.60m, 6m)], lines?.Value);
        Assert.Equal(0.6, lines?.Confidence);
    }

    [Fact]
    public void An_invalid_supplier_vat_id_is_left_out()
    {
        var json = InvoiceResult.Replace("PT 501 234 560", "501234561", StringComparison.Ordinal);
        Assert.Null(DocumentIntelligenceMapping.ToInvoiceData(Result(json)).SupplierNif);
    }

    [Fact]
    public void A_result_without_documents_is_empty() =>
        Assert.True(DocumentIntelligenceMapping.ToInvoiceData(Result("""{"apiVersion":"2024-11-30","modelId":"m","content":"","pages":[],"documents":[]}""")).IsEmpty);

    [Theory]
    [InlineData(429, "Too many requests", ReadFailure.RateLimited)]
    [InlineData(403, "Out of call volume quota for FormRecognizer F0 pricing tier.", ReadFailure.QuotaExhausted)]
    [InlineData(403, "Access denied", ReadFailure.Rejected)]
    [InlineData(503, "Service unavailable", ReadFailure.Unavailable)]
    [InlineData(400, "Invalid content", ReadFailure.Rejected)]
    public void Service_errors_become_failures(int status, string message, ReadFailure failure) =>
        Assert.Equal(failure, DocumentIntelligenceReader.Classify(new RequestFailedException(status, message)).Failure);
}
