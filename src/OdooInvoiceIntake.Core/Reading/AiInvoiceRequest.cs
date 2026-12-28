using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using OdooInvoiceIntake.Core.Extraction;
using OdooInvoiceIntake.Core.Tax;

namespace OdooInvoiceIntake.Core.Reading;

/// <summary>One VAT line as an AI model writes it: amounts as text, so they never pass through floating point.</summary>
public sealed record AiVatLine(string? Base, string? Vat, string? Rate);

/// <summary>The answer an AI model must give. Fields it cannot read are null.</summary>
public sealed record AiInvoiceAnswer(
    string? SupplierNif,
    string? SupplierName,
    string? BuyerNif,
    string? DocumentNumber,
    string? IssueDate,
    string? Total,
    string? TotalVat,
    IReadOnlyList<AiVatLine>? VatLines,
    string? Currency,
    string? SupplyType);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower)]
[JsonSerializable(typeof(AiInvoiceAnswer))]
[JsonSerializable(typeof(Dictionary<string, string>))]
public sealed partial class AiJsonContext : JsonSerializerContext;

/// <summary>
/// What Gemini and Groq share: the instructions, the answer schema and how the answer becomes
/// invoice data. Both are asked the same thing in the same format, so their readings go through
/// the same checks. A model never decides validation.
/// </summary>
public static class AiInvoiceRequest
{
    /// <summary>
    /// A model's own confidence is not calibrated: filled fields get a fixed value just above the
    /// default threshold, and the fixed validation rules stay the safety net.
    /// </summary>
    public const double AnswerConfidence = 0.85;

    /// <summary>
    /// JSON Schema of <see cref="AiInvoiceAnswer"/>, in the strict form (every property required,
    /// null when unknown, no extra properties) that structured outputs require.
    /// </summary>
    public static JsonElement Schema { get; } = JsonDocument.Parse("""
        {
          "type": "object",
          "properties": {
            "supplier_nif": { "type": ["string", "null"] },
            "supplier_name": { "type": ["string", "null"] },
            "buyer_nif": { "type": ["string", "null"] },
            "document_number": { "type": ["string", "null"] },
            "issue_date": { "type": ["string", "null"], "description": "YYYY-MM-DD" },
            "total": { "type": ["string", "null"] },
            "total_vat": { "type": ["string", "null"] },
            "vat_lines": {
              "type": ["array", "null"],
              "items": {
                "type": "object",
                "properties": {
                  "base": { "type": ["string", "null"] },
                  "vat": { "type": ["string", "null"] },
                  "rate": { "type": ["string", "null"] }
                },
                "required": ["base", "vat", "rate"],
                "additionalProperties": false
              }
            },
            "currency": { "type": ["string", "null"] },
            "supply_type": { "type": ["string", "null"], "enum": ["goods", "services", null] }
          },
          "required": ["supplier_nif", "supplier_name", "buyer_nif", "document_number", "issue_date",
                       "total", "total_vat", "vat_lines", "currency", "supply_type"],
          "additionalProperties": false
        }
        """).RootElement.Clone();

    private static readonly Dictionary<InvoiceField, string> Names = new()
    {
        [InvoiceField.SupplierNif] = "supplier_nif",
        [InvoiceField.SupplierName] = "supplier_name",
        [InvoiceField.BuyerNif] = "buyer_nif",
        [InvoiceField.DocumentNumber] = "document_number",
        [InvoiceField.IssueDate] = "issue_date",
        [InvoiceField.Total] = "total",
        [InvoiceField.TotalVat] = "total_vat",
        [InvoiceField.VatLines] = "vat_lines",
        [InvoiceField.Currency] = "currency",
        [InvoiceField.SupplyType] = "supply_type",
    };

    private static readonly CompositeFormat Instructions = CompositeFormat.Parse("""
        You extract data from Portuguese purchase documents (faturas, recibos, faturas-recibo,
        talões) for bookkeeping.
        Fill ONLY these fields: {0}, plus currency and supply_type. Every other field must be null.
        Leave any field you cannot read with certainty as null; never guess.
        Already known (do not change): {1}.
        Formats: Portuguese NIFs are 9 digits without prefix; foreign VAT ids keep their country
        prefix (e.g. "IE1234567QH"); dates are YYYY-MM-DD; amounts are decimal strings with a dot
        (e.g. "1234.56") in the invoice currency; rates are percentages (e.g. "23"); currency is
        the ISO 4217 code (e.g. "EUR", "GBP"); supply_type is "goods" or "services".
        supplier = the seller or issuer; buyer = the customer. On invoices issued through the tax
        authority's portal ("Portal das Finanças", AT logo), the supplier is the person or company
        identified by the issuer NIF, never "Autoridade Tributária".
        """);

    /// <summary>The instructions for a request: the pending fields, and what is already known.</summary>
    public static string Prompt(ReadRequest request)
    {
        var asked = request.Pending.Where(Names.ContainsKey).Select(f => Names[f]).ToList();
        var known = new Dictionary<string, string>();
        foreach (var (field, name) in Names)
        {
            if (!request.Pending.Contains(field) && KnownValue(request.Known, field) is { } value)
            {
                known[name] = value;
            }
        }

        return string.Format(
            CultureInfo.InvariantCulture,
            Instructions,
            asked.Count > 0 ? string.Join(", ", asked) : "(none)",
            JsonSerializer.Serialize(known, AiJsonContext.Default.DictionaryStringString));
    }

    /// <summary>Parses a model's answer; null when it is not valid JSON of the expected shape.</summary>
    public static AiInvoiceAnswer? ParseAnswer(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize(text, AiJsonContext.Default.AiInvoiceAnswer);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Keeps only the requested, well-formed fields. Currency and goods or services are always kept.</summary>
    public static InvoiceData ToInvoiceData(AiInvoiceAnswer answer, ImmutableArray<InvoiceField> pending, ExtractionSource source)
    {
        var wanted = pending.Append(InvoiceField.Currency).Append(InvoiceField.SupplyType).ToHashSet();

        Extracted<T>? Take<T>(InvoiceField field, T? value)
            where T : class =>
            wanted.Contains(field) && value is not null ? new Extracted<T>(value, source, AnswerConfidence) : null;

        Extracted<T>? TakeValue<T>(InvoiceField field, T? value)
            where T : struct =>
            wanted.Contains(field) && value is { } v ? new Extracted<T>(v, source, AnswerConfidence) : null;

        var currency = answer.Currency?.Trim().ToUpperInvariant();
        return new InvoiceData
        {
            SupplierNif = Take(InvoiceField.SupplierNif, VatId.Canonicalize(answer.SupplierNif)),
            SupplierName = Take(InvoiceField.SupplierName, SupplierName.Clean(answer.SupplierName)),
            BuyerNif = Take(InvoiceField.BuyerNif, string.IsNullOrWhiteSpace(answer.BuyerNif) ? null : Nif.Normalize(answer.BuyerNif)),
            DocumentNumber = Take(InvoiceField.DocumentNumber, string.IsNullOrWhiteSpace(answer.DocumentNumber) ? null : answer.DocumentNumber.Trim()),
            IssueDate = TakeValue(InvoiceField.IssueDate, ParseDate(answer.IssueDate)),
            Total = TakeValue(InvoiceField.Total, Amount(answer.Total)),
            TotalVat = TakeValue(InvoiceField.TotalVat, Amount(answer.TotalVat)),
            VatLines = TakeValue(InvoiceField.VatLines, Lines(answer.VatLines)),
            Currency = Take(InvoiceField.Currency, currency is { Length: 3 } && currency.All(char.IsAsciiLetter) ? currency : null),
            SupplyType = TakeValue(InvoiceField.SupplyType, answer.SupplyType?.Trim().ToLowerInvariant() switch
            {
                "goods" => Extraction.SupplyType.Goods,
                "services" => Extraction.SupplyType.Services,
                _ => (SupplyType?)null,
            }),
        };
    }

    private static string? KnownValue(InvoiceData data, InvoiceField field) => field switch
    {
        InvoiceField.SupplierNif => data.SupplierNif?.Value,
        InvoiceField.SupplierName => data.SupplierName?.Value,
        InvoiceField.BuyerNif => data.BuyerNif?.Value,
        InvoiceField.DocumentNumber => data.DocumentNumber?.Value,
        InvoiceField.IssueDate => data.IssueDate?.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        InvoiceField.Total => data.Total?.Value.ToString(CultureInfo.InvariantCulture),
        InvoiceField.TotalVat => data.TotalVat?.Value.ToString(CultureInfo.InvariantCulture),
        InvoiceField.Currency => data.Currency?.Value,
        _ => null,
    };

    private static DateOnly? ParseDate(string? text) =>
        DateOnly.TryParseExact(text?.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ? date : null;

    private static decimal? Amount(string? text) => Money.TryParse(text, out var amount) ? amount : null;

    private static ImmutableArray<VatLine>? Lines(IReadOnlyList<AiVatLine>? lines)
    {
        if (lines is null || lines.Count == 0)
        {
            return null;
        }

        var parsed = ImmutableArray.CreateBuilder<VatLine>(lines.Count);
        foreach (var line in lines)
        {
            if (Amount(line.Base) is not { } lineBase || Amount(line.Vat) is not { } vat)
            {
                return null;
            }

            parsed.Add(new VatLine(lineBase, vat, Amount(line.Rate)));
        }

        return parsed.MoveToImmutable();
    }
}
