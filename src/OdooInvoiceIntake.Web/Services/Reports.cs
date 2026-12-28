using System.Globalization;
using System.Text;
using OdooInvoiceIntake.Core;
using OdooInvoiceIntake.Core.Extraction;
using OdooInvoiceIntake.Core.Library;
using OdooInvoiceIntake.Core.Validation;

namespace OdooInvoiceIntake.Web.Services;

/// <summary>A dashboard period: whole days in the display zone, the end not included.</summary>
public sealed record Period(string Key, string Label, DateTimeOffset From, DateTimeOffset To)
{
    public const string Custom = "custom";

    /// <summary>The ready-made periods, as of <paramref name="now"/>.</summary>
    public static IReadOnlyList<Period> Presets(DateTimeOffset now)
    {
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, BusinessClock.DisplayZone).DateTime);
        var tomorrow = today.AddDays(1);
        var month = new DateOnly(today.Year, today.Month, 1);
        return
        [
            Days("today", "Today", today, tomorrow),
            Days("7-days", "Last 7 days", today.AddDays(-6), tomorrow),
            Days("30-days", "Last 30 days", today.AddDays(-29), tomorrow),
            Days("this-month", "This month", month, tomorrow),
            Days("last-month", "Last month", month.AddMonths(-1), month),
        ];
    }

    /// <summary>From the first day to the last, both included.</summary>
    public static Period Days(string key, string label, DateOnly first, DateOnly endExclusive) =>
        new(key, label, Start(first), Start(endExclusive));

    public static DateTimeOffset Start(DateOnly day)
    {
        var midnight = day.ToDateTime(TimeOnly.MinValue);
        return new DateTimeOffset(midnight, BusinessClock.DisplayZone.GetUtcOffset(midnight)).ToUniversalTime();
    }

    /// <summary>The day a time falls on, in the display zone.</summary>
    public static DateOnly Day(DateTimeOffset time) => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(time, BusinessClock.DisplayZone).DateTime);

    /// <summary>The last day included: the day before the end.</summary>
    public static DateOnly LastDay(DateTimeOffset to) => Day(to).AddDays(-1);
}

/// <summary>The addresses behind the dashboard numbers, and their titles.</summary>
public static class ReportLinks
{
    public const string PagePath = "report";

    public static string Query(ReportFilter filter)
    {
        var query = new StringBuilder()
            .Append("from=").Append(Uri.EscapeDataString(filter.From.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture)))
            .Append("&to=").Append(Uri.EscapeDataString(filter.To.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture)));
        if (filter.Group != ReportGroup.Received)
        {
            query.Append("&group=").Append(filter.Group.ToString().ToLowerInvariant());
        }

        if (filter.Reason is { } reason)
        {
            query.Append("&reason=").Append(reason);
        }

        if (filter.ResolvedBy is { } layer)
        {
            query.Append("&layer=").Append(layer);
        }

        return query.ToString();
    }

    public static string Page(ReportFilter filter) => $"{PagePath}?{Query(filter)}";

    /// <summary>The filter in a page address's query string; null when it is missing or broken.</summary>
    public static ReportFilter? Parse(string? query)
    {
        var values = (query ?? "").TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(pair => pair.Split('=', 2))
            .Where(pair => pair.Length == 2)
            .GroupBy(pair => pair[0], StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => Uri.UnescapeDataString(g.First()[1]), StringComparer.Ordinal);
        if (!Time(values.GetValueOrDefault("from"), out var from) || !Time(values.GetValueOrDefault("to"), out var to) || to <= from)
        {
            return null;
        }

        var group = ReportGroup.Received;
        ReviewReason? reason = null;
        ExtractionSource? layer = null;
        if ((values.TryGetValue("group", out var g) && !(Enum.TryParse(g, ignoreCase: true, out group) && Enum.IsDefined(group)))
            || (values.TryGetValue("reason", out var r) && !TryEnum(r, out reason))
            || (values.TryGetValue("layer", out var l) && !TryEnum(l, out layer)))
        {
            return null;
        }

        return new ReportFilter(from, to, group, reason, layer);
    }

    public static string Title(ReportFilter filter)
    {
        var what = filter switch
        {
            { Reason: { } reason } => $"Needs review: {Texts.ReasonLabel(reason)}",
            { ResolvedBy: { } layer } => $"Completed by {Texts.Source(layer)}",
            _ => Texts.Group(filter.Group),
        };
        return $"{what} · {PeriodText(filter.From, filter.To)}";
    }

    public static string PeriodText(DateTimeOffset from, DateTimeOffset to)
    {
        var first = Period.Day(from);
        var last = Period.LastDay(to);
        return first == last ? Texts.Date(first) : $"{Texts.Date(first)} to {Texts.Date(last)}";
    }

    private static bool Time(string? text, out DateTimeOffset value) =>
        DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out value);

    private static bool TryEnum<T>(string text, out T? value)
        where T : struct, Enum
    {
        value = Enum.TryParse<T>(text, ignoreCase: true, out var parsed) && Enum.IsDefined(parsed) ? parsed : null;
        return value is not null;
    }
}

/// <summary>
/// A list of invoices as a CSV file for a spreadsheet in Portugal: semicolons, decimal commas,
/// UTF-8 with a byte order mark. Text that a spreadsheet would run as a formula is quoted as text.
/// </summary>
public static class CsvExport
{
    public static readonly string[] Header =
    [
        "Name", "Status", "Uploaded", "Supplier", "Supplier VAT number", "Number", "Invoice date",
        "Total", "Reasons", "Next step", "Completed by", "Odoo draft",
    ];

    public static byte[] Build(IEnumerable<InvoiceSummary> invoices)
    {
        var csv = new StringBuilder();
        Row(csv, Header);
        foreach (var invoice in invoices)
        {
            Row(csv,
            [
                invoice.Name,
                Texts.Status(invoice.Status),
                Texts.Time(invoice.UploadedAt),
                invoice.SupplierName ?? "",
                invoice.SupplierNif ?? "",
                invoice.DocumentNumber ?? "",
                Texts.Date(invoice.IssueDate),
                invoice.Total is { } total ? total.ToString("0.00", Texts.Culture) : "",
                string.Join(" | ", invoice.Reasons.Select(Texts.ReasonLabel)),
                string.Join(" | ", invoice.Reasons.Select(r => Texts.Reason(r).NextStep).Distinct()),
                invoice.ResolvedBy is { } layer ? Texts.Source(layer) : "",
                invoice.OdooBillId?.ToString(CultureInfo.InvariantCulture) ?? "",
            ]);
        }

        return [.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes(csv.ToString())];
    }

    public static string FileName(DateTimeOffset from, DateTimeOffset to) =>
        string.Create(CultureInfo.InvariantCulture, $"invoices-{Period.Day(from):yyyy-MM-dd}-to-{Period.LastDay(to):yyyy-MM-dd}.csv");

    private static void Row(StringBuilder csv, IEnumerable<string> cells)
    {
        csv.AppendJoin(';', cells.Select(Cell)).Append("\r\n");
    }

    private static string Cell(string value)
    {
        if (value.Length > 0 && value[0] is '=' or '+' or '-' or '@' or '\t' or '\r')
        {
            value = "'" + value;
        }

        return value.IndexOfAny([';', '"', '\n', '\r']) >= 0 ? $"\"{value.Replace("\"", "\"\"", StringComparison.Ordinal)}\"" : value;
    }
}
