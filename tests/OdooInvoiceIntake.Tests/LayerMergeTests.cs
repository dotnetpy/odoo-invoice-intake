using OdooInvoiceIntake.Core.Extraction;
using static OdooInvoiceIntake.Tests.Support.Field;

namespace OdooInvoiceIntake.Tests;

public sealed class LayerMergeTests
{
    private const ExtractionSource DocIntel = ExtractionSource.DocumentIntelligence;
    private const ExtractionSource Gemini = ExtractionSource.Gemini;

    private static MergeResult Merge(params InvoiceData[] layers) => LayerMerge.Merge(layers);

    [Fact]
    public void The_first_trusted_layer_wins()
    {
        var result = Merge(new() { Total = Qr(10.00m) }, new() { Total = From(10.00m, Gemini, 0.9) });

        Assert.Equal(ExtractionSource.Qr, result.Data.Total?.Source);
        Assert.False(result.HasConflicts);
    }

    [Fact]
    public void A_later_layer_fills_missing_fields()
    {
        var merged = Merge(new() { Total = Qr(10.00m) }, new() { SupplierName = From("Loja", DocIntel, 0.95) }).Data;

        Assert.NotNull(merged.Total);
        Assert.Equal(DocIntel, merged.SupplierName?.Source);
    }

    [Fact]
    public void A_trusted_value_replaces_a_doubtful_earlier_one() =>
        Assert.Equal(
            From("Loja", Gemini, 0.85),
            Merge(new() { SupplierName = From("L0ja", DocIntel, 0.4) }, new() { SupplierName = From("Loja", Gemini, 0.85) }).Data.SupplierName);

    [Fact]
    public void The_most_confident_doubtful_value_is_kept_when_none_is_trusted() =>
        Assert.Equal(
            "B",
            Merge(new() { SupplierName = From("A", DocIntel, 0.3) }, new() { SupplierName = From("B", Gemini, 0.5) }).Data.SupplierName?.Value);

    [Fact]
    public void Trusted_critical_values_that_disagree_are_conflicts() =>
        Assert.Equal(
            [InvoiceField.Total],
            Merge(new() { Total = Qr(10.00m) }, new() { Total = From(100.00m, DocIntel, 0.95) }).Conflicts);

    [Fact]
    public void Equivalent_values_are_not_conflicts()
    {
        var result = Merge(
            new() { SupplierNif = Qr("501234560"), Total = Qr(10.00m) },
            new() { SupplierNif = From("PT 501234560", DocIntel, 0.9), Total = From(10.0m, DocIntel, 0.9) });

        Assert.False(result.HasConflicts);
    }

    [Fact]
    public void A_doubtful_disagreement_is_not_a_conflict() =>
        Assert.False(Merge(new() { Total = Qr(10.00m) }, new() { Total = From(11.00m, Gemini, 0.5) }).HasConflicts);

    [Fact]
    public void A_non_critical_disagreement_is_not_a_conflict() =>
        Assert.False(Merge(new() { SupplierName = From("Loja A", DocIntel, 0.9) }, new() { SupplierName = From("Loja B", Gemini, 0.9) }).HasConflicts);

    [Fact]
    public void Dates_and_vat_totals_that_disagree_are_conflicts() =>
        Assert.Equal(
            [InvoiceField.IssueDate, InvoiceField.TotalVat],
            Merge(
                new() { IssueDate = Qr(new DateOnly(2024, 1, 1)), TotalVat = Qr(2.30m) },
                new() { IssueDate = From(new DateOnly(2024, 1, 2), DocIntel, 0.9), TotalVat = From(2.31m, DocIntel, 0.9) }).Conflicts);

    [Fact]
    public void Supplier_nifs_that_disagree_are_conflicts() =>
        Assert.Equal(
            [InvoiceField.SupplierNif],
            Merge(new() { SupplierNif = Qr("501234560") }, new() { SupplierNif = From("509876544", Gemini, 0.9) }).Conflicts);

    [Fact]
    public void Empty_data_escalates_the_required_fields() =>
        Assert.Equal(
            [InvoiceField.SupplierNif, InvoiceField.IssueDate, InvoiceField.Total, InvoiceField.TotalVat],
            LayerMerge.PendingFields(InvoiceData.Empty));

    [Fact]
    public void A_supplier_name_does_not_replace_the_nif() =>
        Assert.Contains(InvoiceField.SupplierNif, LayerMerge.PendingFields(new InvoiceData { SupplierName = Qr("Loja") }));

    [Fact]
    public void Complete_trusted_data_needs_no_escalation() =>
        Assert.Empty(LayerMerge.PendingFields(new InvoiceData
        {
            SupplierNif = Qr("501234560"),
            IssueDate = Qr(new DateOnly(2024, 1, 1)),
            VatLines = Qr<System.Collections.Immutable.ImmutableArray<VatLine>>([new VatLine(10m, 2.30m)]),
            Total = Qr(12.30m),
        }));

    [Fact]
    public void Doubtful_fields_escalate() =>
        Assert.Equal(
            [InvoiceField.SupplierName, InvoiceField.Total],
            LayerMerge.PendingFields(new InvoiceData
            {
                SupplierNif = Qr("501234560"),
                SupplierName = From("Loja", DocIntel, 0.5),
                IssueDate = Qr(new DateOnly(2024, 1, 1)),
                TotalVat = Qr(2.30m),
                Total = From(12.30m, DocIntel, 0.7),
            }));
}
