using OdooInvoiceIntake.Core.Tax;
using OdooInvoiceIntake.Tests.Support;

namespace OdooInvoiceIntake.Tests;

public sealed class NifTests
{
    [Fact]
    public void Generated_nifs_with_every_official_prefix_are_valid() =>
        Generators.Nifs([.. Nif.Prefixes]).Sample(nif => Assert.True(Nif.IsValid(nif), nif));

    [Fact]
    public void A_wrong_check_digit_is_rejected() =>
        Gen.Select(Generators.Nifs(), Gen.Int[1, 9]).Sample((nif, delta) =>
        {
            var wrong = nif[..8] + ((nif[8] - '0' + delta) % 10);
            Assert.False(Nif.IsValid(wrong), wrong);
        });

    [Fact]
    public void A_single_digit_typo_in_the_body_is_rejected() =>
        Gen.Select(Generators.Nifs(), Gen.Int[0, 7]).Sample((nif, position) =>
        {
            var digits = nif.ToCharArray();
            digits[position] = (char)('0' + ((digits[position] - '0' + 1) % 10));
            var typo = new string(digits);
            // Mod 11 catches every single substitution, except when the check digit would be 10 (mapped to 0).
            if (Nif.CheckDigit(typo.AsSpan(0, 8)) != typo[8] - '0')
            {
                Assert.False(Nif.IsValid(typo), typo);
            }
        });

    [Theory]
    [InlineData("4")]
    [InlineData("40")]
    [InlineData("73")]
    [InlineData("76")]
    [InlineData("0")]
    public void Unassigned_prefixes_are_rejected(string prefix)
    {
        var body = (prefix + "1234567")[..8];
        Assert.False(Nif.IsValid(body + Nif.CheckDigit(body)));
    }

    [Theory]
    [InlineData("")]
    [InlineData("12345678")]
    [InlineData("1234567890")]
    [InlineData("abcdefghi")]
    [InlineData(null)]
    public void Malformed_nifs_are_rejected(string? raw) => Assert.False(Nif.IsValid(raw));

    [Fact]
    public void Normalize_strips_country_prefix_and_separators() =>
        Assert.Equal("501234567", Nif.Normalize(" pt 501.234.567 "));

    [Fact]
    public void Remainders_zero_and_one_give_check_digit_zero()
    {
        // 11000000: 1*9 + 1*8 = 17, remainder 6. Search for bodies with remainders 0 and 1.
        var byRemainder = Enumerable.Range(10_000_000, 2_000)
            .Select(n => n.ToString(System.Globalization.CultureInfo.InvariantCulture))
            .GroupBy(body => body.Select((c, i) => (c - '0') * (9 - i)).Sum() % 11)
            .ToDictionary(group => group.Key, group => group.First());

        Assert.Equal(0, Nif.CheckDigit(byRemainder[0]));
        Assert.Equal(0, Nif.CheckDigit(byRemainder[1]));
    }

    [Theory]
    [InlineData("PT501234567", "******567")]
    [InlineData("12", "12")]
    [InlineData(null, "")]
    public void Mask_keeps_the_last_three_characters(string? raw, string masked) =>
        Assert.Equal(masked, Nif.Mask(raw));
}
