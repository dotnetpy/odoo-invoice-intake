namespace InvoiceDrop.Core.Extraction;

/// <summary>Field names as users read them, in European Portuguese: shown on the site and in bill notes.</summary>
public static class FieldNames
{
    public static string Of(InvoiceField field) => field switch
    {
        InvoiceField.SupplierNif => "NIF do fornecedor",
        InvoiceField.SupplierName => "Fornecedor",
        InvoiceField.BuyerNif => "NIF do adquirente",
        InvoiceField.DocumentType => "Tipo de documento",
        InvoiceField.DocumentNumber => "Número",
        InvoiceField.Atcud => "ATCUD",
        InvoiceField.IssueDate => "Data",
        InvoiceField.VatLines => "Linhas de IVA",
        InvoiceField.TotalVat => "Total de IVA",
        InvoiceField.Total => "Total",
        InvoiceField.Currency => "Moeda",
        InvoiceField.SupplyType => "Bens ou serviços",
        _ => field.ToString(),
    };
}
