using System.Collections.Immutable;
using OdooInvoiceIntake.Core.Extraction;
using OdooInvoiceIntake.Core.Tax;
using OdooInvoiceIntake.Core.Validation;
using OdooInvoiceIntake.Tests.Support;
using static OdooInvoiceIntake.Tests.Support.Field;

namespace OdooInvoiceIntake.Tests;

public sealed class InvoiceValidatorTests
{
    private static readonly DateOnly Today = new(2024, 6, 30);
    private static readonly ValidationSettings Settings = new() { AllowedVatRates = [6m, 13m, 23m] };

    private static readonly InvoiceData Valid = new()
    {
        SupplierNif = Qr("501234560"),
        BuyerNif = Qr("509876544"),
        IssueDate = Qr(new DateOnly(2024, 6, 1)),
        VatLines = Lines(new VatLine(100.00m, 23.00m, 23m)),
        TotalVat = Qr(23.00m),
        Total = Qr(123.00m),
    };

    private static Extracted<ImmutableArray<VatLine>> Lines(params VatLine[] lines) => Qr(lines.ToImmutableArray());

    private static List<ReviewReason> Reasons(InvoiceData data, DateOnly? today = null, ValidationSettings? settings = null) =>
        [.. InvoiceValidator.Validate(data, today ?? Today, settings ?? Settings).Select(issue => issue.Reason)];

    [Fact]
    public void A_valid_invoice_has_no_issues() => Assert.Empty(Reasons(Valid));

    public static TheoryData<InvoiceData, ReviewReason> BrokenRules => new()
    {
        { Valid with { SupplierNif = Qr("501234561") }, ReviewReason.InvalidSupplierNif },
        { Valid with { SupplierNif = null }, ReviewReason.MissingSupplier },
        { Valid with { SupplierNif = Qr("  ") }, ReviewReason.MissingSupplier },
        { Valid with { BuyerNif = Qr("123") }, ReviewReason.InvalidBuyerNif },
        { Valid with { IssueDate = null }, ReviewReason.MissingDate },
        { Valid with { IssueDate = Qr(new DateOnly(2024, 7, 1)) }, ReviewReason.DateInFuture },
        { Valid with { IssueDate = Qr(new DateOnly(2023, 6, 29)) }, ReviewReason.DateTooOld },
        { Valid with { Total = null }, ReviewReason.MissingTotal },
        { Valid with { VatLines = null, TotalVat = null }, ReviewReason.MissingVat },
        { Valid with { Total = Qr(123.03m) }, ReviewReason.TotalsMismatch },
        { Valid with { TotalVat = Qr(23.10m) }, ReviewReason.TotalsMismatch },
        { Valid with { VatLines = Lines(new VatLine(100m, 23m, 21m)) }, ReviewReason.UnknownVatRate },
        { Valid with { Currency = Qr("GBP") }, ReviewReason.ForeignCurrency },
    };

    [Theory]
    [MemberData(nameof(BrokenRules))]
    public void Each_rule_reports_its_reason(InvoiceData data, ReviewReason expected) => Assert.Equal([expected], Reasons(data));

    [Fact]
    public void A_supplier_name_without_a_nif_is_not_enough() =>
        Assert.Equal([ReviewReason.MissingSupplier], Reasons(Valid with { SupplierNif = null, SupplierName = Qr("Loja") }));

    [Fact]
    public void The_oldest_allowed_date_passes() => Assert.Empty(Reasons(Valid with { IssueDate = Qr(new DateOnly(2023, 7, 1)) }));

    [Fact]
    public void Today_passes() => Assert.Empty(Reasons(Valid with { IssueDate = Qr(Today) }));

    [Fact]
    public void A_total_within_tolerance_passes() => Assert.Empty(Reasons(Valid with { Total = Qr(123.02m) }));

    [Fact]
    public void A_missing_or_final_consumer_buyer_nif_is_not_an_error()
    {
        Assert.Empty(Reasons(Valid with { BuyerNif = null }));
        Assert.Empty(Reasons(Valid with { BuyerNif = Qr(Nif.FinalConsumer) }));
    }

    [Fact]
    public void Rates_are_not_checked_without_odoo_rates() =>
        Assert.Empty(Reasons(Valid with { VatLines = Lines(new VatLine(100m, 23m, 21m)) }, settings: new ValidationSettings()));

    [Fact]
    public void A_vat_total_alone_satisfies_the_vat_requirement() => Assert.Empty(Reasons(Valid with { VatLines = null }));

    [Fact]
    public void All_issues_are_reported_together() =>
        Assert.Equal(
            [ReviewReason.MissingSupplier, ReviewReason.MissingDate, ReviewReason.MissingTotal, ReviewReason.MissingVat],
            Reasons(InvoiceData.Empty));

    [Fact]
    public void Synthetic_invoices_validate() =>
        Generators.Invoices.Sample(invoice =>
        {
            var qr = AtQrCode.Parse(invoice.QrPayload());
            Assert.True(qr.IsValid, qr.Error);
            Assert.Empty(Reasons(qr.Code.ToInvoiceData(), today: invoice.IssueDate));
        });

    [Fact]
    public void Lines_and_totals_agree_for_any_synthetic_invoice() =>
        Generators.Invoices.Sample(invoice =>
        {
            var lines = invoice.Bases.Select(b => new VatLine(b.Value, invoice.Vat(b.Key), b.Key));
            Assert.Equal(invoice.Total, InvoiceValidator.SumLines(lines));
        });

    [Fact]
    public void Duplicate_keys_normalize_values()
    {
        var data = Valid with { SupplierNif = Qr("PT501234560"), DocumentNumber = Qr(" ft a/1 "), Atcud = Qr("abc-1") };

        Assert.Equal(
            new DuplicateKeys("sha", new SupplierDocument("501234560", "FT A/1"), "ABC-1"),
            DuplicateKeys.From(data, "sha"));
    }

    [Fact]
    public void Duplicate_keys_use_the_canonical_foreign_vat_id() =>
        Assert.Equal(
            new SupplierDocument("DE123456789", "INV-7"),
            DuplicateKeys.From(Valid with { SupplierNif = Qr("de 123.456.789"), DocumentNumber = Qr("inv-7") }).SupplierDocument);

    [Fact]
    public void Duplicate_keys_skip_unknown_parts() =>
        Assert.Equal(new DuplicateKeys(), DuplicateKeys.From(Valid with { Atcud = Qr("  ") }));

    [Fact]
    public void A_foreign_vat_id_is_a_valid_supplier_and_needs_no_vat() =>
        Assert.Empty(Reasons(Valid with { SupplierNif = Qr("IE1234567QH"), VatLines = null, TotalVat = null }));

    [Fact]
    public void Euros_in_any_case_are_not_a_foreign_currency() => Assert.Empty(Reasons(Valid with { Currency = Qr("eur") }));

    [Fact]
    public void Foreign_vat_charged_is_reported_first()
    {
        var data = Valid with { SupplierNif = Qr("GB123456789"), Total = Qr(1m) };
        Assert.Equal(ReviewReason.ForeignVatCharged, Reasons(data)[0]);
    }

    [Fact]
    public void Foreign_vat_charged_is_seen_in_the_vat_total_alone() =>
        Assert.Equal([ReviewReason.ForeignVatCharged], Reasons(Valid with { SupplierNif = Qr("DE123456789"), VatLines = null }));
}
