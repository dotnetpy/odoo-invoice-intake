using System.Text.RegularExpressions;

namespace OdooInvoiceIntake.Core.Extraction;

/// <summary>
/// Supplier names read from documents. Invoices issued on the tax authority's portal carry its
/// logo, which OCR and AI often read as the issuer; the issuer is whoever the supplier NIF
/// identifies, never the authority itself.
/// </summary>
public static partial class SupplierName
{
    private const int MinLength = 2;

    /// <summary>Collapses whitespace; returns null when empty or when it is the tax authority's logo.</summary>
    public static string? Clean(string? raw)
    {
        if (raw is null)
        {
            return null;
        }

        var name = Whitespace().Replace(raw, " ").Trim();
        return name.Length < MinLength || TaxAuthority().IsMatch(name) ? null : name;
    }

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();

    [GeneratedRegex(@"autoridade\s+tribut|portal\s+das\s+finan|^\s*AT\s*$|^\s*AT\s+-", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TaxAuthority();
}
