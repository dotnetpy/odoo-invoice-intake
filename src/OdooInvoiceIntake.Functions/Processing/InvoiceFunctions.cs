using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Azure.Functions.Worker;
using OdooInvoiceIntake.Core.Library;
using OdooInvoiceIntake.Core.Processing;
using OdooInvoiceIntake.Functions.Security;
using OdooInvoiceIntake.Functions.Storage;

namespace OdooInvoiceIntake.Functions.Processing;

/// <summary>The upload endpoint and the queue functions.</summary>
public sealed class InvoiceFunctions(InvoiceIntake intake, InvoiceProcessor processor)
{
    // Room for the multipart envelope around the file.
    private const long FormOverhead = 64 * 1024;

    /// <summary>
    /// Receives one invoice file (form field <c>file</c>). Answers 202 with the new id, or 200 when
    /// the same file was already received. Errors carry a code the site translates.
    /// </summary>
    [Function("UploadInvoice")]
    public async Task<IActionResult> UploadAsync(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "invoices")] HttpRequest request,
        CancellationToken cancellationToken)
    {
        if (!request.HasFormContentType)
        {
            return Problem(StatusCodes.Status400BadRequest, "multipart_required");
        }

        if (request.ContentLength > intake.MaxBytes + FormOverhead)
        {
            return Problem(StatusCodes.Status413PayloadTooLarge, "too_large");
        }

        var form = await request.ReadFormAsync(cancellationToken).ConfigureAwait(false);
        if (form.Files.GetFile("file") is not { } file)
        {
            return Problem(StatusCodes.Status400BadRequest, "file_required");
        }

        if (file.Length > intake.MaxBytes)
        {
            return Problem(StatusCodes.Status413PayloadTooLarge, "too_large");
        }

        var content = new byte[file.Length];
        await using (var stream = file.OpenReadStream())
        {
            await stream.ReadExactlyAsync(content, cancellationToken).ConfigureAwait(false);
        }

        var folderId = form["folderId"].ToString() is { Length: > 0 } folder ? folder : null;
        try
        {
            var result = await intake.AcceptAsync(file.FileName, content, uploadedBy: request.CallerName(), folderId, cancellationToken).ConfigureAwait(false);
            var status = result.Status == InvoiceStatus.Duplicate ? StatusCodes.Status200OK : StatusCodes.Status202Accepted;
            return ApiResults.Json(new UploadAnswer(result.Id, result.Status, result.DuplicateOf), status);
        }
        catch (UploadRejectedException rejected)
        {
            return rejected.Rejection switch
            {
                UploadRejection.TooLarge => Problem(StatusCodes.Status413PayloadTooLarge, "too_large"),
                UploadRejection.UnsupportedType => Problem(StatusCodes.Status415UnsupportedMediaType, "unsupported_type"),
                UploadRejection.UnknownFolder => Problem(StatusCodes.Status400BadRequest, "unknown_folder"),
                _ => Problem(StatusCodes.Status400BadRequest, "empty"),
            };
        }
    }

    /// <summary>One invoice at a time (host.json: batch size 1, no new batch until it finishes).</summary>
    [Function("ProcessInvoice")]
    public Task ProcessAsync([QueueTrigger(QueueNames.Invoices)] string invoiceId, CancellationToken cancellationToken) =>
        processor.ProcessAsync(invoiceId, cancellationToken);

    /// <summary>After the last delivery attempt the runtime moves the message here; the invoice goes to review.</summary>
    [Function("InvoiceGaveUp")]
    public Task GaveUpAsync([QueueTrigger(QueueNames.Poison)] string invoiceId, CancellationToken cancellationToken) =>
        processor.MarkFailedAsync(invoiceId, cancellationToken);

    private static JsonResult Problem(int status, string code) => ApiResults.Error(status, code);
}
