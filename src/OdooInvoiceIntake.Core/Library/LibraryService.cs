using Microsoft.Extensions.Logging;
using OdooInvoiceIntake.Core.Processing;

namespace OdooInvoiceIntake.Core.Library;

/// <summary>The outcome of a library operation.</summary>
public enum LibraryResult
{
    Done,
    NotFound,

    /// <summary>The operation does not apply to the item in its current state.</summary>
    NotAllowed,

    /// <summary>Someone else changed the item meanwhile; read it again.</summary>
    Conflict,

    /// <summary>The name or target is not acceptable.</summary>
    Invalid,
}

/// <summary>
/// The shared library: folders, names and the recycle bin. These operations only organize and
/// never touch Odoo; discarding a posted invoice leaves its draft in Odoo as it is.
/// </summary>
public sealed partial class LibraryService(
    IInvoiceStore invoices,
    ILibraryStore library,
    IFileStore files,
    IProcessingScheduler scheduler,
    TimeProvider time,
    ILogger<LibraryService> logger)
{
    public const int MaxNameLength = 120;

    public async Task<IReadOnlyList<InvoiceSummary>> ListAsync(InvoiceQuery query, CancellationToken cancellationToken)
    {
        if (query is { View: LibraryView.Report, Report: { } filter })
        {
            // The same records and the same test as the dashboard's numbers.
            var uploaded = await library.UploadedBetweenAsync(filter.From, filter.To, ReportFilter.MaxRecords, cancellationToken).ConfigureAwait(false);
            return [.. uploaded.Where(filter.Matches).Take(Math.Min(query.Limit, ReportFilter.MaxRecords)).Select(InvoiceSummary.From)];
        }

        var records = await library.QueryAsync(query, cancellationToken).ConfigureAwait(false);
        return [.. records.Select(InvoiceSummary.From)];
    }

    public async Task<InvoiceDetail?> DetailAsync(string id, CancellationToken cancellationToken)
    {
        var stored = await invoices.GetAsync(id, cancellationToken).ConfigureAwait(false);
        return stored is null ? null : InvoiceDetail.From(stored.Value);
    }

    /// <summary>The original file, or null when it is not stored (a duplicate upload).</summary>
    public async Task<(InvoiceRecord Record, byte[] Content)?> OriginalAsync(string id, CancellationToken cancellationToken)
    {
        var stored = await invoices.GetAsync(id, cancellationToken).ConfigureAwait(false);
        if (stored is null || stored.Value.BlobName.Length == 0)
        {
            return null;
        }

        var content = await files.GetAsync(stored.Value.BlobName, cancellationToken).ConfigureAwait(false);
        return (stored.Value, content);
    }

    public async Task<LibraryCounts> CountsAsync(CancellationToken cancellationToken) =>
        LibraryCounts.From(await library.CountAsync(cancellationToken).ConfigureAwait(false));

    public Task<LibraryResult> RenameAsync(string id, string name, CancellationToken cancellationToken) =>
        CleanName(name) is { } clean
            ? ChangeAsync(id, record => record with { Name = clean }, cancellationToken)
            : Task.FromResult(LibraryResult.Invalid);

    public async Task<LibraryResult> MoveAsync(string id, string? folderId, CancellationToken cancellationToken)
    {
        if (folderId is not null && await library.FolderAsync(folderId, cancellationToken).ConfigureAwait(false) is null)
        {
            return LibraryResult.Invalid;
        }

        return await ChangeAsync(id, record => record with { FolderId = folderId }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Moves the invoice to the recycle bin. A posted invoice keeps its draft in Odoo.</summary>
    public Task<LibraryResult> DiscardAsync(string id, string? by, CancellationToken cancellationToken) =>
        ChangeAsync(
            id,
            record => record.Status switch
            {
                InvoiceStatus.Discarded => null,

                // Being read right now: wait for the outcome, then discard.
                InvoiceStatus.Processing => null,
                _ => record.MoveTo(InvoiceStatus.Discarded, time.GetUtcNow(), Note("discarded", by)) with { StatusBeforeDiscard = record.Status },
            },
            cancellationToken);

    /// <summary>Takes the invoice out of the recycle bin, in the status it had; one that was waiting goes back to the queue.</summary>
    public async Task<LibraryResult> RestoreAsync(string id, string? by, CancellationToken cancellationToken)
    {
        var requeue = false;
        var result = await ChangeAsync(
            id,
            record =>
            {
                if (record.Status != InvoiceStatus.Discarded)
                {
                    return null;
                }

                var status = record.StatusBeforeDiscard ?? InvoiceStatus.NeedsReview;
                requeue = status is InvoiceStatus.Queued or InvoiceStatus.Processing;
                return record.MoveTo(requeue ? InvoiceStatus.Queued : status, time.GetUtcNow(), Note("restored", by)) with { StatusBeforeDiscard = null };
            },
            cancellationToken).ConfigureAwait(false);
        if (result == LibraryResult.Done && requeue)
        {
            await scheduler.ScheduleAsync(id, TimeSpan.Zero, cancellationToken).ConfigureAwait(false);
        }

        return result;
    }

    /// <summary>Sends an invoice in review back to processing. Readings already made are kept.</summary>
    public async Task<LibraryResult> ReprocessAsync(string id, string? by, CancellationToken cancellationToken)
    {
        var result = await ChangeAsync(
            id,
            record => record.Status is InvoiceStatus.NeedsReview or InvoiceStatus.Duplicate
                ? record.MoveTo(InvoiceStatus.Queued, time.GetUtcNow(), Note("reprocess", by)) with
                {
                    Issues = [],
                    Plan = null,
                    DuplicateOf = null,
                    TransientFailures = 0,
                    NextAttemptAt = null,

                    // The wait limits count from now.
                    ProcessingSince = time.GetUtcNow(),
                }
                : null,
            cancellationToken).ConfigureAwait(false);
        if (result == LibraryResult.Done)
        {
            await scheduler.ScheduleAsync(id, TimeSpan.Zero, cancellationToken).ConfigureAwait(false);
            LogReprocess(id);
        }

        return result;
    }

    public async Task<IReadOnlyList<FolderInfo>> FoldersAsync(CancellationToken cancellationToken)
    {
        var folders = await library.FoldersAsync(cancellationToken).ConfigureAwait(false);
        return [.. folders.OrderBy(f => f.Name, StringComparer.CurrentCultureIgnoreCase).Select(FolderInfo.From)];
    }

    public async Task<(LibraryResult Result, FolderInfo? Folder)> CreateFolderAsync(string name, string? parentId, string? by, CancellationToken cancellationToken)
    {
        if (CleanName(name) is not { } clean
            || (parentId is not null && await library.FolderAsync(parentId, cancellationToken).ConfigureAwait(false) is null))
        {
            return (LibraryResult.Invalid, null);
        }

        var folder = new Folder
        {
            Id = Guid.CreateVersion7(time.GetUtcNow()).ToString("N"),
            Name = clean,
            ParentId = parentId,
            CreatedAt = time.GetUtcNow(),
            CreatedBy = by,
        };
        await library.SaveFolderAsync(folder, cancellationToken).ConfigureAwait(false);
        return (LibraryResult.Done, FolderInfo.From(folder));
    }

    public async Task<LibraryResult> UpdateFolderAsync(string id, FolderRequest request, CancellationToken cancellationToken)
    {
        var folders = await library.FoldersAsync(cancellationToken).ConfigureAwait(false);
        if (folders.FirstOrDefault(f => f.Id == id) is not { } folder)
        {
            return LibraryResult.NotFound;
        }

        if (request.Name is not null)
        {
            if (CleanName(request.Name) is not { } clean)
            {
                return LibraryResult.Invalid;
            }

            folder = folder with { Name = clean };
        }

        if (request.Move)
        {
            // A folder cannot go inside itself or one of its own subfolders.
            var byId = folders.ToDictionary(f => f.Id);
            for (var target = request.ParentId; target is not null; target = byId.GetValueOrDefault(target)?.ParentId)
            {
                if (target == id || !byId.ContainsKey(target))
                {
                    return LibraryResult.Invalid;
                }
            }

            folder = folder with { ParentId = request.ParentId };
        }

        await library.SaveFolderAsync(folder, cancellationToken).ConfigureAwait(false);
        return LibraryResult.Done;
    }

    /// <summary>Deletes an empty folder; one holding invoices or folders is refused.</summary>
    public async Task<LibraryResult> DeleteFolderAsync(string id, CancellationToken cancellationToken)
    {
        var folders = await library.FoldersAsync(cancellationToken).ConfigureAwait(false);
        if (folders.All(f => f.Id != id))
        {
            return LibraryResult.NotFound;
        }

        if (folders.Any(f => f.ParentId == id) || await library.CountInFolderAsync(id, cancellationToken).ConfigureAwait(false) > 0)
        {
            return LibraryResult.NotAllowed;
        }

        await library.DeleteFolderAsync(id, cancellationToken).ConfigureAwait(false);
        return LibraryResult.Done;
    }

    /// <summary>A name without control characters, trimmed; null when empty or too long.</summary>
    public static string? CleanName(string? name)
    {
        var clean = new string([.. (name ?? "").Where(c => !char.IsControl(c))]).Trim();
        return clean.Length is > 0 and <= MaxNameLength && clean.IndexOfAny(['/', '\\']) < 0 ? clean : null;
    }

    private static string Note(string what, string? by) => by is null ? what : $"{what} by {by}";

    // Applies a change at the version read; null from the change means it does not apply.
    private async Task<LibraryResult> ChangeAsync(string id, Func<InvoiceRecord, InvoiceRecord?> change, CancellationToken cancellationToken)
    {
        var stored = await invoices.GetAsync(id, cancellationToken).ConfigureAwait(false);
        if (stored is null)
        {
            return LibraryResult.NotFound;
        }

        if (change(stored.Value) is not { } updated)
        {
            return LibraryResult.NotAllowed;
        }

        var saved = await invoices.TryReplaceAsync(stored, updated with { UpdatedAt = time.GetUtcNow() }, cancellationToken).ConfigureAwait(false);
        return saved is null ? LibraryResult.Conflict : LibraryResult.Done;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Invoice {InvoiceId} sent back to processing")]
    private partial void LogReprocess(string invoiceId);
}
