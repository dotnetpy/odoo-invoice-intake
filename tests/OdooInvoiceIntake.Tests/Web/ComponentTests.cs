using System.Collections.Immutable;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using OdooInvoiceIntake.Core.Extraction;
using OdooInvoiceIntake.Core.Library;
using OdooInvoiceIntake.Core.Processing;
using OdooInvoiceIntake.Core.Tax;
using OdooInvoiceIntake.Core.Validation;
using OdooInvoiceIntake.Web.Components;
using OdooInvoiceIntake.Web.Pages;
using OdooInvoiceIntake.Web.Services;

namespace OdooInvoiceIntake.Tests.Web;

public sealed class ComponentTests : IAsyncDisposable
{
    private BunitContext? _context;

    private static readonly InvoiceSummary Review = SiteRig.Invoice("r1", "revisao.pdf", InvoiceStatus.NeedsReview,
        reasons: [ReviewReason.TotalsMismatch]);

    private static readonly InvoiceSummary Posted = SiteRig.Invoice("p1", "lancada.pdf", InvoiceStatus.Posted);

    private static readonly InvoiceSummary Reading = SiteRig.Invoice("q1", "na-fila.pdf", InvoiceStatus.Queued, supplier: null, total: null);

    [Fact]
    public void Status_badge_names_the_status()
    {
        var context = Use(SiteRig.Api());
        var badge = context.Render<StatusBadge>(p => p.Add(b => b.Status, InvoiceStatus.NeedsReview));

        Assert.Contains("Needs review", badge.Markup, StringComparison.Ordinal);
    }

    [Fact]
    public void Details_explain_the_review_reason_and_the_next_step()
    {
        var context = Use(SiteRig.Api());
        var pane = context.Render<DetailsPane>(p => p.Add(d => d.Summary, Review));

        Assert.Contains("The net amounts plus VAT do not add up to the total.", pane.Markup, StringComparison.Ordinal);
        Assert.Contains("In Review, correct the net amounts, the VAT or the total from the document.", pane.Markup, StringComparison.Ordinal);
        Assert.Contains("Review and correct", pane.Find("a.review-link").TextContent, StringComparison.Ordinal);
    }

    [Fact]
    public void Details_of_a_dry_run_show_the_draft_that_was_not_written()
    {
        var summary = SiteRig.Invoice("d1", "dry-run.pdf", InvoiceStatus.NeedsReview, reasons: [ReviewReason.DryRun]);
        var plan = new BillPlan(null, "PT501234560", "Fornecedor Sintético Lda", "FT A/1", new DateOnly(2024, 6, 1),
            [new BillLine("IVA 23%", 100m, [5])], "");
        var detail = new InvoiceDetail(summary,
            [new FieldValue(InvoiceField.Total, "123.00", ExtractionSource.Qr, null)], [], [], [], [], plan, null, [], ExtractionSource.Qr);
        var context = Use(SiteRig.Api());
        var pane = context.Render<DetailsPane>(p => p.Add(d => d.Summary, summary).Add(d => d.Detail, detail));

        Assert.Contains("Draft that would be created in Odoo", pane.Markup, StringComparison.Ordinal);
        Assert.Contains("new in Odoo", pane.Markup, StringComparison.Ordinal);
        Assert.Contains("AT QR code", pane.Markup, StringComparison.Ordinal);
        Assert.Contains("Dry run", pane.Markup, StringComparison.Ordinal);
    }

    [Fact]
    public void A_duplicate_refused_at_upload_offers_no_original()
    {
        var duplicate = SiteRig.Invoice("x1", "repetida.pdf", InvoiceStatus.Duplicate, hasOriginal: false);
        var context = Use(SiteRig.Api());
        var pane = context.Render<DetailsPane>(p => p.Add(d => d.Summary, duplicate));

        Assert.DoesNotContain("Open original", pane.Markup, StringComparison.Ordinal);
        Assert.Contains("so it was not sent again", pane.Markup, StringComparison.Ordinal);
    }

    [Fact]
    public void The_library_lists_folders_first_then_invoices()
    {
        var context = Use(SiteRig.Api(Review, Posted));
        var page = context.Render<Library>();

        page.WaitForAssertion(() => Assert.Equal(3, page.FindAll("[role=row][data-item-id]").Count));
        var keys = page.FindAll("[role=row][data-item-id]").Select(r => r.GetAttribute("data-item-id")).ToList();
        Assert.Equal("f:f1", keys[0]);
        Assert.Contains("Suppliers", page.Markup, StringComparison.Ordinal);
    }

    [Fact]
    public void The_command_bar_changes_with_the_selection()
    {
        var context = Use(SiteRig.Api(Review, Posted));
        var page = context.Render<Library>();
        page.WaitForAssertion(() => Assert.NotEmpty(page.FindAll("[data-item-id='i:r1']")));

        Assert.Contains("Upload", Commands(page));
        Assert.DoesNotContain("Discard", Commands(page));

        page.Find("[data-item-id='i:r1']").Click();
        Assert.Contains("Reprocess", Commands(page));
        Assert.Contains("Discard", Commands(page));
        Assert.Contains("Rename", Commands(page));
        Assert.Equal("true", page.Find("[data-item-id='i:r1']").GetAttribute("aria-selected"));

        page.Find("[data-item-id='i:p1']").Click(new Microsoft.AspNetCore.Components.Web.MouseEventArgs { MetaKey = true });
        Assert.DoesNotContain("Rename", Commands(page));
        Assert.Contains("Move to", Commands(page));
        Assert.Contains("2 selected", page.Markup, StringComparison.Ordinal);
    }

    [Fact]
    public void Shift_click_selects_a_range_in_the_list()
    {
        var context = Use(SiteRig.Api(Review, Posted, Reading));
        var page = context.Render<Library>();
        page.WaitForAssertion(() => Assert.Equal(4, page.FindAll("[data-item-id]").Count));

        var rows = page.FindAll("[data-item-id]");
        rows[0].Click();
        page.FindAll("[data-item-id]")[3].Click(new Microsoft.AspNetCore.Components.Web.MouseEventArgs { ShiftKey = true });

        Assert.Equal(4, page.FindAll("[aria-selected=true]").Count);
    }

    [Fact]
    public void Discarding_asks_first_and_says_odoo_is_not_changed()
    {
        var api = SiteRig.Api(Posted)
            .On("POST /api/invoices/batch/discard", """{"results":[{"id":"p1","result":"Done"}]}""");
        var context = Use(api);
        var page = context.Render<Library>();
        page.WaitForAssertion(() => Assert.NotEmpty(page.FindAll("[data-item-id='i:p1']")));

        page.Find("[data-item-id='i:p1']").Click();
        ClickCommand(page, "Discard");

        var dialog = page.Find("[role=alertdialog]");
        Assert.Contains("Discarding does not change Odoo.", dialog.TextContent, StringComparison.Ordinal);
        Assert.Contains("their drafts stay there", dialog.TextContent, StringComparison.Ordinal);
        Assert.DoesNotContain(api.Calls, c => c.Call.StartsWith("POST", StringComparison.Ordinal));

        dialog.QuerySelectorAll("fluent-button").First(b => b.TextContent.Trim() == "Discard").Click();

        page.WaitForAssertion(() => Assert.Contains("Odoo was not changed.", page.Markup, StringComparison.Ordinal));
        var call = Assert.Single(api.Calls, c => c.Call == "POST /api/invoices/batch/discard");
        Assert.Contains("\"p1\"", call.Body, StringComparison.Ordinal);
    }

    [Fact]
    public void The_recycle_bin_offers_restore_and_repeats_the_odoo_warning()
    {
        var discarded = SiteRig.Invoice("z1", "old.pdf", InvoiceStatus.Discarded);
        var context = Use(SiteRig.Api(discarded));
        context.Services.GetRequiredService<NavigationManager>().NavigateTo("recycle-bin");
        var page = context.Render<Library>();
        page.WaitForAssertion(() => Assert.NotEmpty(page.FindAll("[data-item-id='i:z1']")));

        Assert.Contains("Discarding does not change Odoo.", page.Markup, StringComparison.Ordinal);
        page.Find("[data-item-id='i:z1']").Click();
        Assert.Equal(["Restore"], Commands(page));
    }

    [Fact]
    public void Going_from_the_top_folder_to_another_view_loads_that_view()
    {
        var discarded = SiteRig.Invoice("z1", "old.pdf", InvoiceStatus.Discarded);
        var api = SiteRig.Api(Review)
            .On("GET /api/invoices?view=recycle", SiteRig.Json(ImmutableArray.Create(discarded), ApiJsonContext.Default.ImmutableArrayInvoiceSummary))
            .On("GET /api/invoices?view=search&q=papel%20aria", "[]");
        var context = Use(api);
        var page = context.Render<Library>();
        page.WaitForAssertion(() => Assert.NotEmpty(page.FindAll("[data-item-id='i:r1']")));

        context.Services.GetRequiredService<NavigationManager>().NavigateTo("recycle-bin");
        page.WaitForAssertion(() => Assert.NotEmpty(page.FindAll("[data-item-id='i:z1']")));
        Assert.Empty(page.FindAll("[data-item-id='i:r1']"));
        Assert.Equal("Recycle bin", page.Find("h1").TextContent);

        context.Services.GetRequiredService<NavigationManager>().NavigateTo("search?q=papel%20aria");
        page.WaitForAssertion(() => Assert.Contains(api.Calls, c => c.Call == "GET /api/invoices?view=search&q=papel%20aria"));
        page.WaitForAssertion(() => Assert.Contains("“papel aria”", page.Find("h1").TextContent, StringComparison.Ordinal));
    }

    [Fact]
    public void Keyboard_moves_and_extends_the_selection()
    {
        var context = Use(SiteRig.Api(Review, Posted, Reading));
        var page = context.Render<Library>();
        page.WaitForAssertion(() => Assert.Equal(4, page.FindAll("[data-item-id]").Count));

        var grid = page.Find("[role=grid]");
        grid.KeyDown(new Microsoft.AspNetCore.Components.Web.KeyboardEventArgs { Key = "ArrowDown" });
        page.Find("[role=grid]").KeyDown(new Microsoft.AspNetCore.Components.Web.KeyboardEventArgs { Key = "ArrowDown", ShiftKey = true });

        Assert.Equal(2, page.FindAll("[aria-selected=true]").Count);
        page.Find("[role=grid]").KeyDown(new Microsoft.AspNetCore.Components.Web.KeyboardEventArgs { Key = "Escape" });
        Assert.Empty(page.FindAll("[aria-selected=true]"));
    }

    [Fact]
    public void The_upload_panel_offers_retry_only_when_it_can_help()
    {
        var context = Use(SiteRig.Api());
        var uploads = context.Services.GetRequiredService<UploadManager>();
        var panel = context.Render<UploadPanel>();
        var head = Convert.ToBase64String("%PDF-1.7"u8);

        panel.InvokeAsync(() => uploads.AddAsync([new PickedFile("k1", "network.pdf", 10, null, head), new PickedFile("k2", "zip.pdf", 10, null, "UEsDBA==")], null));
        var network = uploads.Items[0];
        UploadManager.Finish(network, 0, null);
        panel.Render();

        Assert.Contains("Retry network.pdf", panel.Markup, StringComparison.Ordinal);
        Assert.DoesNotContain("Retry zip.pdf", panel.Markup, StringComparison.Ordinal);
        Assert.Contains("This file type is not supported", panel.Markup, StringComparison.Ordinal);
    }

    public async ValueTask DisposeAsync()
    {
        if (_context is not null)
        {
            await _context.DisposeAsync();
        }
    }

    private BunitContext Use(FakeApi api) => _context = SiteRig.Context(api);

    private static List<string> Commands(IRenderedComponent<Library> page) =>
        [.. page.FindAll(".commandbar .commands:not(.commands-end) fluent-button").Select(b => b.TextContent.Trim())];

    private static void ClickCommand(IRenderedComponent<Library> page, string label) =>
        page.FindAll(".commandbar .commands:not(.commands-end) fluent-button").First(b => b.TextContent.Trim() == label).Click();
}
