namespace OdooInvoiceIntake.Core.Tax;

/// <summary>
/// Portuguese tax number (NIF/NIPC): 9 digits, an officially assigned prefix and a mod-11
/// check digit over the first 8 digits with weights 9 to 2.
/// </summary>
public static class Nif
{
    /// <summary>The tax authority's generic "final consumer" NIF, printed when the buyer gave none.</summary>
    public const string FinalConsumer = "999999990";

    private const int Length = 9;
    private const int VisibleDigits = 3;

    // 1-3 individuals, 45 non-resident individuals, 5 companies, 6 public bodies, 70-79
    // (except 73 and 76) estates and funds, 8 sole traders (legacy), 90/91 condominiums and
    // irregular companies, 98 non-residents, 99 civil companies.
    private static readonly HashSet<string> ValidPrefixes =
        ["1", "2", "3", "45", "5", "6", "70", "71", "72", "74", "75", "77", "78", "79", "8", "90", "91", "98", "99"];

    /// <summary>The prefixes the tax authority assigns.</summary>
    public static IReadOnlySet<string> Prefixes => ValidPrefixes;

    /// <summary>Check digit for the first 8 digits of a NIF.</summary>
    public static int CheckDigit(ReadOnlySpan<char> firstEight)
    {
        if (firstEight.Length != Length - 1)
        {
            throw new ArgumentException("Expected 8 digits.", nameof(firstEight));
        }

        var total = 0;
        for (var i = 0; i < firstEight.Length; i++)
        {
            total += (firstEight[i] - '0') * (Length - i);
        }

        var remainder = total % 11;
        return remainder < 2 ? 0 : 11 - remainder;
    }

    /// <summary>Strips spaces, dots, dashes and a <c>PT</c> prefix. Does not validate.</summary>
    public static string Normalize(string raw)
    {
        var cleaned = raw.Trim().ToUpperInvariant()
            .Replace(" ", "", StringComparison.Ordinal)
            .Replace(".", "", StringComparison.Ordinal)
            .Replace("-", "", StringComparison.Ordinal);
        return cleaned.StartsWith("PT", StringComparison.Ordinal) ? cleaned[2..] : cleaned;
    }

    /// <summary>Length, digits, official prefix and check digit.</summary>
    public static bool IsValid(string? raw)
    {
        if (raw is null)
        {
            return false;
        }

        var nif = Normalize(raw);
        return nif.Length == Length
            && nif.All(char.IsAsciiDigit)
            && HasValidPrefix(nif)
            && CheckDigit(nif.AsSpan(0, Length - 1)) == nif[^1] - '0';
    }

    /// <summary>Masks a NIF or VAT id for logs, keeping the last 3 characters: <c>******567</c>.</summary>
    public static string Mask(string? raw)
    {
        if (string.IsNullOrEmpty(raw))
        {
            return "";
        }

        var nif = Normalize(raw);
        var hidden = Math.Max(nif.Length - VisibleDigits, 0);
        return new string('*', hidden) + nif[hidden..];
    }

    private static bool HasValidPrefix(string nif) =>
        ValidPrefixes.Contains(nif[..1]) || ValidPrefixes.Contains(nif[..2]);
}
