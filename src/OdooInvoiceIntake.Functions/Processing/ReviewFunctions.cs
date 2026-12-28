using System.Globalization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Azure.Functions.Worker;
using OdooInvoiceIntake.Core.Extraction;
using OdooInvoiceIntake.Core.Library;
using OdooInvoiceIntake.Core.Validation;
using OdooInvoiceIntake.Functions.Security;
using static OdooInvoiceIntake.Functions.Processing.ApiResults;

namespace OdooInvoiceIntake.Functions.Processing;

/// <summary>
/// Corrections in review and the dashboard. A correction only sends the invoice back to
/// processing: the draft is prepared there, after the same checks as any other invoice.
/// </summary>
public sealed class ReviewFunctions(ReviewService review, DashboardService dashboard)
{
    /// <summary>Checks typed values; with <c>submit</c> saves them and sends the invoice back to processing.</summary>
    [Function("CorrectInvoice")]
    public async Task<IActionResult> CorrectAsync(
        [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "invoices/{id}/correct")] HttpRequest request,
        string id,
        CancellationToken cancellationToken)
    {
        if (await ReadAsync(request, ApiJsonContext.Default.CorrectionRequest, cancellationToken).ConfigureAwait(false) is not { } body
            || (!body.Fields.IsDefault && body.Fields.Length > 50)
            || body.VatLines is { IsDefault: false, Length: > 20 })
        {
            return Error(StatusCodes.Status400BadRequest, "invalid");
        }

        var answer = await review.CorrectAsync(id, body, request.CallerName(), cancellationToken).ConfigureAwait(false);
        return answer.Result switch
        {
            LibraryResult.Done or LibraryResult.Invalid => Json(answer),
            var other => From(other),
        };
    }

    /// <summary>The figures for invoices uploaded from <c>from</c> up to <c>to</c> (ISO 8601 times).</summary>
    [Function("Dashboard")]
    public async Task<IActionResult> DashboardAsync(
        [HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "dashboard")] HttpRequest request,
        CancellationToken cancellationToken) =>
        ReportQuery.TryParse(request.Query, out var filter)
            ? Json(await dashboard.BuildAsync(filter.From, filter.To, cancellationToken).ConfigureAwait(false))
            : Error(StatusCodes.Status400BadRequest, "invalid_period");
}

/// <summary>The period and filters of a dashboard number, from the query string.</summary>
internal static class ReportQuery
{
    public static readonly TimeSpan MaxPeriod = TimeSpan.FromDays(400);

    public static bool TryParse(IQueryCollection query, out ReportFilter filter)
    {
        filter = null!;
        if (!Time(query["from"], out var from) || !Time(query["to"], out var to) || to <= from || to - from > MaxPeriod)
        {
            return false;
        }

        ReportGroup group = ReportGroup.Received;
        ReviewReason? reason = null;
        ExtractionSource? layer = null;
        if ((query["group"].ToString() is { Length: > 0 } g && !Parse(g, out group))
            || (query["reason"].ToString() is { Length: > 0 } r && !Parse(r, out reason))
            || (query["layer"].ToString() is { Length: > 0 } l && !Parse(l, out layer)))
        {
            return false;
        }

        filter = new ReportFilter(from, to, group, reason, layer);
        return true;
    }

    private static bool Time(string? text, out DateTimeOffset value) =>
        DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out value);

    private static bool Parse<T>(string text, out T value)
        where T : struct, Enum =>
        Enum.TryParse(text, ignoreCase: true, out value) && Enum.IsDefined(value);

    private static bool Parse<T>(string text, out T? value)
        where T : struct, Enum
    {
        value = Parse(text, out T parsed) ? parsed : null;
        return value is not null;
    }
}
