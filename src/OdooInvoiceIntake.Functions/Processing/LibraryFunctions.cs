using System.Collections.Immutable;
using System.Net.Http.Headers;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Azure.Functions.Worker;
using OdooInvoiceIntake.Core.Library;
using OdooInvoiceIntake.Functions.Security;
using static OdooInvoiceIntake.Functions.Processing.ApiResults;

namespace OdooInvoiceIntake.Functions.Processing;

/// <summary>
/// The library API: lists, details, the original file, names, folders and the recycle bin. None of
/// it writes to Odoo.
/// </summary>
public sealed class LibraryFunctions(LibraryService library)
{
    /// <summary>
    /// Lists invoices: <c>view</c> = folder (with <c>folder</c>), recent, review, recycle, search (with
    /// <c>q</c>) or report (with <c>from</c>, <c>to</c> and optionally <c>group</c>, <c>reason</c>, <c>layer</c>).
    /// </summary>
    [Function("ListInvoices")]
    public async Task<IActionResult> ListAsync(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "invoices")] HttpRequest request,
        CancellationToken cancellationToken)
    {
        var view = Enum.TryParse<LibraryView>(request.Query["view"], ignoreCase: true, out var parsed) ? parsed : LibraryView.Folder;
        var search = request.Query["q"].ToString().Trim();
        if (view == LibraryView.Search && search.Length == 0)
        {
            return Error(StatusCodes.Status400BadRequest, "search_required");
        }

        ReportFilter? report = null;
        if (view == LibraryView.Report && !ReportQuery.TryParse(request.Query, out report))
        {
            return Error(StatusCodes.Status400BadRequest, "invalid_period");
        }

        var folder = request.Query["folder"].ToString() is { Length: > 0 } id ? id : null;
        var items = await library.ListAsync(new InvoiceQuery(view, folder, search, Report: report), cancellationToken).ConfigureAwait(false);
        return Json(items.ToImmutableArray());
    }

    [Function("GetInvoice")]
    public async Task<IActionResult> GetAsync(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "invoices/{id}")] HttpRequest request,
        string id,
        CancellationToken cancellationToken) =>
        await library.DetailAsync(id, cancellationToken).ConfigureAwait(false) is { } detail
            ? Json(detail)
            : Error(StatusCodes.Status404NotFound, "not_found");

    /// <summary>The original file, shown in the browser; <c>download=1</c> saves it instead.</summary>
    [Function("GetInvoiceFile")]
    public async Task<IActionResult> FileAsync(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "invoices/{id}/file")] HttpRequest request,
        string id,
        CancellationToken cancellationToken)
    {
        if (await library.OriginalAsync(id, cancellationToken).ConfigureAwait(false) is not var (record, content))
        {
            return Error(StatusCodes.Status404NotFound, "not_found");
        }

        var disposition = new ContentDispositionHeaderValue(request.Query["download"] == "1" ? "attachment" : "inline");
        disposition.FileNameStar = record.Name;
        request.HttpContext.Response.Headers.ContentDisposition = disposition.ToString();
        request.HttpContext.Response.Headers.CacheControl = "private, max-age=300";
        return new FileContentResult(content, record.MediaType);
    }

    [Function("RenameInvoice")]
    public async Task<IActionResult> RenameAsync(
        [HttpTrigger(AuthorizationLevel.Anonymous, "patch", Route = "invoices/{id}")] HttpRequest request,
        string id,
        CancellationToken cancellationToken) =>
        await ReadAsync(request, ApiJsonContext.Default.RenameRequest, cancellationToken).ConfigureAwait(false) is { } body
            ? From(await library.RenameAsync(id, body.Name, cancellationToken).ConfigureAwait(false))
            : Error(StatusCodes.Status400BadRequest, "invalid");

    /// <summary>Moves, discards, restores or reprocesses several invoices: <c>action</c> = move, discard, restore or reprocess.</summary>
    [Function("InvoiceBatch")]
    public async Task<IActionResult> BatchAsync(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "invoices/batch/{action}")] HttpRequest request,
        string action,
        CancellationToken cancellationToken)
    {
        if (await ReadAsync(request, ApiJsonContext.Default.BatchRequest, cancellationToken).ConfigureAwait(false) is not { Ids.IsDefaultOrEmpty: false } body
            || body.Ids.Length > 500)
        {
            return Error(StatusCodes.Status400BadRequest, "invalid");
        }

        Func<string, Task<LibraryResult>>? operation = action switch
        {
            "move" => id => library.MoveAsync(id, body.FolderId, cancellationToken),
            "discard" => id => library.DiscardAsync(id, request.CallerName(), cancellationToken),
            "restore" => id => library.RestoreAsync(id, request.CallerName(), cancellationToken),
            "reprocess" => id => library.ReprocessAsync(id, request.CallerName(), cancellationToken),
            _ => null,
        };
        if (operation is null)
        {
            return Error(StatusCodes.Status404NotFound, "not_found");
        }

        var results = ImmutableArray.CreateBuilder<BatchItemResult>(body.Ids.Length);
        foreach (var id in body.Ids.Distinct())
        {
            results.Add(new BatchItemResult(id, await operation(id).ConfigureAwait(false)));
        }

        return Json(new BatchAnswer(results.ToImmutable()));
    }

    [Function("LibraryCounts")]
    public async Task<IActionResult> CountsAsync(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "library/counts")] HttpRequest request,
        CancellationToken cancellationToken) =>
        Json(await library.CountsAsync(cancellationToken).ConfigureAwait(false));

    [Function("ListFolders")]
    public async Task<IActionResult> FoldersAsync(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "folders")] HttpRequest request,
        CancellationToken cancellationToken) =>
        Json((await library.FoldersAsync(cancellationToken).ConfigureAwait(false)).ToImmutableArray());

    [Function("CreateFolder")]
    public async Task<IActionResult> CreateFolderAsync(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "folders")] HttpRequest request,
        CancellationToken cancellationToken)
    {
        if (await ReadAsync(request, ApiJsonContext.Default.FolderRequest, cancellationToken).ConfigureAwait(false) is not { Name: { } name } body)
        {
            return Error(StatusCodes.Status400BadRequest, "invalid");
        }

        var (result, folder) = await library.CreateFolderAsync(name, body.ParentId, request.CallerName(), cancellationToken).ConfigureAwait(false);
        return folder is null ? From(result) : Json(folder, StatusCodes.Status201Created);
    }

    /// <summary>Renames a folder and, with <c>move</c>, puts it under <c>parentId</c> (null: the top).</summary>
    [Function("UpdateFolder")]
    public async Task<IActionResult> UpdateFolderAsync(
        [HttpTrigger(AuthorizationLevel.Anonymous, "patch", Route = "folders/{id}")] HttpRequest request,
        string id,
        CancellationToken cancellationToken) =>
        await ReadAsync(request, ApiJsonContext.Default.FolderRequest, cancellationToken).ConfigureAwait(false) is { } body
            ? From(await library.UpdateFolderAsync(id, body, cancellationToken).ConfigureAwait(false))
            : Error(StatusCodes.Status400BadRequest, "invalid");

    [Function("DeleteFolder")]
    public async Task<IActionResult> DeleteFolderAsync(
        [HttpTrigger(AuthorizationLevel.Anonymous, "delete", Route = "folders/{id}")] HttpRequest request,
        string id,
        CancellationToken cancellationToken) =>
        From(await library.DeleteFolderAsync(id, cancellationToken).ConfigureAwait(false));
}
