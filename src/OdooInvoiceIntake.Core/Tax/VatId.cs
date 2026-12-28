using System.Diagnostics.CodeAnalysis;
using System.Text.RegularExpressions;

namespace OdooInvoiceIntake.Core.Tax;

/// <summary>Where the supplier is, which decides the purchase tax treatment.</summary>
public enum TaxRegime
{
    /// <summary>Portugal.</summary>
    Domestic,

    /// <summary>Another EU member state: reverse charge.</summary>
    IntraEu,

    /// <summary>Outside the EU.</summary>
    NonEu,
}

/// <summary>
/// A valid Portuguese NIF or foreign VAT id. EU formats follow VIES; GB, CH and NO have their
/// own formats; other countries are checked on shape only.
/// </summary>
public sealed partial record VatId(string Country, string Number)
{
    // Greece uses EL in VAT ids; XI is Northern Ireland (EU rules for goods).
    private static readonly Dictionary<string, Regex> EuFormats = new(StringComparer.Ordinal)
    {
        ["AT"] = Format(@"U\d{8}"),
        ["BE"] = Format(@"[01]\d{9}"),
        ["BG"] = Format(@"\d{9,10}"),
        ["CY"] = Format(@"\d{8}[A-Z]"),
        ["CZ"] = Format(@"\d{8,10}"),
        ["DE"] = Format(@"\d{9}"),
        ["DK"] = Format(@"\d{8}"),
        ["EE"] = Format(@"\d{9}"),
        ["EL"] = Format(@"\d{9}"),
        ["ES"] = Format(@"[A-Z0-9]\d{7}[A-Z0-9]"),
        ["FI"] = Format(@"\d{8}"),
        ["FR"] = Format(@"[A-HJ-NP-Z0-9]{2}\d{9}"),
        ["HR"] = Format(@"\d{11}"),
        ["HU"] = Format(@"\d{8}"),
        ["IE"] = Format(@"\d{7}[A-W][A-I]?|\d[A-Z+*]\d{5}[A-W]"),
        ["IT"] = Format(@"\d{11}"),
        ["LT"] = Format(@"\d{9}|\d{12}"),
        ["LU"] = Format(@"\d{8}"),
        ["LV"] = Format(@"\d{11}"),
        ["MT"] = Format(@"\d{8}"),
        ["NL"] = Format(@"\d{9}B\d{2}"),
        ["PL"] = Format(@"\d{10}"),
        ["RO"] = Format(@"\d{2,10}"),
        ["SE"] = Format(@"\d{12}"),
        ["SI"] = Format(@"\d{8}"),
        ["SK"] = Format(@"\d{10}"),
        ["XI"] = Format(@"\d{9}|\d{12}|GD\d{3}|HA\d{3}"),
    };

    private static readonly Dictionary<string, Regex> OtherFormats = new(StringComparer.Ordinal)
    {
        ["GB"] = Format(@"\d{9}|\d{12}|GD\d{3}|HA\d{3}"),
        ["CH"] = Format(@"E\d{9}(MWST|TVA|IVA)?"),
        ["NO"] = Format(@"\d{9}(MVA)?"),
    };

    /// <summary>EU member state codes as used in VAT ids (EL for Greece, XI for Northern Ireland).</summary>
    public static IEnumerable<string> EuCountries => EuFormats.Keys.Append("PT");

    /// <summary>Bare NIF for Portugal, country code plus number otherwise. This is how Odoo stores it.</summary>
    public string Canonical => Country == "PT" ? Number : Country + Number;

    /// <summary>Tax regime implied by the supplier's country.</summary>
    public TaxRegime Regime => Country switch
    {
        "PT" => TaxRegime.Domestic,
        _ when EuFormats.ContainsKey(Country) => TaxRegime.IntraEu,
        _ => TaxRegime.NonEu,
    };

    /// <summary>
    /// Parses a NIF or foreign VAT id; spaces, dots, dashes and slashes are ignored. A bare
    /// number is read as a Portuguese NIF. GR is accepted for Greece and stored as EL.
    /// </summary>
    public static bool TryParse(string? raw, [NotNullWhen(true)] out VatId? id)
    {
        id = null;
        if (raw is null)
        {
            return false;
        }

        var cleaned = Separators().Replace(raw.ToUpperInvariant(), "");
        if (cleaned.Length > 0 && (cleaned.All(char.IsAsciiDigit) || cleaned.StartsWith("PT", StringComparison.Ordinal)))
        {
            var nif = Nif.Normalize(cleaned);
            id = Nif.IsValid(nif) ? new VatId("PT", nif) : null;
            return id is not null;
        }

        if (cleaned.Length < 2)
        {
            return false;
        }

        var country = cleaned[..2] == "GR" ? "EL" : cleaned[..2];
        var number = cleaned[2..];
        var valid = EuFormats.TryGetValue(country, out var format) || OtherFormats.TryGetValue(country, out format)
            ? format.IsMatch(number)
            : Generic().IsMatch(cleaned);
        id = valid ? new VatId(country, number) : null;
        return valid;
    }

    /// <summary>The canonical form of a valid id, otherwise null.</summary>
    public static string? Canonicalize(string? raw) => TryParse(raw, out var id) ? id.Canonical : null;

    private static Regex Format(string pattern) =>
        new($"^(?:{pattern})$", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    [GeneratedRegex(@"[\s.\-/]")]
    private static partial Regex Separators();

    [GeneratedRegex("^[A-Z]{2}[A-Z0-9]{4,14}$")]
    private static partial Regex Generic();
}
