using System.Globalization;
using OdooInvoiceIntake.Core;
using OdooInvoiceIntake.Tests.Support;

namespace OdooInvoiceIntake.Tests;

public sealed class MoneyTests
{
    [Theory]
    [InlineData("45,90", "45.90")]
    [InlineData("45.90", "45.90")]
    [InlineData("45,90€", "45.90")]
    [InlineData("€ 1.234,56", "1234.56")]
    [InlineData("1,234.56", "1234.56")]
    [InlineData("1234", "1234.00")]
    [InlineData("12.30 EUR", "12.30")]
    [InlineData("0,005", "0.01")]
    [InlineData("1,234", "1.23")]
    [InlineData("1.234", "1234.00")]
    [InlineData("1\u00A0234,56", "1234.56")]
    public void Parses_portuguese_and_machine_notation(string text, string expected)
    {
        Assert.True(Money.TryParse(text, out var amount));
        Assert.Equal(decimal.Parse(expected, CultureInfo.InvariantCulture), amount);
    }

    [Theory]
    [InlineData("")]
    [InlineData("abc")]
    [InlineData("-5")]
    [InlineData("1,2,3")]
    [InlineData("€")]
    [InlineData(null)]
    public void Rejects_text_that_is_not_an_amount(string? text) => Assert.False(Money.TryParse(text, out _));

    [Theory]
    [InlineData("2.345", "2.35")]
    [InlineData("2.344", "2.34")]
    [InlineData("1.005", "1.01")]
    [InlineData("-1.005", "-1.01")]
    [InlineData("10", "10.00")]
    public void ToCents_rounds_halves_away_from_zero(string amount, string expected) =>
        Assert.Equal(
            decimal.Parse(expected, CultureInfo.InvariantCulture),
            Money.ToCents(decimal.Parse(amount, CultureInfo.InvariantCulture)));

    [Fact]
    public void Portuguese_notation_round_trips() =>
        Generators.Amounts.Sample(amount =>
        {
            var text = amount.ToString("#,##0.00", CultureInfo.GetCultureInfo("pt-PT"));
            Assert.True(Money.TryParse(text, out var parsed), text);
            Assert.Equal(amount, parsed);
        });
}
