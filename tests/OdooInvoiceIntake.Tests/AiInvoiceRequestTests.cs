using System.Collections.Immutable;
using System.Text.Json;
using OdooInvoiceIntake.Core.Extraction;
using OdooInvoiceIntake.Core.Reading;
using OdooInvoiceIntake.Tests.Support;
using static OdooInvoiceIntake.Tests.Support.Field;

namespace OdooInvoiceIntake.Tests;

public sealed class AiInvoiceRequestTests
{
    private static readonly ImmutableArray<InvoiceField> All = [.. Enum.GetValues<InvoiceField>()];

    private static AiInvoiceAnswer Answer(
        string? supplierNif = "PT 501 234 560",
        string? supplierName = "Fornecedor  Exemplo",
        string? total = "123.00",
        string? totalVat = "23.00",
        IReadOnlyList<AiVatLine>? lines = null,
        string? currency = "eur",
        string? supplyType = "services",
        string? date = "2024-06-01") =>
        new(supplierNif, supplierName, "509876544", " FT A/1 ", date, total, totalVat, lines ?? [new("100.00", "23.00", "23")], currency, supplyType);

    [Fact]
    public void The_prompt_asks_only_for_pending_fields_and_gives_the_known_ones()
    {
        var known = new InvoiceData { SupplierNif = Qr("501234560"), Total = Qr(123.00m), IssueDate = Qr(new DateOnly(2024, 6, 1)) };
        var prompt = AiInvoiceRequest.Prompt(new ReadRequest(known, [InvoiceField.SupplierName, InvoiceField.Total]));

        Assert.Contains("Fill ONLY these fields: supplier_name, total, plus currency", prompt, StringComparison.Ordinal);
        Assert.Contains("\"supplier_nif\":\"501234560\"", prompt, StringComparison.Ordinal);
        Assert.Contains("\"issue_date\":\"2024-06-01\"", prompt, StringComparison.Ordinal);
        Assert.DoesNotContain("\"total\":", prompt, StringComparison.Ordinal);
    }

    [Fact]
    public void The_schema_is_strict()
    {
        var schema = AiInvoiceRequest.Schema;
        var properties = schema.GetProperty("properties").EnumerateObject().Select(p => p.Name).Order();
        var required = schema.GetProperty("required").EnumerateArray().Select(e => e.GetString()).Order();

        Assert.Equal(properties, required);
        Assert.False(schema.GetProperty("additionalProperties").GetBoolean());
        Assert.All(schema.GetProperty("properties").EnumerateObject(), p => Assert.Contains("null", p.Value.GetProperty("type").ToString(), StringComparison.Ordinal));
    }

    [Fact]
    public void An_answer_parses_from_snake_case_json()
    {
        var json = JsonSerializer.Serialize(Answer(), AiJsonContext.Default.AiInvoiceAnswer);
        Assert.Contains("\"supplier_nif\"", json, StringComparison.Ordinal);
        Assert.Equal("123.00", AiInvoiceRequest.ParseAnswer(json)?.Total);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("[1, 2]")]
    public void An_unusable_answer_is_null(string? text) => Assert.Null(AiInvoiceRequest.ParseAnswer(text));

    [Fact]
    public void Answers_are_normalized_and_get_a_fixed_confidence()
    {
        var data = AiInvoiceRequest.ToInvoiceData(Answer(), All, ExtractionSource.Gemini);

        Assert.Equal(Field.From("501234560", ExtractionSource.Gemini, AiInvoiceRequest.AnswerConfidence), data.SupplierNif);
        Assert.Equal("Fornecedor Exemplo", data.SupplierName?.Value);
        Assert.Equal("FT A/1", data.DocumentNumber?.Value);
        Assert.Equal(new DateOnly(2024, 6, 1), data.IssueDate?.Value);
        Assert.Equal(123.00m, data.Total?.Value);
        Assert.Equal([new VatLine(100.00m, 23.00m, 23m)], data.Lines);
        Assert.Equal("EUR", data.Currency?.Value);
        Assert.Equal(SupplyType.Services, data.SupplyType?.Value);
    }

    [Fact]
    public void Only_requested_fields_are_kept_plus_currency_and_supply_type()
    {
        var data = AiInvoiceRequest.ToInvoiceData(Answer(), [InvoiceField.Total], ExtractionSource.Groq);

        Assert.Equal(123.00m, data.Total?.Value);
        Assert.Null(data.SupplierNif);
        Assert.Null(data.VatLines);
        Assert.NotNull(data.Currency);
        Assert.NotNull(data.SupplyType);
    }

    [Fact]
    public void Malformed_values_are_dropped_and_never_guessed()
    {
        var data = AiInvoiceRequest.ToInvoiceData(
            Answer(supplierNif: "501234561", supplierName: "Autoridade Tributária e Aduaneira", total: "cento e vinte", totalVat: "-1",
                lines: [new("100.00", "23.00", "23"), new("x", "1.00", null)], currency: "euros", supplyType: "both", date: "01/06/2024"),
            All,
            ExtractionSource.Gemini);

        Assert.Null(data.SupplierNif);
        Assert.Null(data.SupplierName);
        Assert.Null(data.Total);
        Assert.Null(data.TotalVat);
        Assert.Null(data.VatLines);
        Assert.Null(data.Currency);
        Assert.Null(data.SupplyType);
        Assert.Null(data.IssueDate);
    }

    [Fact]
    public void Foreign_vat_ids_keep_their_prefix() =>
        Assert.Equal("IE1234567QH", AiInvoiceRequest.ToInvoiceData(Answer(supplierNif: "ie 1234567qh"), All, ExtractionSource.Gemini).SupplierNif?.Value);
}
