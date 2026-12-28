using System.Globalization;
using System.Text.RegularExpressions;

namespace OdooInvoiceIntake.Core;

/// <summary>Money amounts: decimal only, two places, halves away from zero.</summary>
public static partial class Money
{
    /// <summary>Rounds to cents, with halves away from zero (0.005 becomes 0.01).</summary>
    public static decimal ToCents(decimal amount) =>
        decimal.Round(amount, 2, MidpointRounding.AwayFromZero);

    /// <summary>
    /// Parses a non-negative euro amount written in Portuguese or machine notation:
    /// <c>45,90</c>, <c>45.90</c>, <c>1.234,56</c>, <c>1,234.56</c>, <c>1234</c>, with an optional
    /// <c>€</c> or <c>EUR</c>. The result is rounded to cents.
    /// </summary>
    public static bool TryParse(string? text, out decimal amount)
    {
        amount = 0;
        if (text is null)
        {
            return false;
        }

        var cleaned = string.Concat(text.Where(c => !char.IsWhiteSpace(c)))
            .Replace("€", "", StringComparison.Ordinal)
            .Replace("EUR", "", StringComparison.OrdinalIgnoreCase);

        if (ThousandsDot().IsMatch(cleaned))
        {
            cleaned = cleaned.Replace(".", "", StringComparison.Ordinal).Replace(',', '.');
        }
        else if (ThousandsComma().IsMatch(cleaned))
        {
            cleaned = cleaned.Replace(",", "", StringComparison.Ordinal);
        }
        else
        {
            cleaned = cleaned.Replace(',', '.');
        }

        if (!PlainNumber().IsMatch(cleaned)
            || !decimal.TryParse(cleaned, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var parsed))
        {
            return false;
        }

        amount = ToCents(parsed);
        return true;
    }

    [GeneratedRegex(@"^\d{1,3}(\.\d{3})+(,\d+)?$")]
    private static partial Regex ThousandsDot();

    [GeneratedRegex(@"^\d{1,3}(,\d{3})+\.\d+$")]
    private static partial Regex ThousandsComma();

    [GeneratedRegex(@"^\d+(\.\d+)?$")]
    private static partial Regex PlainNumber();
}
