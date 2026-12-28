using OdooInvoiceIntake.Core.Extraction;
using OdooInvoiceIntake.Core.Tax;

namespace OdooInvoiceIntake.Core.Validation;

/// <summary>Supplier and document number, normalized for comparison.</summary>
public readonly record struct SupplierDocument(string SupplierNif, string DocumentNumber);

/// <summary>
/// Keys that identify a document already received: the file hash, the supplier with the
/// document number, and the ATCUD. Two documents are the same when any known key matches.
/// The Odoo lookup is a separate check, done before each draft.
/// </summary>
public sealed record DuplicateKeys(string? FileSha256 = null, SupplierDocument? SupplierDocument = null, string? Atcud = null)
{
    public bool Matches(DuplicateKeys other) =>
        (FileSha256 is not null && FileSha256 == other.FileSha256)
        || (SupplierDocument is not null && SupplierDocument == other.SupplierDocument)
        || (Atcud is not null && Atcud == other.Atcud);

    public static DuplicateKeys From(InvoiceData data, string? fileSha256 = null)
    {
        SupplierDocument? supplierDocument = null;
        if (data.SupplierNif is { } nif && Normalize(data.DocumentNumber?.Value) is { } number)
        {
            var supplier = VatId.Canonicalize(nif.Value) ?? Nif.Normalize(nif.Value);
            supplierDocument = new SupplierDocument(supplier, number);
        }

        return new DuplicateKeys(fileSha256, supplierDocument, Normalize(data.Atcud?.Value));
    }

    private static string? Normalize(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim().ToUpperInvariant();
}
