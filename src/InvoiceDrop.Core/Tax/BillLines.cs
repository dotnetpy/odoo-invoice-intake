using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using InvoiceDrop.Core.Extraction;
using InvoiceDrop.Core.Validation;

namespace InvoiceDrop.Core.Tax;

/// <summary>One draft bill line: the taxable amount and the Odoo taxes that apply.</summary>
public sealed record BillLine(string Description, decimal Amount, ImmutableArray<int> TaxIds);

/// <summary>The bill lines, or why they cannot be built.</summary>
public sealed record BillLinesResult(ImmutableArray<BillLine> Lines, ValidationIssue? Issue)
{
    [MemberNotNullWhen(false, nameof(Issue))]
    public bool IsValid => Issue is null;
}

/// <summary>
/// Builds the lines of a draft vendor bill from validated data (amounts in euros). Domestic
/// lines map their rate to a configured tax; intra-EU invoices get one reverse-charge line
/// (goods or services); non-EU invoices get one line with the non-EU tax.
/// </summary>
public static class BillLines
{
    public static BillLinesResult Build(InvoiceData data, TaxMap taxes, SupplyType defaultSupply = SupplyType.Goods)
    {
        switch (data.SupplierRegime)
        {
            case TaxRegime.IntraEu:
                var supply = data.SupplyType?.Value ?? defaultSupply;
                var (tax, label) = supply == SupplyType.Services
                    ? (taxes.IntraEuServices, "serviços")
                    : (taxes.IntraEuGoods, "bens");
                return ForeignLine(data, tax, $"Compra intracomunitária ({label})");
            case TaxRegime.NonEu:
                return ForeignLine(data, taxes.NonEu, "Compra fora da UE");
            default:
                return DomesticLines(data, taxes);
        }
    }

    private static BillLinesResult DomesticLines(InvoiceData data, TaxMap taxes)
    {
        ImmutableArray<VatLine> lines;
        if (data.VatLines is not null)
        {
            lines = data.Lines;
        }
        else if (data.Total is { } total && data.TotalVat is { } totalVat)
        {
            lines = [new VatLine(total.Value - totalVat.Value, totalVat.Value)];
        }
        else
        {
            return Fail(ReviewReason.MissingVat, "no VAT lines or VAT total");
        }

        var built = ImmutableArray.CreateBuilder<BillLine>();
        foreach (var line in lines)
        {
            var description = line.Category.Length > 0 ? $"Compra ({line.Category})" : "Compra";
            if (line.Base == 0 && line.Vat != 0)
            {
                // Stamp duty and similar: a tax without a base, posted as an untaxed line.
                built.Add(new BillLine(description, Money.ToCents(line.Vat), []));
                continue;
            }

            var tax = taxes.DomesticTax(line);
            if (tax is null && line.Vat != 0)
            {
                return Fail(ReviewReason.UnknownVatRate, $"no purchase tax for rate {line.Rate ?? TaxMap.ImpliedRate(line):0.##}");
            }

            built.Add(new BillLine(description, Money.ToCents(line.Base), tax is { } id ? [id] : []));
        }

        return new BillLinesResult(built.ToImmutable(), null);
    }

    private static BillLinesResult ForeignLine(InvoiceData data, int? tax, string description) =>
        (data.Total, tax) switch
        {
            (null, _) => Fail(ReviewReason.MissingTotal, "foreign bill without a total"),
            (_, null) => Fail(ReviewReason.UnknownVatRate, $"no purchase tax configured for: {description}"),
            var (total, id) => new BillLinesResult([new BillLine(description, Money.ToCents(total.Value), [id.Value])], null),
        };

    private static BillLinesResult Fail(ReviewReason reason, string detail) => new([], new ValidationIssue(reason, detail));
}
