using System.Collections.Immutable;
using System.Globalization;
using OdooInvoiceIntake.Core;
using OdooInvoiceIntake.Core.Extraction;
using OdooInvoiceIntake.Core.Tax;

namespace OdooInvoiceIntake.Tests.Support;

/// <summary>A fake invoice for mainland Portugal. Nothing here is real data.</summary>
internal sealed record SyntheticInvoice(
    string SupplierNif,
    string BuyerNif,
    DateOnly IssueDate,
    ImmutableSortedDictionary<decimal, decimal> Bases,
    string DocumentId = "FT A/1",
    string Atcud = "ABCD1234-1")
{
    private static readonly Dictionary<decimal, (string Base, string Vat)> RateClass = new()
    {
        [6m] = ("3", "4"),
        [13m] = ("5", "6"),
        [23m] = ("7", "8"),
    };

    public decimal Vat(decimal rate) => Money.ToCents(Bases[rate] * rate / 100);

    public decimal TotalVat => Bases.Keys.Sum(Vat);

    public decimal Total => Bases.Values.Sum() + TotalVat;

    public string QrPayload()
    {
        var parts = new List<string>
        {
            $"A:{SupplierNif}", $"B:{BuyerNif}", "C:PT", "D:FT", "E:N",
            $"F:{IssueDate.ToString("yyyyMMdd", CultureInfo.InvariantCulture)}",
            $"G:{DocumentId}", $"H:{Atcud}", "I1:PT",
        };
        foreach (var (rate, amount) in Bases)
        {
            var (baseKey, vatKey) = RateClass[rate];
            parts.Add($"I{baseKey}:{Format(amount)}");
            parts.Add($"I{vatKey}:{Format(Vat(rate))}");
        }

        parts.AddRange([$"N:{Format(TotalVat)}", $"O:{Format(Total)}", "Q:abcd", "R:9999"]);
        return string.Join('*', parts);
    }

    private static string Format(decimal amount) => amount.ToString("0.00", CultureInfo.InvariantCulture);
}

internal static class Generators
{
    public static readonly string[] CompanyPrefixes = ["5", "6", "90", "99"];

    /// <summary>A valid NIF with the given prefix, built from 8 random digits.</summary>
    public static string MakeNif(string prefix, IEnumerable<int> digits)
    {
        var body = prefix + string.Concat(digits.Take(8 - prefix.Length));
        return body + Nif.CheckDigit(body);
    }

    public static Gen<string> Nifs(IReadOnlyList<string>? prefixes = null) =>
        Gen.Select(Gen.OneOf([.. prefixes ?? CompanyPrefixes]), Gen.Int[0, 9].Array[8], MakeNif);

    /// <summary>Amounts from 0.01 to 100,000.00.</summary>
    public static Gen<decimal> Amounts { get; } = Gen.Long[1, 10_000_000].Select(cents => cents / 100m);

    public static Gen<SyntheticInvoice> Invoices { get; } =
        Gen.Select(
            Nifs(),
            Nifs(),
            Gen.Int[0, 3652].Select(days => new DateOnly(2021, 1, 1).AddDays(days)),
            Gen.Int[1, 7],
            Amounts.Array[3],
            (supplier, buyer, date, mask, amounts) =>
            {
                decimal[] rates = [6m, 13m, 23m];
                var bases = rates.Index()
                    .Where(item => (mask & (1 << item.Index)) != 0)
                    .ToImmutableSortedDictionary(item => item.Item, item => amounts[item.Index]);
                return new SyntheticInvoice(supplier, buyer, date, bases);
            });
}

/// <summary>Shorthands for building test data.</summary>
internal static class Field
{
    public static Extracted<T> Qr<T>(T value) => new(value, ExtractionSource.Qr);

    public static Extracted<T> From<T>(T value, ExtractionSource source, double confidence) => new(value, source, confidence);
}
