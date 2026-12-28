using System.Collections.Immutable;
using OdooInvoiceIntake.Core.Extraction;
using OdooInvoiceIntake.Core.Processing;
using OdooInvoiceIntake.Core.Validation;

namespace OdooInvoiceIntake.Core.Library;

/// <summary>The groups the dashboard counts, by the invoice's current status.</summary>
public enum ReportGroup
{
    /// <summary>Every invoice uploaded in the period: the sum of the other groups.</summary>
    Received,
    Posted,
    Review,
    Duplicate,

    /// <summary>In the queue or being read.</summary>
    Waiting,
    Discarded,
}

/// <summary>
/// Invoices uploaded in a period, optionally narrowed. The dashboard counts and the lists its
/// numbers open both use <see cref="Matches"/>, so a number and its list always agree.
/// </summary>
public sealed record ReportFilter(
    DateTimeOffset From,
    DateTimeOffset To,
    ReportGroup Group = ReportGroup.Received,
    ReviewReason? Reason = null,
    ExtractionSource? ResolvedBy = null)
{
    /// <summary>The most invoices one period may hold; a longer period is cut at the newest.</summary>
    public const int MaxRecords = 5000;

    public bool InPeriod(InvoiceRecord record) => record.UploadedAt >= From && record.UploadedAt < To;

    public bool Matches(InvoiceRecord record) =>
        InPeriod(record)
        && InGroup(record, Group)
        && (Reason is not { } reason || (record.Status == InvoiceStatus.NeedsReview && record.Issues.Any(i => i.Reason == reason)))
        && (ResolvedBy is not { } layer || record.ResolvedBy == layer);

    public static bool InGroup(InvoiceRecord record, ReportGroup group) => group switch
    {
        ReportGroup.Received => true,
        ReportGroup.Posted => record.Status == InvoiceStatus.Posted,
        ReportGroup.Review => record.Status == InvoiceStatus.NeedsReview,
        ReportGroup.Duplicate => record.Status == InvoiceStatus.Duplicate,
        ReportGroup.Waiting => record.Status is InvoiceStatus.Queued or InvoiceStatus.Processing,
        ReportGroup.Discarded => record.Status == InvoiceStatus.Discarded,
        _ => false,
    };
}

/// <summary>A configured free-tier limit; null where none is configured.</summary>
public sealed record QuotaLimit(int? PerDay = null, int? PerMonth = null);

/// <summary>
/// The free-tier limits of the reading services, as read in each service's console. None is
/// assumed: without a limit the dashboard shows only the calls made.
/// </summary>
public sealed record QuotaSettings
{
    public ImmutableDictionary<ExtractionSource, QuotaLimit> Limits { get; init; } = ImmutableDictionary<ExtractionSource, QuotaLimit>.Empty;

    /// <summary>Gemini counts its day in Pacific time; the other services are counted in UTC.</summary>
    public static TimeZoneInfo DayZone(ExtractionSource source) =>
        source == ExtractionSource.Gemini ? TimeZoneInfo.FindSystemTimeZoneById("America/Los_Angeles") : TimeZoneInfo.Utc;
}

public sealed record GroupCount(ReportGroup Group, int Count);

public sealed record ReasonCount(ReviewReason Reason, int Count);

public sealed record LayerCount(ExtractionSource Source, int Count);

/// <summary>Calls made to one reading service today and this month, against its limits.</summary>
public sealed record QuotaUsage(ExtractionSource Source, int Today, int Month, int? PerDay, int? PerMonth, DateTimeOffset DayStartedAt);

/// <summary>An invoice still waiting for someone or something.</summary>
public sealed record PendingItem(InvoiceSummary Invoice, ImmutableArray<ValidationIssue> Issues, DateTimeOffset? NextAttemptAt);

public sealed record DashboardReport(
    DateTimeOffset From,
    DateTimeOffset To,
    ImmutableArray<GroupCount> Groups,
    ImmutableArray<ReasonCount> Reasons,
    ImmutableArray<LayerCount> Layers,
    ImmutableArray<PendingItem> Oldest,
    ImmutableArray<QuotaUsage> Quotas,
    bool Truncated);

/// <summary>The dashboard's figures, worked out from the records alone.</summary>
public static class Dashboard
{
    public const int OldestCount = 10;

    /// <summary>The reading services that count against a quota; the QR code is read on the machine.</summary>
    public static readonly ImmutableArray<ExtractionSource> MeteredSources =
        [ExtractionSource.Gemini, ExtractionSource.Groq, ExtractionSource.DocumentIntelligence];

    /// <summary>From when <see cref="Build"/> needs the service calls: the earliest start of a counted day or month.</summary>
    public static DateTimeOffset CallsSince(DateTimeOffset now) =>
        MeteredSources.Select(source => DayStart(source, now)).Append(MonthStart(now)).Min();

    public static DashboardReport Build(
        DateTimeOffset from,
        DateTimeOffset to,
        IReadOnlyList<InvoiceRecord> uploaded,
        IReadOnlyList<InvoiceRecord> pending,
        IReadOnlyList<ServiceCall> calls,
        QuotaSettings quotas,
        DateTimeOffset now)
    {
        var period = new ReportFilter(from, to);
        var inPeriod = uploaded.Where(period.InPeriod).ToList();

        var groups = Enum.GetValues<ReportGroup>()
            .Select(group => new GroupCount(group, inPeriod.Count(r => ReportFilter.InGroup(r, group))))
            .ToImmutableArray();

        var reasons = inPeriod
            .Where(r => r.Status == InvoiceStatus.NeedsReview)
            .SelectMany(r => r.Issues.Select(i => i.Reason).Distinct())
            .GroupBy(reason => reason)
            .Select(g => new ReasonCount(g.Key, g.Count()))
            .OrderByDescending(c => c.Count).ThenBy(c => c.Reason)
            .ToImmutableArray();

        var layers = inPeriod
            .Where(r => r.ResolvedBy is not null)
            .GroupBy(r => r.ResolvedBy!.Value)
            .Select(g => new LayerCount(g.Key, g.Count()))
            .OrderByDescending(c => c.Count).ThenBy(c => c.Source)
            .ToImmutableArray();

        var oldest = pending
            .Where(r => r.Status is InvoiceStatus.NeedsReview or InvoiceStatus.Queued or InvoiceStatus.Processing)
            .OrderBy(r => r.UploadedAt)
            .Take(OldestCount)
            .Select(r => new PendingItem(InvoiceSummary.From(r), r.Issues, r.NextAttemptAt))
            .ToImmutableArray();

        var monthStart = MonthStart(now);
        var usage = MeteredSources.Select(source =>
        {
            var dayStart = DayStart(source, now);
            var limit = quotas.Limits.GetValueOrDefault(source);
            var mine = calls.Where(c => c.Source == source && c.At <= now).ToList();
            return new QuotaUsage(source, mine.Count(c => c.At >= dayStart), mine.Count(c => c.At >= monthStart), limit?.PerDay, limit?.PerMonth, dayStart);
        }).ToImmutableArray();

        return new DashboardReport(from, to, groups, reasons, layers, oldest, usage, uploaded.Count >= ReportFilter.MaxRecords);
    }

    public static DateTimeOffset DayStart(ExtractionSource source, DateTimeOffset now)
    {
        var zone = QuotaSettings.DayZone(source);
        var local = TimeZoneInfo.ConvertTime(now, zone);
        var midnight = local.Date;
        return new DateTimeOffset(midnight, zone.GetUtcOffset(midnight)).ToUniversalTime();
    }

    public static DateTimeOffset MonthStart(DateTimeOffset now)
    {
        var utc = now.ToUniversalTime();
        return new DateTimeOffset(utc.Year, utc.Month, 1, 0, 0, 0, TimeSpan.Zero);
    }
}

/// <summary>Reads what the dashboard needs: the period's invoices, the oldest pending ones and this month's service calls.</summary>
public sealed class DashboardService(ILibraryStore library, TimeProvider time, QuotaSettings quotas)
{
    public async Task<DashboardReport> BuildAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var uploaded = await library.UploadedBetweenAsync(from, to, ReportFilter.MaxRecords, cancellationToken).ConfigureAwait(false);
        var pending = await library.PendingAsync(Dashboard.OldestCount, cancellationToken).ConfigureAwait(false);
        var calls = await library.CallsSinceAsync(Dashboard.CallsSince(now), cancellationToken).ConfigureAwait(false);
        return Dashboard.Build(from, to, uploaded, pending, calls, quotas, now);
    }
}
