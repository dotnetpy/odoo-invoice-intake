using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;

namespace OdooInvoiceIntake.Core.Extraction;

/// <summary>The outcome of parsing a QR payload: the code, or why it is not a valid AT code.</summary>
public sealed record AtQrParseResult(AtQrCode? Code, string? Error)
{
    [MemberNotNullWhen(true, nameof(Code))]
    [MemberNotNullWhen(false, nameof(Error))]
    public bool IsValid => Code is not null;
}

/// <summary>
/// The Portuguese Tax Authority (AT) invoice QR code: <c>KEY:value</c> pairs joined by <c>*</c>,
/// as set by Portaria 195/2020. Only text is parsed here; decoding the image is done elsewhere.
/// QR values are deterministic, so every field gets confidence 1.
/// </summary>
public sealed class AtQrCode
{
    private static readonly string[] RequiredKeys = ["A", "B", "D", "F", "G", "H", "N", "O"];
    private static readonly string[] RegionPrefixes = ["I", "J", "K"];
    private static readonly (string Name, string BaseKey, string VatKey)[] RateClasses =
        [("reduced", "3", "4"), ("intermediate", "5", "6"), ("normal", "7", "8")];

    private const string NoTaxRegion = "0";

    private AtQrCode(FrozenDictionary<string, string> fields, ImmutableArray<VatLine> vatLines, DateOnly issueDate, decimal totalVat, decimal total)
    {
        Fields = fields;
        VatLines = vatLines;
        IssueDate = issueDate;
        TotalVat = totalVat;
        Total = total;
    }

    public FrozenDictionary<string, string> Fields { get; }

    /// <summary>
    /// One line per tax region and rate class, plus exempt amounts, non-taxable amounts
    /// (<c>L</c>, zero VAT) and stamp duty (<c>M</c>, zero base).
    /// </summary>
    public ImmutableArray<VatLine> VatLines { get; }

    public string IssuerNif => Fields["A"];

    public string BuyerNif => Fields["B"];

    /// <summary>Document type such as FT, FS or FR.</summary>
    public string DocumentType => Fields["D"];

    public string DocumentId => Fields["G"];

    public string Atcud => Fields["H"];

    public DateOnly IssueDate { get; }

    public decimal TotalVat { get; }

    public decimal Total { get; }

    public static AtQrParseResult Parse(string payload)
    {
        var pairs = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var chunk in payload.Trim().Split('*'))
        {
            var separator = chunk.IndexOf(':', StringComparison.Ordinal);
            if (separator <= 0)
            {
                return Fail($"malformed QR chunk: '{chunk[..Math.Min(chunk.Length, 20)]}'");
            }

            pairs[chunk[..separator].Trim()] = chunk[(separator + 1)..].Trim();
        }

        var missing = RequiredKeys.Where(key => string.IsNullOrEmpty(pairs.GetValueOrDefault(key))).ToList();
        if (missing.Count > 0)
        {
            return Fail($"QR payload missing fields: {string.Join(", ", missing)}");
        }

        if (!DateOnly.TryParseExact(pairs["F"], "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var issueDate))
        {
            return Fail("invalid QR value: F");
        }

        if (!Money.TryParse(pairs["N"], out var totalVat))
        {
            return Fail("invalid QR value: N");
        }

        if (!Money.TryParse(pairs["O"], out var total))
        {
            return Fail("invalid QR value: O");
        }

        var lines = ImmutableArray.CreateBuilder<VatLine>();
        foreach (var prefix in RegionPrefixes)
        {
            var region = pairs.GetValueOrDefault(prefix + "1");
            if (string.IsNullOrEmpty(region) || region == NoTaxRegion)
            {
                continue;
            }

            if (pairs.GetValueOrDefault(prefix + "2") is { Length: > 0 } exemptText)
            {
                if (!Money.TryParse(exemptText, out var exempt))
                {
                    return Fail($"invalid QR value: {prefix}2");
                }

                lines.Add(new VatLine(exempt, 0, Category: $"{region}:exempt"));
            }

            foreach (var (name, baseKey, vatKey) in RateClasses)
            {
                var baseText = pairs.GetValueOrDefault(prefix + baseKey);
                var vatText = pairs.GetValueOrDefault(prefix + vatKey);
                if (string.IsNullOrEmpty(baseText) && string.IsNullOrEmpty(vatText))
                {
                    continue;
                }

                if (!Money.TryParse(string.IsNullOrEmpty(baseText) ? "0" : baseText, out var lineBase)
                    || !Money.TryParse(string.IsNullOrEmpty(vatText) ? "0" : vatText, out var lineVat))
                {
                    return Fail($"invalid QR value: {prefix}{baseKey}/{prefix}{vatKey}");
                }

                lines.Add(new VatLine(lineBase, lineVat, Category: $"{region}:{name}"));
            }
        }

        if (pairs.GetValueOrDefault("L") is { Length: > 0 } nonTaxableText)
        {
            if (!Money.TryParse(nonTaxableText, out var nonTaxable))
            {
                return Fail("invalid QR value: L");
            }

            lines.Add(new VatLine(nonTaxable, 0, Category: "non_taxable"));
        }

        if (pairs.GetValueOrDefault("M") is { Length: > 0 } stampText)
        {
            if (!Money.TryParse(stampText, out var stampDuty))
            {
                return Fail("invalid QR value: M");
            }

            // Stamp duty is a tax: the specification counts it in N (total tax) and O (total).
            lines.Add(new VatLine(0, stampDuty, Category: "stamp_duty"));
        }

        var code = new AtQrCode(pairs.ToFrozenDictionary(StringComparer.Ordinal), lines.ToImmutable(), issueDate, totalVat, total);
        return new AtQrParseResult(code, null);

        static AtQrParseResult Fail(string error) => new(null, error);
    }

    /// <summary>The code as reading-layer output. The QR never carries the supplier's name; AT invoices are in euros.</summary>
    public InvoiceData ToInvoiceData()
    {
        const ExtractionSource qr = ExtractionSource.Qr;
        return new InvoiceData
        {
            SupplierNif = new(IssuerNif, qr),
            BuyerNif = new(BuyerNif, qr),
            DocumentType = new(DocumentType, qr),
            DocumentNumber = new(DocumentId, qr),
            Atcud = new(Atcud, qr),
            IssueDate = new(IssueDate, qr),
            VatLines = new(VatLines, qr),
            TotalVat = new(TotalVat, qr),
            Total = new(Total, qr),
            Currency = new("EUR", qr),
        };
    }
}
