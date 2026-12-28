using System.Collections.Immutable;
using OdooInvoiceIntake.Core.Tax;

namespace OdooInvoiceIntake.Core.Processing;

/// <summary>A stored value with the version it was read at, for optimistic concurrency.</summary>
public sealed record Versioned<T>(T Value, string Version);

/// <summary>The invoice records.</summary>
public interface IInvoiceStore
{
    Task CreateAsync(InvoiceRecord record, CancellationToken cancellationToken);

    Task<Versioned<InvoiceRecord>?> GetAsync(string id, CancellationToken cancellationToken);

    /// <summary>Replaces the record if it is still at <paramref name="current"/>'s version; null when someone else changed it.</summary>
    Task<Versioned<InvoiceRecord>?> TryReplaceAsync(Versioned<InvoiceRecord> current, InvoiceRecord updated, CancellationToken cancellationToken);

    Task DeleteAsync(string id, CancellationToken cancellationToken);
}

/// <summary>
/// Which invoice owns each duplicate key. Claiming is atomic, so two uploads of the same document
/// cannot both win.
/// </summary>
public interface IDuplicateRegistry
{
    /// <summary>Claims the key for the invoice, or returns the invoice that already owns it.</summary>
    Task<string> ClaimAsync(string key, string invoiceId, CancellationToken cancellationToken);

    /// <summary>Gives the key to the invoice, whoever owned it.</summary>
    Task AssignAsync(string key, string invoiceId, CancellationToken cancellationToken);

    /// <summary>Frees the key if the invoice owns it.</summary>
    Task ReleaseAsync(string key, string invoiceId, CancellationToken cancellationToken);
}

/// <summary>The original files.</summary>
public interface IFileStore
{
    Task PutAsync(string name, ReadOnlyMemory<byte> content, string mediaType, CancellationToken cancellationToken);

    Task<byte[]> GetAsync(string name, CancellationToken cancellationToken);

    Task DeleteAsync(string name, CancellationToken cancellationToken);
}

/// <summary>Puts an invoice in the processing queue. A delay hides it until then; nothing waits inside a function.</summary>
public interface IProcessingScheduler
{
    Task ScheduleAsync(string invoiceId, TimeSpan delay, CancellationToken cancellationToken);
}

/// <summary>A vendor bill already in Odoo for an invoice.</summary>
public sealed record ExistingBill(int Id, bool HasAttachment);

/// <summary>A draft vendor bill to create, with its original file.</summary>
public sealed record DraftBillRequest(
    string InvoiceId,
    int PartnerId,
    string Reference,
    DateOnly InvoiceDate,
    ImmutableArray<BillLine> Lines,
    string Note,
    string AttachmentName,
    ReadOnlyMemory<byte> Attachment);

/// <summary>Why an accounting call failed.</summary>
public enum AccountingFailure
{
    /// <summary>Network error, timeout, rate limit or server error: try again later.</summary>
    Transient,

    /// <summary>The API key was refused or lacks rights.</summary>
    Unauthorized,

    /// <summary>Odoo refused the request; trying again will not help.</summary>
    Rejected,

    /// <summary>No Odoo connection is configured.</summary>
    NotConfigured,

    /// <summary>The client refused a write before sending it (dry run, or not allowed).</summary>
    WriteRefused,
}

/// <summary>An accounting call failed. The message has a status and an error name, never document data or secrets.</summary>
public sealed class AccountingException : Exception
{
    public AccountingException()
    {
    }

    public AccountingException(string message)
        : base(message)
    {
    }

    public AccountingException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public AccountingException(AccountingFailure failure, string message, TimeSpan? retryAfter = null, Exception? innerException = null)
        : base(message, innerException)
    {
        Failure = failure;
        RetryAfter = retryAfter;
    }

    public AccountingFailure Failure { get; } = AccountingFailure.Rejected;

    public TimeSpan? RetryAfter { get; }
}

/// <summary>A supplier that already exists in the accounting system.</summary>
public sealed record KnownPartner(int Id, string Name);

/// <summary>
/// The accounting operations Odoo Invoice Intake needs. Writes are limited to draft vendor bills, their
/// attachment and new suppliers.
/// </summary>
public interface IAccounting
{
    Task<ImmutableArray<PurchaseTax>> PurchaseTaxesAsync(CancellationToken cancellationToken);

    /// <summary>The supplier with this VAT id (canonical form), if any.</summary>
    Task<KnownPartner?> FindPartnerAsync(VatId vatId, CancellationToken cancellationToken);

    Task<int> CreatePartnerAsync(VatId vatId, string name, CancellationToken cancellationToken);

    /// <summary>Any vendor bill, in any state, with this supplier and reference.</summary>
    Task<bool> BillExistsAsync(int partnerId, string reference, CancellationToken cancellationToken);

    /// <summary>The vendor bill created earlier for this Odoo Invoice Intake invoice, if any.</summary>
    Task<ExistingBill?> FindBillAsync(string invoiceId, CancellationToken cancellationToken);

    /// <summary>Creates the draft with its attachment; if the attachment fails, the new draft is deleted.</summary>
    Task<int> CreateDraftBillAsync(DraftBillRequest request, CancellationToken cancellationToken);

    /// <summary>Attaches the original to a bill created earlier without it.</summary>
    Task AttachAsync(int billId, string name, ReadOnlyMemory<byte> content, CancellationToken cancellationToken);
}
