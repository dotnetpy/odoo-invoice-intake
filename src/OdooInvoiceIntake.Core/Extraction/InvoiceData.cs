using System.Collections.Immutable;
using System.Text.Json.Serialization;
using OdooInvoiceIntake.Core.Tax;

namespace OdooInvoiceIntake.Core.Extraction;

/// <summary>Who produced a value.</summary>
public enum ExtractionSource
{
    Qr,
    DocumentIntelligence,
    Gemini,
    Groq,

    /// <summary>Typed by a person when reviewing the invoice.</summary>
    Manual,
}

/// <summary>Goods or services: picks the intra-EU reverse-charge tax.</summary>
public enum SupplyType
{
    Goods,
    Services,
}

/// <summary>The fields a layer can extract, in the order they are merged and reported.</summary>
public enum InvoiceField
{
    SupplierNif,
    SupplierName,
    BuyerNif,
    DocumentType,
    DocumentNumber,
    Atcud,
    IssueDate,
    VatLines,
    TotalVat,
    Total,
    Currency,
    SupplyType,
}

/// <summary>One extracted value with where it came from and how sure the source is (0 to 1).</summary>
public sealed record Extracted<T>(T Value, ExtractionSource Source, double Confidence = 1.0)
{
    public double Confidence { get; init => field = Check(value); } = Check(Confidence);

    private static double Check(double confidence) => confidence is >= 0 and <= 1
        ? confidence
        : throw new ArgumentOutOfRangeException(nameof(confidence), confidence, "Confidence must be between 0 and 1.");
}

/// <summary>
/// Taxable base and VAT for one rate. <see cref="Rate"/> is in percent when known; QR codes give
/// rate classes, not rates. <see cref="Category"/> is a free label such as <c>PT:normal</c>.
/// </summary>
public sealed record VatLine(decimal Base, decimal Vat, decimal? Rate = null, string Category = "");

/// <summary>
/// Everything known about one purchase document. Every field is optional: each layer fills
/// what it can and <see cref="LayerMerge"/> combines them. <see cref="SupplierNif"/> holds a bare
/// Portuguese NIF or a foreign VAT id with its country prefix.
/// </summary>
public sealed record InvoiceData
{
    public static InvoiceData Empty { get; } = new();

    public Extracted<string>? SupplierNif { get; init; }

    public Extracted<string>? SupplierName { get; init; }

    public Extracted<string>? BuyerNif { get; init; }

    public Extracted<string>? DocumentType { get; init; }

    public Extracted<string>? DocumentNumber { get; init; }

    public Extracted<string>? Atcud { get; init; }

    public Extracted<DateOnly>? IssueDate { get; init; }

    public Extracted<ImmutableArray<VatLine>>? VatLines { get; init; }

    public Extracted<decimal>? TotalVat { get; init; }

    public Extracted<decimal>? Total { get; init; }

    /// <summary>ISO 4217 code.</summary>
    public Extracted<string>? Currency { get; init; }

    public Extracted<SupplyType>? SupplyType { get; init; }

    /// <summary>True when no field is known.</summary>
    [JsonIgnore]
    public bool IsEmpty => Enum.GetValues<InvoiceField>().All(name => Confidence(name) is null);

    /// <summary>The VAT lines, or none.</summary>
    [JsonIgnore]
    public ImmutableArray<VatLine> Lines => VatLines?.Value is { IsDefault: false } lines ? lines : [];

    /// <summary>Tax regime from the supplier's VAT id; unknown or name-only suppliers count as domestic.</summary>
    [JsonIgnore]
    public TaxRegime SupplierRegime =>
        VatId.TryParse(SupplierNif?.Value, out var id) ? id.Regime : TaxRegime.Domestic;

    /// <summary>Confidence of a field, or null when it is missing.</summary>
    public double? Confidence(InvoiceField field) => field switch
    {
        InvoiceField.SupplierNif => SupplierNif?.Confidence,
        InvoiceField.SupplierName => SupplierName?.Confidence,
        InvoiceField.BuyerNif => BuyerNif?.Confidence,
        InvoiceField.DocumentType => DocumentType?.Confidence,
        InvoiceField.DocumentNumber => DocumentNumber?.Confidence,
        InvoiceField.Atcud => Atcud?.Confidence,
        InvoiceField.IssueDate => IssueDate?.Confidence,
        InvoiceField.VatLines => VatLines?.Confidence,
        InvoiceField.TotalVat => TotalVat?.Confidence,
        InvoiceField.Total => Total?.Confidence,
        InvoiceField.Currency => Currency?.Confidence,
        InvoiceField.SupplyType => SupplyType?.Confidence,
        _ => throw new ArgumentOutOfRangeException(nameof(field), field, null),
    };
}
