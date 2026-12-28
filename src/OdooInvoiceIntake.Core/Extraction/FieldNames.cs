namespace OdooInvoiceIntake.Core.Extraction;

/// <summary>Field names as users read them: shown on the site and in bill notes.</summary>
public static class FieldNames
{
    public static string Of(InvoiceField field) => field switch
    {
        InvoiceField.SupplierNif => "Supplier VAT number",
        InvoiceField.SupplierName => "Supplier",
        InvoiceField.BuyerNif => "Buyer VAT number",
        InvoiceField.DocumentType => "Document type",
        InvoiceField.DocumentNumber => "Number",
        InvoiceField.Atcud => "ATCUD",
        InvoiceField.IssueDate => "Date",
        InvoiceField.VatLines => "VAT lines",
        InvoiceField.TotalVat => "Total VAT",
        InvoiceField.Total => "Total",
        InvoiceField.Currency => "Currency",
        InvoiceField.SupplyType => "Goods or services",
        _ => field.ToString(),
    };
}
