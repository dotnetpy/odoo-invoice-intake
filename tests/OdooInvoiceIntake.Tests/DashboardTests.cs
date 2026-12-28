using System.Collections.Immutable;
using OdooInvoiceIntake.Core.Extraction;
using OdooInvoiceIntake.Core.Library;
using OdooInvoiceIntake.Core.Processing;
using OdooInvoiceIntake.Core.Validation;
using OdooInvoiceIntake.Tests.Support;

namespace OdooInvoiceIntake.Tests;

public sealed class DashboardTests
{
    private static readonly DateTimeOffset From = new(2024, 6, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset To = new(2024, 7, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Now = new(2024, 6, 30, 12, 0, 0, TimeSpan.Zero);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static int _next;

    private static InvoiceRecord Record(
        InvoiceStatus status,
        DateTimeOffset? uploadedAt = null,
        ExtractionSource? resolvedBy = null,
        params ReviewReason[] reasons) => new()
        {
            Id = $"inv{Interlocked.Increment(ref _next):D4}",
            FileName = "f.pdf",
            MediaType = "application/pdf",
            Sha256 = "x",
            UploadedAt = uploadedAt ?? From.AddDays(10),
            Status = status,
            ResolvedBy = resolvedBy,
            Issues = [.. reasons.Select(r => new ValidationIssue(r))],
        };

    private static readonly InvoiceRecord[] Month =
    [
        Record(InvoiceStatus.Posted, resolvedBy: ExtractionSource.Qr),
        Record(InvoiceStatus.Posted, resolvedBy: ExtractionSource.Qr),
        Record(InvoiceStatus.Posted, resolvedBy: ExtractionSource.Manual),
        Record(InvoiceStatus.NeedsReview, From.AddDays(2), ExtractionSource.Gemini, ReviewReason.TotalsMismatch),
        Record(InvoiceStatus.NeedsReview, From.AddDays(1), null, ReviewReason.Unreadable),
        Record(InvoiceStatus.NeedsReview, From.AddDays(3), ExtractionSource.DocumentIntelligence, ReviewReason.TotalsMismatch, ReviewReason.MissingSupplier),
        Record(InvoiceStatus.Duplicate, resolvedBy: ExtractionSource.Qr),
        Record(InvoiceStatus.Queued),
        Record(InvoiceStatus.Processing),
        Record(InvoiceStatus.Discarded),
    ];

    private static DashboardReport Build(IReadOnlyList<ServiceCall>? calls = null, QuotaSettings? quotas = null) =>
        Dashboard.Build(From, To, Month, Month, calls ?? [], quotas ?? new QuotaSettings(), Now);

    [Fact]
    public void Each_group_counts_the_invoices_in_its_status_and_they_add_up_to_the_received()
    {
        var groups = Build().Groups.ToDictionary(g => g.Group, g => g.Count);

        Assert.Equal(10, groups[ReportGroup.Received]);
        Assert.Equal((3, 3, 1, 2, 1), (groups[ReportGroup.Posted], groups[ReportGroup.Review], groups[ReportGroup.Duplicate], groups[ReportGroup.Waiting], groups[ReportGroup.Discarded]));
        Assert.Equal(groups[ReportGroup.Received], groups.Where(g => g.Key != ReportGroup.Received).Sum(g => g.Value));
    }

    [Fact]
    public void Invoices_outside_the_period_are_not_counted()
    {
        var report = Dashboard.Build(From, To, [Record(InvoiceStatus.Posted, To), Record(InvoiceStatus.Posted, From.AddTicks(-1)), Record(InvoiceStatus.Posted, From)], [], [], new QuotaSettings(), Now);

        Assert.Equal(1, report.Groups.Single(g => g.Group == ReportGroup.Received).Count);
    }

    [Fact]
    public void Reasons_count_each_invoice_in_review_once_most_frequent_first() =>
        Assert.Equal(
            [new ReasonCount(ReviewReason.TotalsMismatch, 2), new ReasonCount(ReviewReason.Unreadable, 1), new ReasonCount(ReviewReason.MissingSupplier, 1)],
            Build().Reasons);

    [Fact]
    public void Layers_count_the_layer_that_completed_each_reading() =>
        Assert.Equal(
            [new LayerCount(ExtractionSource.Qr, 3), new LayerCount(ExtractionSource.DocumentIntelligence, 1), new LayerCount(ExtractionSource.Gemini, 1), new LayerCount(ExtractionSource.Manual, 1)],
            Build().Layers);

    [Fact]
    public void The_oldest_pending_invoices_come_first_and_settled_ones_are_left_out()
    {
        var oldest = Build().Oldest;

        Assert.Equal(5, oldest.Length);
        Assert.Equal(Month[4].Id, oldest[0].Invoice.Id);
        Assert.All(oldest, item => Assert.True(item.Invoice.Status is InvoiceStatus.NeedsReview or InvoiceStatus.Queued or InvoiceStatus.Processing));
        Assert.Equal([ReviewReason.Unreadable], oldest[0].Issues.Select(i => i.Reason));
    }

    [Fact]
    public void Gemini_calls_count_by_the_pacific_day_and_the_others_by_the_utc_day()
    {
        // 06:00 UTC on 30 June is still 29 June in California (UTC-7 in summer).
        var calls = new ServiceCall[]
        {
            new(ExtractionSource.Gemini, new(2024, 6, 30, 6, 0, 0, TimeSpan.Zero)),
            new(ExtractionSource.Gemini, new(2024, 6, 30, 8, 0, 0, TimeSpan.Zero)),
            new(ExtractionSource.Groq, new(2024, 6, 30, 6, 0, 0, TimeSpan.Zero)),
            new(ExtractionSource.Groq, new(2024, 6, 29, 23, 0, 0, TimeSpan.Zero)),
            new(ExtractionSource.DocumentIntelligence, new(2024, 5, 31, 23, 0, 0, TimeSpan.Zero)),
            new(ExtractionSource.DocumentIntelligence, new(2024, 6, 2, 0, 0, 0, TimeSpan.Zero)),
        };
        var quotas = new QuotaSettings { Limits = new Dictionary<ExtractionSource, QuotaLimit> { [ExtractionSource.Gemini] = new(PerDay: 20) }.ToImmutableDictionary() };

        var usage = Build(calls, quotas).Quotas.ToDictionary(q => q.Source);

        Assert.Equal((1, 2, 20), (usage[ExtractionSource.Gemini].Today, usage[ExtractionSource.Gemini].Month, usage[ExtractionSource.Gemini].PerDay));
        Assert.Equal(new DateTimeOffset(2024, 6, 30, 7, 0, 0, TimeSpan.Zero), usage[ExtractionSource.Gemini].DayStartedAt);
        Assert.Equal((1, 2), (usage[ExtractionSource.Groq].Today, usage[ExtractionSource.Groq].Month));
        Assert.Equal((0, 1, (int?)null), (usage[ExtractionSource.DocumentIntelligence].Today, usage[ExtractionSource.DocumentIntelligence].Month, usage[ExtractionSource.DocumentIntelligence].PerMonth));
    }

    [Fact]
    public void Calls_are_read_from_the_earliest_counted_day_or_month()
    {
        // 1 July 03:00 UTC: the month starts at 00:00 UTC, the Pacific day on 30 June at 07:00 UTC.
        var now = new DateTimeOffset(2024, 7, 1, 3, 0, 0, TimeSpan.Zero);

        Assert.Equal(new DateTimeOffset(2024, 6, 30, 7, 0, 0, TimeSpan.Zero), Dashboard.CallsSince(now));
    }

    [Fact]
    public async Task Every_number_opens_a_list_with_exactly_those_invoices()
    {
        var rig = new ProcessingRig();
        foreach (var record in Month)
        {
            await rig.Store.CreateAsync(record, Token);
        }

        var report = await rig.DashboardService().BuildAsync(From, To, Token);
        var library = rig.LibraryService();
        async Task<int> Listed(ReportFilter filter) =>
            (await library.ListAsync(new InvoiceQuery(LibraryView.Report, Report: filter), Token)).Count;

        foreach (var group in report.Groups)
        {
            Assert.Equal(group.Count, await Listed(new ReportFilter(From, To, group.Group)));
        }

        foreach (var reason in report.Reasons)
        {
            Assert.Equal(reason.Count, await Listed(new ReportFilter(From, To, ReportGroup.Review, reason.Reason)));
        }

        foreach (var layer in report.Layers)
        {
            Assert.Equal(layer.Count, await Listed(new ReportFilter(From, To, ResolvedBy: layer.Source)));
        }
    }

    [Fact]
    public async Task Processing_records_the_service_calls_and_the_layer_that_resolved()
    {
        var gemini = new FakeReader(ExtractionSource.Gemini, Core.Reading.ReadOutcome.Read(Readings.Complete(ExtractionSource.Gemini)));
        var rig = new ProcessingRig(qr: new FakeQrScanner(), readers: gemini);
        rig.Odoo.Partners["501234560"] = 42;
        var id = await rig.UploadAsync(ProcessingRig.JpegBytes, "foto.jpg");

        await rig.ProcessAsync(id);

        Assert.Equal(InvoiceStatus.Posted, rig[id].Status);
        Assert.Equal(ExtractionSource.Gemini, rig[id].ResolvedBy);
        Assert.Equal([new ServiceCall(ExtractionSource.Gemini, ProcessingRig.Start)], rig[id].Calls);
    }

    [Fact]
    public async Task A_qr_reading_is_not_a_service_call()
    {
        var rig = new ProcessingRig();
        var id = await rig.KnownSupplierInvoiceAsync();

        await rig.ProcessAsync(id);

        Assert.Equal(ExtractionSource.Qr, rig[id].ResolvedBy);
        Assert.Empty(rig[id].Calls);
    }
}
