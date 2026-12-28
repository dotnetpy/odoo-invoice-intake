using System.Collections.Immutable;
using OdooInvoiceIntake.Core.Tax;

namespace OdooInvoiceIntake.Core.Extraction;

/// <summary>The merged data and the critical fields on which trusted layers disagree.</summary>
public sealed record MergeResult(InvoiceData Data, ImmutableArray<InvoiceField> Conflicts)
{
    public bool HasConflicts => !Conflicts.IsEmpty;
}

/// <summary>
/// Combines the output of the reading layers, given in cascade order. For each field the first
/// value at or above the confidence threshold wins; otherwise the most confident value is kept,
/// so a later layer can confirm or replace it. Trusted values that disagree on a critical field
/// are a conflict, and the invoice goes to review.
/// </summary>
public static class LayerMerge
{
    public const double DefaultThreshold = 0.8;

    /// <summary>Fields whose trusted values must agree.</summary>
    public static ImmutableArray<InvoiceField> CriticalFields { get; } =
        [InvoiceField.SupplierNif, InvoiceField.IssueDate, InvoiceField.Total, InvoiceField.TotalVat];

    public static MergeResult Merge(IReadOnlyList<InvoiceData> layers, double threshold = DefaultThreshold)
    {
        var conflicts = ImmutableArray.CreateBuilder<InvoiceField>();
        var data = new InvoiceData
        {
            SupplierNif = Pick(InvoiceField.SupplierNif, layers, l => l.SupplierNif, NifComparer.Instance),
            SupplierName = Pick(InvoiceField.SupplierName, layers, l => l.SupplierName),
            BuyerNif = Pick(InvoiceField.BuyerNif, layers, l => l.BuyerNif),
            DocumentType = Pick(InvoiceField.DocumentType, layers, l => l.DocumentType),
            DocumentNumber = Pick(InvoiceField.DocumentNumber, layers, l => l.DocumentNumber),
            Atcud = Pick(InvoiceField.Atcud, layers, l => l.Atcud),
            IssueDate = Pick(InvoiceField.IssueDate, layers, l => l.IssueDate),
            VatLines = Pick(InvoiceField.VatLines, layers, l => l.VatLines),
            TotalVat = Pick(InvoiceField.TotalVat, layers, l => l.TotalVat),
            Total = Pick(InvoiceField.Total, layers, l => l.Total),
            Currency = Pick(InvoiceField.Currency, layers, l => l.Currency),
            SupplyType = Pick(InvoiceField.SupplyType, layers, l => l.SupplyType),
        };
        return new MergeResult(data, conflicts.ToImmutable());

        Extracted<T>? Pick<T>(
            InvoiceField field,
            IReadOnlyList<InvoiceData> all,
            Func<InvoiceData, Extracted<T>?> select,
            IEqualityComparer<T>? comparer = null)
        {
            var candidates = all.Select(select).OfType<Extracted<T>>().ToList();
            if (candidates.Count == 0)
            {
                return null;
            }

            var trusted = candidates.Where(c => c.Confidence >= threshold).ToList();
            if (CriticalFields.Contains(field)
                && trusted.Select(c => c.Value).Distinct(comparer ?? EqualityComparer<T>.Default).Skip(1).Any())
            {
                conflicts.Add(field);
            }

            return trusted.Count > 0 ? trusted[0] : candidates.MaxBy(c => c.Confidence);
        }
    }

    /// <summary>
    /// The fields the next layer should fill or confirm: required fields that are missing, and any
    /// field below the threshold. The supplier NIF is always required, and VAT is missing when there
    /// are neither VAT lines nor a VAT total.
    /// </summary>
    public static ImmutableArray<InvoiceField> PendingFields(InvoiceData data, double threshold = DefaultThreshold)
    {
        var pending = new List<InvoiceField>();
        foreach (var field in Enum.GetValues<InvoiceField>())
        {
            var confidence = data.Confidence(field);
            if (confidence < threshold || (confidence is null && field is InvoiceField.SupplierNif or InvoiceField.IssueDate or InvoiceField.Total))
            {
                pending.Add(field);
            }
        }

        if (data.VatLines is null && data.TotalVat is null)
        {
            pending.Add(InvoiceField.TotalVat);
        }

        return [.. pending.Distinct()];
    }

    private sealed class NifComparer : IEqualityComparer<string>
    {
        public static readonly NifComparer Instance = new();

        public bool Equals(string? x, string? y) =>
            x is not null && y is not null ? Nif.Normalize(x) == Nif.Normalize(y) : x == y;

        public int GetHashCode(string obj) => Nif.Normalize(obj).GetHashCode(StringComparison.Ordinal);
    }
}
