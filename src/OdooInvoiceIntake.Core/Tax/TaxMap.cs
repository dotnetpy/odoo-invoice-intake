using System.Collections.Immutable;
using System.Globalization;
using OdooInvoiceIntake.Core.Extraction;

namespace OdooInvoiceIntake.Core.Tax;

/// <summary>A purchase tax configured in Odoo.</summary>
public sealed record PurchaseTax(int TaxId, string Name, decimal Rate);

/// <summary>
/// Which Odoo purchase tax to use for each case. Portuguese charts hold several taxes per rate
/// (domestic, intra-EU goods and services, regional), so the choice is explicit and never
/// guessed. <see cref="Domestic"/> maps a rate in percent to a tax id; the mainland, Madeira and
/// Azores rates are all distinct.
/// </summary>
public sealed record TaxMap
{
    /// <summary>Accepted gap, in percentage points, between a line's implied rate and a mapped rate.</summary>
    public const decimal RateTolerance = 0.5m;

    public ImmutableDictionary<decimal, int> Domestic { get; init; } = ImmutableDictionary<decimal, int>.Empty;

    public int? IntraEuGoods { get; init; }

    public int? IntraEuServices { get; init; }

    public int? NonEu { get; init; }

    /// <summary>Every tax id referenced, to check against Odoo at startup.</summary>
    public ImmutableHashSet<int> ConfiguredIds =>
        [.. Domestic.Values, .. new[] { IntraEuGoods, IntraEuServices, NonEu }.OfType<int>()];

    /// <summary>Parses the domestic map, such as <c>23:5,13:6,6:7,0:8</c> (rate:tax id).</summary>
    public static bool TryParseDomestic(string? text, out ImmutableDictionary<decimal, int> map, out string? error)
    {
        var builder = ImmutableDictionary.CreateBuilder<decimal, int>();
        foreach (var item in (text ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = item.Split(':', StringSplitOptions.TrimEntries);
            if (parts.Length != 2
                || !decimal.TryParse(parts[0], NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var rate)
                || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var taxId))
            {
                map = ImmutableDictionary<decimal, int>.Empty;
                error = $"Invalid purchase tax map entry '{item}': expected rate:taxId.";
                return false;
            }

            builder[rate] = taxId;
        }

        map = builder.ToImmutable();
        error = null;
        return true;
    }

    /// <summary>
    /// Fallback when nothing is configured: only rates held by exactly one tax. Ambiguous rates are
    /// left out on purpose, so those lines go to review instead of being booked with a guess.
    /// </summary>
    public static TaxMap Unambiguous(IEnumerable<PurchaseTax> taxes) => new()
    {
        Domestic = taxes.GroupBy(tax => tax.Rate)
            .Where(group => group.Count() == 1)
            .ToImmutableDictionary(group => group.Key, group => group.Single().TaxId),
    };

    /// <summary>Tax id for a domestic VAT line, by its explicit or implied rate.</summary>
    public int? DomesticTax(VatLine line)
    {
        if ((line.Rate ?? ImpliedRate(line)) is not { } rate)
        {
            return null;
        }

        var closest = Domestic.Keys
            .Where(r => Math.Abs(r - rate) <= RateTolerance)
            .OrderBy(r => Math.Abs(r - rate))
            .Select(r => (decimal?)r)
            .FirstOrDefault();
        return closest is { } match ? Domestic[match] : null;
    }

    /// <summary>Rate implied by a line's amounts, in percent; null for a zero base.</summary>
    public static decimal? ImpliedRate(VatLine line) => line.Base == 0 ? null : line.Vat / line.Base * 100;
}
