using OdooInvoiceIntake.Core.Extraction;

namespace OdooInvoiceIntake.Tests;

public sealed class SupplierNameTests
{
    [Theory]
    [InlineData("MARIA  SILVA\nCOSTA", "MARIA SILVA COSTA")]
    [InlineData("Loja Exemplo", "Loja Exemplo")]
    [InlineData("AT\nautoridade\ntributária e aduaneira", null)]
    [InlineData("Autoridade Tributária e Aduaneira", null)]
    [InlineData("Portal das Finanças", null)]
    [InlineData("AT", null)]
    [InlineData("AT - Faturas", null)]
    [InlineData("ATELIER Lda", "ATELIER Lda")]
    [InlineData("  ", null)]
    [InlineData(null, null)]
    public void Cleans_names_and_drops_the_tax_authority(string? raw, string? clean) =>
        Assert.Equal(clean, SupplierName.Clean(raw));
}
