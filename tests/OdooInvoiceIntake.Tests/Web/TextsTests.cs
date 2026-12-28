using OdooInvoiceIntake.Core.Validation;
using OdooInvoiceIntake.Web.Services;

namespace OdooInvoiceIntake.Tests.Web;

public sealed class TextsTests
{
    [Theory]
    [InlineData("100.00 + 23.00 (23%)", "100,00 + 23,00 (23%)")]
    [InlineData("Fim.", "Fim.")]
    [InlineData("", "")]
    public void Decimal_points_become_commas_only_between_digits(string text, string expected) =>
        Assert.Equal(expected, Texts.DecimalCommas(text));

    [Fact]
    public void Every_review_reason_has_a_plain_reason_and_a_next_step()
    {
        foreach (var reason in Enum.GetValues<ReviewReason>())
        {
            var (text, next) = Texts.Reason(reason);
            Assert.NotEqual(reason.ToString(), text);
            Assert.False(string.IsNullOrWhiteSpace(next));
        }
    }
}
