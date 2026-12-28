using OdooInvoiceIntake.Core.Extraction;
using OdooInvoiceIntake.Core.Validation;
using OdooInvoiceIntake.Tests.Support;

namespace OdooInvoiceIntake.Tests;

public sealed class AtQrCodeTests
{
    private const string Supplier = "501234560";
    private const string Buyer = "509876544";

    private static string Payload(params (string Key, string Value)[] overrides)
    {
        var fields = new List<KeyValuePair<string, string>>
        {
            new("A", Supplier), new("B", Buyer), new("C", "PT"), new("D", "FT"), new("E", "N"),
            new("F", "20240131"), new("G", "FT A/12"), new("H", "ABCD1234-12"), new("I1", "PT"),
            new("I7", "100.00"), new("I8", "23.00"), new("N", "23.00"), new("O", "123.00"),
            new("Q", "abcd"), new("R", "9999"),
        };
        foreach (var (key, value) in overrides)
        {
            var index = fields.FindIndex(f => f.Key == key);
            if (index >= 0)
            {
                fields[index] = new(key, value);
            }
            else
            {
                fields.Insert(fields.FindIndex(f => f.Key == "N"), new(key, value));
            }
        }

        return string.Join('*', fields.Where(f => f.Value.Length > 0).Select(f => $"{f.Key}:{f.Value}"));
    }

    private static AtQrCode Parsed(string payload)
    {
        var result = AtQrCode.Parse(payload);
        Assert.True(result.IsValid, result.Error);
        return result.Code;
    }

    [Fact]
    public void Parses_the_core_fields()
    {
        var qr = Parsed(Payload());

        Assert.Equal(Supplier, qr.IssuerNif);
        Assert.Equal(Buyer, qr.BuyerNif);
        Assert.Equal("FT", qr.DocumentType);
        Assert.Equal("FT A/12", qr.DocumentId);
        Assert.Equal("ABCD1234-12", qr.Atcud);
        Assert.Equal(new DateOnly(2024, 1, 31), qr.IssueDate);
        Assert.Equal(123.00m, qr.Total);
        Assert.Equal(23.00m, qr.TotalVat);
    }

    [Fact]
    public void Builds_one_line_per_rate_class_and_region()
    {
        var qr = Parsed(Payload(("I2", "5.00"), ("I3", "10.00"), ("I4", "0.60"), ("J1", "PT-AC"), ("J7", "20.00"), ("J8", "3.20")));

        Assert.Equal(["PT:exempt", "PT:reduced", "PT:normal", "PT-AC:normal"], qr.VatLines.Select(l => l.Category));
    }

    [Fact]
    public void Non_taxable_amounts_and_stamp_duty_become_lines()
    {
        var qr = Parsed(Payload(("L", "7.00"), ("M", "0.40")));
        var extra = qr.VatLines.ToDictionary(l => l.Category);

        Assert.Equal(new VatLine(7.00m, 0, Category: "non_taxable"), extra["non_taxable"]);
        Assert.Equal(new VatLine(0, 0.40m, Category: "stamp_duty"), extra["stamp_duty"]);
    }

    [Fact]
    public void Region_zero_means_no_vat_lines() =>
        Assert.Empty(Parsed(Payload(("I1", "0"), ("I7", ""), ("I8", ""), ("N", "0.00"), ("O", "10.00"))).VatLines);

    [Theory]
    [InlineData("A")]
    [InlineData("B")]
    [InlineData("D")]
    [InlineData("F")]
    [InlineData("G")]
    [InlineData("H")]
    [InlineData("N")]
    [InlineData("O")]
    public void A_missing_mandatory_field_is_rejected(string key)
    {
        var result = AtQrCode.Parse(Payload((key, "")));
        Assert.False(result.IsValid);
        Assert.Contains($"missing fields: {key}", result.Error, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("not a qr")]
    [InlineData("A:1*broken")]
    [InlineData("*A:1")]
    [InlineData("")]
    public void Malformed_chunks_are_rejected(string raw) =>
        Assert.StartsWith("malformed", AtQrCode.Parse(raw).Error, StringComparison.Ordinal);

    [Theory]
    [InlineData("F", "20241345")]
    [InlineData("O", "abc")]
    [InlineData("N", "-1")]
    [InlineData("I7", "x")]
    [InlineData("I2", "x")]
    [InlineData("L", "x")]
    [InlineData("M", "x")]
    public void Invalid_values_are_rejected(string key, string value) =>
        Assert.StartsWith("invalid QR value", AtQrCode.Parse(Payload((key, value))).Error, StringComparison.Ordinal);

    [Fact]
    public void Every_field_comes_from_the_qr_with_full_confidence()
    {
        var data = Parsed(Payload()).ToInvoiceData();
        var known = Enum.GetValues<InvoiceField>().Where(f => data.Confidence(f) is not null).ToList();

        // 9 QR fields plus the currency: AT invoices are in euros.
        Assert.Equal(10, known.Count);
        Assert.All(known, f => Assert.Equal(1.0, data.Confidence(f)));
        Assert.Equal(
            [ExtractionSource.Qr],
            new[] { data.SupplierNif?.Source, data.Total?.Source, data.VatLines?.Source, data.Currency?.Source }.Distinct());
        Assert.Null(data.SupplierName);
    }

    [Fact]
    public void Synthetic_payloads_round_trip() =>
        Generators.Invoices.Sample(invoice =>
        {
            var qr = Parsed(invoice.QrPayload());
            Assert.Equal(invoice.SupplierNif, qr.IssuerNif);
            Assert.Equal(invoice.IssueDate, qr.IssueDate);
            Assert.Equal(invoice.Total, qr.Total);
            Assert.Equal(invoice.TotalVat, qr.TotalVat);
            Assert.Equal(qr.Total, InvoiceValidator.SumLines(qr.VatLines));
        });
}
