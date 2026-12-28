using OdooInvoiceIntake.Core.Tax;
using OdooInvoiceIntake.Tests.Support;

namespace OdooInvoiceIntake.Tests;

public sealed class VatIdTests
{
    [Fact]
    public void Portuguese_nifs_parse_with_or_without_prefix() =>
        Generators.Nifs().Sample(nif =>
        {
            Assert.True(VatId.TryParse(nif, out var bare));
            Assert.Equal(new VatId("PT", nif), bare);
            Assert.True(VatId.TryParse($"PT {nif}", out var prefixed));
            Assert.Equal(new VatId("PT", nif), prefixed);
            Assert.Equal(nif, VatId.Canonicalize($"pt{nif}"));
        });

    [Theory]
    [InlineData("IE1234567QH", "IE1234567QH", TaxRegime.IntraEu)]
    [InlineData("IE 9S99999L", "IE9S99999L", TaxRegime.IntraEu)]
    [InlineData("NL123456789B01", "NL123456789B01", TaxRegime.IntraEu)]
    [InlineData("DE 123.456.789", "DE123456789", TaxRegime.IntraEu)]
    [InlineData("ESX1234567X", "ESX1234567X", TaxRegime.IntraEu)]
    [InlineData("GR123456789", "EL123456789", TaxRegime.IntraEu)]
    [InlineData("ATU12345678", "ATU12345678", TaxRegime.IntraEu)]
    [InlineData("GB123456789", "GB123456789", TaxRegime.NonEu)]
    [InlineData("GB 123 4567 89 012", "GB123456789012", TaxRegime.NonEu)]
    [InlineData("CHE123456789MWST", "CHE123456789MWST", TaxRegime.NonEu)]
    [InlineData("US12345678901", "US12345678901", TaxRegime.NonEu)]
    [InlineData("501234560", "501234560", TaxRegime.Domestic)]
    public void Foreign_and_domestic_ids(string raw, string canonical, TaxRegime regime)
    {
        Assert.True(VatId.TryParse(raw, out var id));
        Assert.Equal((canonical, regime), (id.Canonical, id.Regime));
    }

    [Theory]
    [InlineData("")]
    [InlineData("123")]
    [InlineData("501234561")]
    [InlineData("PT501234561")]
    [InlineData("IE12")]
    [InlineData("DE12345678")]
    [InlineData("NL123456789")]
    [InlineData("GB12")]
    [InlineData("X")]
    [InlineData(null)]
    public void Invalid_ids_are_rejected(string? raw)
    {
        Assert.False(VatId.TryParse(raw, out _));
        Assert.Null(VatId.Canonicalize(raw));
    }
}
