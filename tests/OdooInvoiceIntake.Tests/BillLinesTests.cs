using System.Collections.Immutable;
using OdooInvoiceIntake.Core.Extraction;
using OdooInvoiceIntake.Core.Tax;
using OdooInvoiceIntake.Core.Validation;
using static OdooInvoiceIntake.Tests.Support.Field;

namespace OdooInvoiceIntake.Tests;

public sealed class BillLinesTests
{
    // Shape of a Portuguese chart: several taxes per rate (domestic, intra-EU goods and services).
    private static readonly PurchaseTax[] PortugueseChart =
    [
        new(5, "23%", 23m), new(13, "23% EU G", 23m), new(14, "23% EU S", 23m), new(6, "13%", 13m),
        new(22, "22% MA", 22m), new(8, "0%", 0m), new(12, "0% EX", 0m),
    ];

    private static readonly TaxMap Map = new()
    {
        Domestic = Domestic("23:5,13:6,22:22,0:8"),
        IntraEuGoods = 13,
        IntraEuServices = 14,
        NonEu = 12,
    };

    private static ImmutableDictionary<decimal, int> Domestic(string text)
    {
        Assert.True(TaxMap.TryParseDomestic(text, out var map, out var error), error);
        return map;
    }

    private static Extracted<ImmutableArray<VatLine>> Lines(params VatLine[] lines) => Qr(lines.ToImmutableArray());

    private static ImmutableArray<BillLine> Built(InvoiceData data, TaxMap? taxes = null, SupplyType supply = SupplyType.Goods)
    {
        var result = BillLines.Build(data, taxes ?? Map, supply);
        Assert.True(result.IsValid, result.Issue?.Detail);
        return result.Lines;
    }

    public static TheoryData<VatLine, int?> DomesticCases => new()
    {
        { new VatLine(100m, 23m), 5 },
        { new VatLine(10.01m, 1.30m), 6 }, // 12.99% after rounding
        { new VatLine(100m, 22m), 22 }, // the Madeira rate maps on its own
        { new VatLine(100m, 0m), 8 },
        { new VatLine(100m, 0m, Rate: 13m), 6 },
        { new VatLine(100m, 21m), null },
        { new VatLine(0m, 1m), null },
    };

    [Theory]
    [MemberData(nameof(DomesticCases))]
    public void Domestic_tax_by_rate(VatLine line, int? taxId) => Assert.Equal(taxId, Map.DomesticTax(line));

    [Fact]
    public void Parses_the_map_and_lists_the_configured_ids()
    {
        Assert.Equal(new Dictionary<decimal, int> { [23m] = 5, [13m] = 6, [22m] = 22, [0m] = 8 }, Map.Domestic);
        Assert.Equal([5, 6, 8, 12, 13, 14, 22], Map.ConfiguredIds.Order());
        Assert.Empty(Domestic(" "));
    }

    [Theory]
    [InlineData("23")]
    [InlineData("23:x")]
    [InlineData("a:5")]
    [InlineData("23:5:1")]
    public void Malformed_map_entries_are_rejected(string text)
    {
        Assert.False(TaxMap.TryParseDomestic(text, out var map, out var error));
        Assert.Empty(map);
        Assert.Contains(text, error, StringComparison.Ordinal);
    }

    [Fact]
    public void The_fallback_skips_rates_held_by_several_taxes() =>
        Assert.Equal(new Dictionary<decimal, int> { [13m] = 6, [22m] = 22 }, TaxMap.Unambiguous(PortugueseChart).Domestic);

    [Fact]
    public void The_fallback_maps_every_rate_when_each_has_one_tax() =>
        Assert.Equal(
            new Dictionary<decimal, int> { [6m] = 1, [13m] = 2, [23m] = 3, [0m] = 4 },
            TaxMap.Unambiguous([new(1, "IVA 6%", 6m), new(2, "IVA 13%", 13m), new(3, "IVA 23%", 23m), new(4, "Isento", 0m)]).Domestic);

    [Fact]
    public void The_implied_rate_of_a_zero_base_is_unknown() => Assert.Null(TaxMap.ImpliedRate(new VatLine(0m, 1m)));

    [Fact]
    public void Stamp_duty_is_an_untaxed_line()
    {
        var data = new InvoiceData
        {
            SupplierNif = Qr("501234560"),
            VatLines = Lines(new VatLine(100m, 23m, Category: "PT:normal"), new VatLine(0m, 0.40m, Category: "stamp_duty")),
        };

        Assert.Equal(
            [("Purchase (PT:normal)", 100.00m, "5"), ("Purchase (stamp_duty)", 0.40m, "")],
            Built(data).Select(l => (l.Description, l.Amount, string.Join(',', l.TaxIds))));
    }

    [Fact]
    public void One_domestic_line_from_the_totals()
    {
        var line = Assert.Single(Built(new InvoiceData { Total = Qr(12.30m), TotalVat = Qr(2.30m) }));
        Assert.Equal(("Purchase", 10.00m, 5), (line.Description, line.Amount, line.TaxIds.Single()));
    }

    [Fact]
    public void An_unknown_domestic_rate_goes_to_review()
    {
        var result = BillLines.Build(new InvoiceData { VatLines = Lines(new VatLine(100m, 21m)) }, Map);
        Assert.Equal(ReviewReason.UnknownVatRate, result.Issue?.Reason);
        Assert.Contains("21", result.Issue?.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void An_untaxed_line_without_a_zero_tax_has_no_taxes()
    {
        var taxes = new TaxMap { Domestic = Domestic("23:5") };
        Assert.Empty(Assert.Single(Built(new InvoiceData { VatLines = Lines(new VatLine(5m, 0m)) }, taxes)).TaxIds);
    }

    [Fact]
    public void Missing_amounts_go_to_review() =>
        Assert.Equal(ReviewReason.MissingVat, BillLines.Build(new InvoiceData { Total = Qr(1m) }, Map).Issue?.Reason);

    [Theory]
    [InlineData(SupplyType.Services, SupplyType.Goods, 14, "services")]
    [InlineData(SupplyType.Goods, SupplyType.Services, 13, "goods")]
    [InlineData(null, SupplyType.Services, 14, "services")]
    [InlineData(null, SupplyType.Goods, 13, "goods")]
    public void Intra_eu_purchases_get_one_reverse_charge_line(SupplyType? supply, SupplyType fallback, int tax, string label)
    {
        var data = new InvoiceData
        {
            SupplierNif = Qr("IE1234567QH"),
            Total = Qr(45.90m),
            SupplyType = supply is { } s ? Qr(s) : null,
        };

        var line = Assert.Single(Built(data, supply: fallback));
        Assert.Equal(($"Intra-EU purchase ({label})", 45.90m, tax), (line.Description, line.Amount, line.TaxIds.Single()));
    }

    [Fact]
    public void Non_eu_purchases_get_the_non_eu_tax()
    {
        var line = Assert.Single(Built(new InvoiceData { SupplierNif = Qr("GB123456789"), Total = Qr(80m) }));
        Assert.Equal(("Purchase from outside the EU", 80.00m, 12), (line.Description, line.Amount, line.TaxIds.Single()));
    }

    [Fact]
    public void A_foreign_bill_without_a_configured_tax_or_a_total_goes_to_review()
    {
        var gb = new InvoiceData { SupplierNif = Qr("GB123456789"), Total = Qr(80m) };
        Assert.Equal(ReviewReason.UnknownVatRate, BillLines.Build(gb, new TaxMap { Domestic = Domestic("23:5") }).Issue?.Reason);
        Assert.Equal(ReviewReason.MissingTotal, BillLines.Build(gb with { Total = null }, Map).Issue?.Reason);
    }
}
