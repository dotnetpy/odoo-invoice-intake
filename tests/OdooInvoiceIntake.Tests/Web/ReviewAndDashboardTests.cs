using System.Net;
using System.Text;
using System.Text.Json;
using Bunit;
using OdooInvoiceIntake.Core.Extraction;
using OdooInvoiceIntake.Core.Library;
using OdooInvoiceIntake.Core.Processing;
using OdooInvoiceIntake.Core.Validation;
using OdooInvoiceIntake.Web.Pages;
using OdooInvoiceIntake.Web.Services;

namespace OdooInvoiceIntake.Tests.Web;

public sealed class ReviewAndDashboardTests : IAsyncDisposable
{
    private static readonly DateTimeOffset From = new(2024, 5, 31, 23, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset To = new(2024, 6, 30, 23, 0, 0, TimeSpan.Zero);

    private BunitContext? _context;

    public async ValueTask DisposeAsync()
    {
        if (_context is not null)
        {
            await _context.DisposeAsync();
        }
    }

    private BunitContext Use(FakeApi api) => _context = SiteRig.Context(api);

    private static InvoiceDetail Detail(InvoiceStatus status = InvoiceStatus.NeedsReview) => new(
        SiteRig.Invoice("r1", "fatura-sintetica.pdf", status, reasons: [ReviewReason.TotalsMismatch]),
        [
            new FieldValue(InvoiceField.SupplierNif, "501234560", ExtractionSource.Gemini, 0.95),
            new FieldValue(InvoiceField.Total, "150.00", ExtractionSource.Gemini, 0.9),
            new FieldValue(InvoiceField.IssueDate, "2024-06-01", ExtractionSource.Gemini, 0.95),
        ],
        [],
        [new ValidationIssue(ReviewReason.TotalsMismatch)],
        [],
        [],
        null,
        null,
        [new FieldCorrection(InvoiceField.DocumentNumber, "FT A/9", "FT A/1", "ana", SiteRig.Now)],
        ExtractionSource.Gemini,
        [new VatLine(100.00m, 23.00m, 23m)]);

    private static FakeApi ReviewApi(Func<HttpRequestMessage, (HttpStatusCode, string)> correct) => SiteRig.Api(SiteRig.Invoice("r1", "a.pdf", InvoiceStatus.NeedsReview), SiteRig.Invoice("r2", "b.pdf", InvoiceStatus.NeedsReview))
        .On("GET /api/invoices/r1", SiteRig.Json(Detail(), ApiJsonContext.Default.InvoiceDetail))
        .On("GET /api/invoices/r1/file", "%PDF-1.7 sintético")
        .On("POST /api/invoices/r1/correct", correct);

    private static (HttpStatusCode, string) Answer(CorrectionAnswer answer) =>
        (HttpStatusCode.OK, SiteRig.Json(answer, ApiJsonContext.Default.CorrectionAnswer));

    [Fact]
    public void The_review_shows_the_document_the_fields_with_their_source_and_the_corrections()
    {
        var api = ReviewApi(_ => Answer(new(LibraryResult.Done, [], [], Detail())));
        var context = Use(api);
        var module = context.JSInterop.SetupModule("./js/library.js");
        module.Mode = JSRuntimeMode.Loose;
        module.Setup<string>("objectUrl", _ => true).SetResult("blob:documento");

        var page = context.Render<Review>(p => p.Add(r => r.Id, "r1"));
        page.WaitForAssertion(() => Assert.NotEmpty(page.FindAll("iframe.document-frame")));

        // The original is read through the API (with the session's token) and shown from a local address.
        Assert.Equal("blob:documento", page.Find("iframe.document-frame").GetAttribute("src"));
        Assert.Contains(api.Calls, c => c.Call == "GET /api/invoices/r1/file");
        Assert.Equal("150,00", page.Find("#field-Total").GetAttribute("value"));
        Assert.Equal("2024-06-01", page.Find("#field-IssueDate").GetAttribute("value"));
        Assert.Contains("Gemini · 90", page.Find("#field-Total-info").TextContent, StringComparison.Ordinal);
        Assert.Contains("The net amounts plus VAT do not add up to the total.", page.Markup, StringComparison.Ordinal);
        Assert.Contains("FT A/9 → FT A/1", page.Markup, StringComparison.Ordinal);
        Assert.Contains("1 of 2", page.Markup, StringComparison.Ordinal);
    }

    [Fact]
    public void Checking_sends_only_the_changed_fields_and_shows_the_field_errors()
    {
        var api = ReviewApi(_ => Answer(new(LibraryResult.Invalid, [new FieldError(InvoiceField.Total, "invalid_amount")], [], null)));
        var context = Use(api);
        var page = context.Render<Review>(p => p.Add(r => r.Id, "r1"));
        page.WaitForAssertion(() => Assert.NotEmpty(page.FindAll("#field-Total")));

        page.Find("#field-Total").Change("cento");
        page.FindAll("fluent-button").First(b => b.TextContent.Contains("Check", StringComparison.Ordinal)).Click();

        page.WaitForAssertion(() => Assert.Contains("Invalid amount. Type a positive amount", page.Find("#field-Total-info").TextContent, StringComparison.Ordinal));
        var body = api.Calls.Single(c => c.Call.StartsWith("POST", StringComparison.Ordinal)).Body!;
        var request = JsonSerializer.Deserialize(body, ApiJsonContext.Default.CorrectionRequest)!;
        Assert.Equal([new FieldEdit(InvoiceField.Total, "cento")], request.Fields);
        Assert.Null(request.VatLines);
        Assert.False(request.Submit);
        Assert.Equal("true", page.Find("#field-Total").GetAttribute("aria-invalid"));
    }

    [Fact]
    public void Sending_a_good_correction_says_what_happens_next()
    {
        var queued = Detail() with { Summary = SiteRig.Invoice("r1", "fatura-sintetica.pdf", InvoiceStatus.Queued) };
        var context = Use(ReviewApi(_ => Answer(new(LibraryResult.Done, [], [], queued))));
        var page = context.Render<Review>(p => p.Add(r => r.Id, "r1"));
        page.WaitForAssertion(() => Assert.NotEmpty(page.FindAll("#field-Total")));

        page.Find("#field-Total").Change("123,00");
        page.Find("form.correction").Submit();

        page.WaitForAssertion(() => Assert.Contains("Corrections saved", page.Markup, StringComparison.Ordinal));
        Assert.Contains("Review the next one", page.Markup, StringComparison.Ordinal);
        Assert.NotNull(page.Find("fieldset").GetAttribute("disabled"));
    }

    [Fact]
    public void A_posted_invoice_is_shown_without_editing()
    {
        var api = SiteRig.Api().On("GET /api/invoices/r1", SiteRig.Json(Detail(InvoiceStatus.Posted), ApiJsonContext.Default.InvoiceDetail));
        var context = Use(api);

        var page = context.Render<Review>(p => p.Add(r => r.Id, "r1"));

        page.WaitForAssertion(() => Assert.Contains("Make any changes in Odoo", page.Markup, StringComparison.Ordinal));
        Assert.DoesNotContain("Save and send", page.Markup, StringComparison.Ordinal);
    }

    private static DashboardReport Report() => new(
        From,
        To,
        [new(ReportGroup.Received, 6), new(ReportGroup.Posted, 3), new(ReportGroup.Review, 2), new(ReportGroup.Duplicate, 1), new(ReportGroup.Waiting, 0), new(ReportGroup.Discarded, 0)],
        [new(ReviewReason.TotalsMismatch, 2)],
        [new(ExtractionSource.Qr, 4), new(ExtractionSource.Gemini, 1)],
        [new PendingItem(SiteRig.Invoice("p1", "antiga.pdf", InvoiceStatus.NeedsReview, reasons: [ReviewReason.MissingDate]), [new ValidationIssue(ReviewReason.MissingDate)], null)],
        [new(ExtractionSource.Gemini, 3, 10, 20, null, SiteRig.Now), new(ExtractionSource.Groq, 0, 1, null, null, SiteRig.Now), new(ExtractionSource.DocumentIntelligence, 0, 4, null, 500, SiteRig.Now)],
        false);

    [Fact]
    public void Every_dashboard_number_links_to_its_list()
    {
        var api = SiteRig.Api().On("GET /api/dashboard?", SiteRig.Json(Report(), ApiJsonContext.Default.DashboardReport));
        var context = Use(api);

        var page = context.Render<OdooInvoiceIntake.Web.Pages.Dashboard>();
        page.WaitForAssertion(() => Assert.NotEmpty(page.FindAll(".stat a")));

        var posted = page.FindAll(".stat a").Single(a => a.TextContent.Contains("Sent to Odoo", StringComparison.Ordinal));
        var filter = ReportLinks.Parse(new Uri("http://x/" + posted.GetAttribute("href")).Query)!;
        Assert.Equal((From, To, ReportGroup.Posted), (filter.From, filter.To, filter.Group));
        Assert.Contains("3", posted.TextContent, StringComparison.Ordinal);

        var reason = ReportLinks.Parse(new Uri("http://x/" + page.Find(".bar-row").GetAttribute("href")).Query)!;
        Assert.Equal((ReportGroup.Review, ReviewReason.TotalsMismatch), (reason.Group, reason.Reason));
        Assert.Contains("In Review, type the date from the document.", page.Markup, StringComparison.Ordinal);
        Assert.Contains("3 of 20 (15", page.Markup, StringComparison.Ordinal);
        Assert.Contains("4 of 500", page.Markup, StringComparison.Ordinal);

        // The month as of the fixed time, in the display zone.
        Assert.Contains("GET /api/dashboard?from=2024-05-31T23%3A00%3A00.0000000%2B00%3A00&to=", api.Calls.Select(c => c.Call).First(c => c.Contains("dashboard", StringComparison.Ordinal)), StringComparison.Ordinal);
    }

    [Fact]
    public void A_dashboard_that_cannot_load_says_how_to_go_on()
    {
        var context = Use(SiteRig.Api().On("GET /api/dashboard?", _ => throw new HttpRequestException("down")));

        var page = context.Render<OdooInvoiceIntake.Web.Pages.Dashboard>();

        page.WaitForAssertion(() => Assert.Contains("Check your connection and try again.", page.Markup, StringComparison.Ordinal));
        Assert.Contains("Try again", page.Markup, StringComparison.Ordinal);
    }

    [Fact]
    public void Report_links_survive_the_round_trip()
    {
        var filter = new ReportFilter(From, To, ReportGroup.Review, ReviewReason.UnknownVatRate, ExtractionSource.Groq);

        Assert.Equal(filter, ReportLinks.Parse("?" + ReportLinks.Query(filter)));
        Assert.Null(ReportLinks.Parse("?from=x&to=y"));
        Assert.Null(ReportLinks.Parse($"?{ReportLinks.Query(filter with { Group = ReportGroup.Received })}&group=nope"));
        Assert.Null(ReportLinks.Parse($"?{ReportLinks.Query(filter with { Group = ReportGroup.Received })}&group=42"));
        Assert.Equal("Needs review: VAT rate without a tax · 01/06/2024 to 30/06/2024", ReportLinks.Title(filter));
    }

    [Fact]
    public void Presets_are_whole_days_in_the_display_zone()
    {
        var presets = Period.Presets(SiteRig.Now).ToDictionary(p => p.Key);

        Assert.Equal((new DateTimeOffset(2024, 6, 29, 23, 0, 0, TimeSpan.Zero), new DateTimeOffset(2024, 6, 30, 23, 0, 0, TimeSpan.Zero)), (presets["today"].From, presets["today"].To));
        Assert.Equal(From, presets["this-month"].From);
        Assert.Equal((new DateTimeOffset(2024, 4, 30, 23, 0, 0, TimeSpan.Zero), From), (presets["last-month"].From, presets["last-month"].To));
    }

    [Fact]
    public void The_csv_opens_in_a_portuguese_spreadsheet_and_cannot_run_formulas()
    {
        var invoices = new[]
        {
            SiteRig.Invoice("a", "=SUM(A1)", InvoiceStatus.NeedsReview, supplier: "Loja; \"Central\"", total: 1234.5m, reasons: [ReviewReason.TotalsMismatch]),
        };

        var bytes = CsvExport.Build(invoices);

        Assert.Equal(Encoding.UTF8.GetPreamble(), bytes[..3]);
        var lines = Encoding.UTF8.GetString(bytes[3..]).Split("\r\n");
        Assert.StartsWith("Name;Status;Uploaded;Supplier", lines[0], StringComparison.Ordinal);
        Assert.StartsWith("'=SUM(A1);Needs review;30/06/2024 10:00;\"Loja; \"\"Central\"\"\";501234560;FT A/1;01/06/2024;1234,50;Totals do not match;", lines[1], StringComparison.Ordinal);
        Assert.Equal("invoices-2024-06-01-to-2024-06-30.csv", CsvExport.FileName(From, To));
    }
}
