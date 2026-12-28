using System.Collections.Immutable;

namespace OdooInvoiceIntake.Core.Extraction;

/// <summary>
/// Values typed by a person in review. They replace what the layers read, field by field, and a
/// corrected field is no longer a conflict.
/// </summary>
public static class ManualValues
{
    public static ImmutableArray<InvoiceField> Fields(InvoiceData? manual) =>
        manual is null ? [] : [.. Enum.GetValues<InvoiceField>().Where(field => manual.Confidence(field) is not null)];

    public static InvoiceData Apply(InvoiceData data, InvoiceData? manual) => manual is null ? data : data with
    {
        SupplierNif = manual.SupplierNif ?? data.SupplierNif,
        SupplierName = manual.SupplierName ?? data.SupplierName,
        BuyerNif = manual.BuyerNif ?? data.BuyerNif,
        DocumentType = manual.DocumentType ?? data.DocumentType,
        DocumentNumber = manual.DocumentNumber ?? data.DocumentNumber,
        Atcud = manual.Atcud ?? data.Atcud,
        IssueDate = manual.IssueDate ?? data.IssueDate,
        VatLines = manual.VatLines ?? data.VatLines,
        TotalVat = manual.TotalVat ?? data.TotalVat,
        Total = manual.Total ?? data.Total,
        Currency = manual.Currency ?? data.Currency,
        SupplyType = manual.SupplyType ?? data.SupplyType,
    };

    /// <summary>Earlier corrections with newer ones on top.</summary>
    public static InvoiceData Combine(InvoiceData? earlier, InvoiceData newer) => earlier is null ? newer : Apply(earlier, newer);

    public static InvoiceData Without(InvoiceData data, InvoiceField field) => field switch
    {
        InvoiceField.SupplierNif => data with { SupplierNif = null },
        InvoiceField.SupplierName => data with { SupplierName = null },
        InvoiceField.BuyerNif => data with { BuyerNif = null },
        InvoiceField.DocumentType => data with { DocumentType = null },
        InvoiceField.DocumentNumber => data with { DocumentNumber = null },
        InvoiceField.Atcud => data with { Atcud = null },
        InvoiceField.IssueDate => data with { IssueDate = null },
        InvoiceField.VatLines => data with { VatLines = null },
        InvoiceField.TotalVat => data with { TotalVat = null },
        InvoiceField.Total => data with { Total = null },
        InvoiceField.Currency => data with { Currency = null },
        InvoiceField.SupplyType => data with { SupplyType = null },
        _ => data,
    };

    public static MergeResult Apply(MergeResult merge, InvoiceData? manual)
    {
        if (manual is null)
        {
            return merge;
        }

        var corrected = Fields(manual);
        return new MergeResult(Apply(merge.Data, manual), [.. merge.Conflicts.Where(field => !corrected.Contains(field))]);
    }
}
