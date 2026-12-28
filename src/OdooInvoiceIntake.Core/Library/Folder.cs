using OdooInvoiceIntake.Core.Processing;

namespace OdooInvoiceIntake.Core.Library;

/// <summary>A folder of the shared library. Folders only organize; they never change processing.</summary>
public sealed record Folder
{
    public const string DocumentKind = "folder";

    public string Kind { get; init; } = DocumentKind;

    public required string Id { get; init; }

    public required string Name { get; init; }

    /// <summary>The folder holding this one; null is the top of the library.</summary>
    public string? ParentId { get; init; }

    public required DateTimeOffset CreatedAt { get; init; }

    public string? CreatedBy { get; init; }
}

/// <summary>Which invoices a list shows.</summary>
public enum LibraryView
{
    /// <summary>One folder, discarded invoices left out.</summary>
    Folder,

    /// <summary>The latest changes across the library.</summary>
    Recent,

    /// <summary>Everything that needs review.</summary>
    Review,

    /// <summary>Discarded invoices.</summary>
    Recycle,

    /// <summary>A search across the library.</summary>
    Search,

    /// <summary>The invoices behind one dashboard number.</summary>
    Report,
}

public sealed record InvoiceQuery(
    LibraryView View,
    string? FolderId = null,
    string? Search = null,
    int Limit = InvoiceQuery.MaxLimit,
    ReportFilter? Report = null)
{
    public const int MaxLimit = 1000;

    public const int RecentLimit = 100;
}

/// <summary>How many invoices are in each status.</summary>
public sealed record StatusCounts(IReadOnlyDictionary<InvoiceStatus, int> ByStatus)
{
    public int this[InvoiceStatus status] => ByStatus.GetValueOrDefault(status);
}

/// <summary>The library's folders and the queries over invoices.</summary>
public interface ILibraryStore
{
    Task<IReadOnlyList<InvoiceRecord>> QueryAsync(InvoiceQuery query, CancellationToken cancellationToken);

    Task<StatusCounts> CountAsync(CancellationToken cancellationToken);

    /// <summary>Invoices uploaded from <paramref name="start"/> up to, not including, <paramref name="until"/>, newest first.</summary>
    Task<IReadOnlyList<InvoiceRecord>> UploadedBetweenAsync(DateTimeOffset start, DateTimeOffset until, int limit, CancellationToken cancellationToken);

    /// <summary>Invoices in review, queued or being read, oldest upload first.</summary>
    Task<IReadOnlyList<InvoiceRecord>> PendingAsync(int limit, CancellationToken cancellationToken);

    /// <summary>The calls to reading services made since the given time.</summary>
    Task<IReadOnlyList<ServiceCall>> CallsSinceAsync(DateTimeOffset since, CancellationToken cancellationToken);

    /// <summary>Invoices in the folder that are not discarded.</summary>
    Task<int> CountInFolderAsync(string folderId, CancellationToken cancellationToken);

    Task<IReadOnlyList<Folder>> FoldersAsync(CancellationToken cancellationToken);

    Task<Folder?> FolderAsync(string id, CancellationToken cancellationToken);

    Task SaveFolderAsync(Folder folder, CancellationToken cancellationToken);

    Task DeleteFolderAsync(string id, CancellationToken cancellationToken);
}
