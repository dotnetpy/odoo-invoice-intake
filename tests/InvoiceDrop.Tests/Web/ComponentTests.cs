using System.Collections.Immutable;
using Bunit;
using InvoiceDrop.Core.Extraction;
using InvoiceDrop.Core.Library;
using InvoiceDrop.Core.Processing;
using InvoiceDrop.Core.Tax;
using InvoiceDrop.Core.Validation;
using InvoiceDrop.Web.Components;
using InvoiceDrop.Web.Pages;
using InvoiceDrop.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;

namespace InvoiceDrop.Tests.Web;

public sealed class ComponentTests : IAsyncDisposable
{
    private BunitContext? _context;

    private static readonly InvoiceSummary Review = SiteRig.Invoice("r1", "revisao.pdf", InvoiceStatus.NeedsReview,
        reasons: [ReviewReason.TotalsMismatch]);

    private static readonly InvoiceSummary Posted = SiteRig.Invoice("p1", "lancada.pdf", InvoiceStatus.Posted);

    private static readonly InvoiceSummary Reading = SiteRig.Invoice("q1", "na-fila.pdf", InvoiceStatus.Queued, supplier: null, total: null);

    [Fact]
    public void Status_badge_speaks_portuguese()
    {
        var context = Use(SiteRig.Api());
        var badge = context.Render<StatusBadge>(p => p.Add(b => b.Status, InvoiceStatus.NeedsReview));

        Assert.Contains("Por rever", badge.Markup, StringComparison.Ordinal);
    }

    [Fact]
    public void Details_explain_the_review_reason_and_the_next_step()
    {
        var context = Use(SiteRig.Api());
        var pane = context.Render<DetailsPane>(p => p.Add(d => d.Summary, Review));

        Assert.Contains("A soma das bases e do IVA não bate com o total.", pane.Markup, StringComparison.Ordinal);
        Assert.Contains("Em Rever, corrija as bases, o IVA ou o total com os do documento.", pane.Markup, StringComparison.Ordinal);
        Assert.Contains("Rever e corrigir", pane.Find("a.review-link").TextContent, StringComparison.Ordinal);
    }

    [Fact]
    public void Details_of_a_dry_run_show_the_draft_that_was_not_written()
    {
        var summary = SiteRig.Invoice("d1", "simulada.pdf", InvoiceStatus.NeedsReview, reasons: [ReviewReason.DryRun]);
        var plan = new BillPlan(null, "PT501234560", "Fornecedor Sintético Lda", "FT A/1", new DateOnly(2024, 6, 1),
            [new BillLine("IVA 23%", 100m, [5])], "");
        var detail = new InvoiceDetail(summary,
            [new FieldValue(InvoiceField.Total, "123.00", ExtractionSource.Qr, null)], [], [], [], [], plan, null, [], ExtractionSource.Qr);
        var context = Use(SiteRig.Api());
        var pane = context.Render<DetailsPane>(p => p.Add(d => d.Summary, summary).Add(d => d.Detail, detail));

        Assert.Contains("Rascunho que seria criado no Odoo", pane.Markup, StringComparison.Ordinal);
        Assert.Contains("novo no Odoo", pane.Markup, StringComparison.Ordinal);
        Assert.Contains("QR AT", pane.Markup, StringComparison.Ordinal);
        Assert.Contains("Modo de simulação", pane.Markup, StringComparison.Ordinal);
    }

    [Fact]
    public void A_duplicate_refused_at_upload_offers_no_original()
    {
        var duplicate = SiteRig.Invoice("x1", "repetida.pdf", InvoiceStatus.Duplicate, hasOriginal: false);
        var context = Use(SiteRig.Api());
        var pane = context.Render<DetailsPane>(p => p.Add(d => d.Summary, duplicate));

        Assert.DoesNotContain("Abrir original", pane.Markup, StringComparison.Ordinal);
        Assert.Contains("não foi lançada outra vez", pane.Markup, StringComparison.Ordinal);
    }

    [Fact]
    public void The_library_lists_folders_first_then_invoices()
    {
        var context = Use(SiteRig.Api(Review, Posted));
        var page = context.Render<Library>();

        page.WaitForAssertion(() => Assert.Equal(3, page.FindAll("[role=row][data-item-id]").Count));
        var keys = page.FindAll("[role=row][data-item-id]").Select(r => r.GetAttribute("data-item-id")).ToList();
        Assert.Equal("f:f1", keys[0]);
        Assert.Contains("Fornecedores", page.Markup, StringComparison.Ordinal);
    }

    [Fact]
    public void The_command_bar_changes_with_the_selection()
    {
        var context = Use(SiteRig.Api(Review, Posted));
        var page = context.Render<Library>();
        page.WaitForAssertion(() => Assert.NotEmpty(page.FindAll("[data-item-id='i:r1']")));

        Assert.Contains("Carregar", Commands(page));
        Assert.DoesNotContain("Descartar", Commands(page));

        page.Find("[data-item-id='i:r1']").Click();
        Assert.Contains("Reprocessar", Commands(page));
        Assert.Contains("Descartar", Commands(page));
        Assert.Contains("Mudar o nome", Commands(page));
        Assert.Equal("true", page.Find("[data-item-id='i:r1']").GetAttribute("aria-selected"));

        page.Find("[data-item-id='i:p1']").Click(new Microsoft.AspNetCore.Components.Web.MouseEventArgs { MetaKey = true });
        Assert.DoesNotContain("Mudar o nome", Commands(page));
        Assert.Contains("Mover para", Commands(page));
        Assert.Contains("2 selecionados", page.Markup, StringComparison.Ordinal);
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
        ClickCommand(page, "Descartar");

        var dialog = page.Find("[role=alertdialog]");
        Assert.Contains("Descartar não altera o Odoo.", dialog.TextContent, StringComparison.Ordinal);
        Assert.Contains("o rascunho continua no Odoo", dialog.TextContent, StringComparison.Ordinal);
        Assert.DoesNotContain(api.Calls, c => c.Call.StartsWith("POST", StringComparison.Ordinal));

        dialog.QuerySelectorAll("fluent-button").First(b => b.TextContent.Trim() == "Descartar").Click();

        page.WaitForAssertion(() => Assert.Contains("O Odoo não foi alterado.", page.Markup, StringComparison.Ordinal));
        var call = Assert.Single(api.Calls, c => c.Call == "POST /api/invoices/batch/discard");
        Assert.Contains("\"p1\"", call.Body, StringComparison.Ordinal);
    }

    [Fact]
    public void The_recycle_bin_offers_restore_and_repeats_the_odoo_warning()
    {
        var discarded = SiteRig.Invoice("z1", "velha.pdf", InvoiceStatus.Discarded);
        var context = Use(SiteRig.Api(discarded));
        context.Services.GetRequiredService<NavigationManager>().NavigateTo("reciclagem");
        var page = context.Render<Library>();
        page.WaitForAssertion(() => Assert.NotEmpty(page.FindAll("[data-item-id='i:z1']")));

        Assert.Contains("Descartar não altera o Odoo.", page.Markup, StringComparison.Ordinal);
        page.Find("[data-item-id='i:z1']").Click();
        Assert.Equal(["Restaurar"], Commands(page));
    }

    [Fact]
    public void Going_from_the_top_folder_to_another_view_loads_that_view()
    {
        var discarded = SiteRig.Invoice("z1", "velha.pdf", InvoiceStatus.Discarded);
        var api = SiteRig.Api(Review)
            .On("GET /api/invoices?view=recycle", SiteRig.Json(ImmutableArray.Create(discarded), ApiJsonContext.Default.ImmutableArrayInvoiceSummary))
            .On("GET /api/invoices?view=search&q=papel%20aria", "[]");
        var context = Use(api);
        var page = context.Render<Library>();
        page.WaitForAssertion(() => Assert.NotEmpty(page.FindAll("[data-item-id='i:r1']")));

        context.Services.GetRequiredService<NavigationManager>().NavigateTo("reciclagem");
        page.WaitForAssertion(() => Assert.NotEmpty(page.FindAll("[data-item-id='i:z1']")));
        Assert.Empty(page.FindAll("[data-item-id='i:r1']"));
        Assert.Equal("Reciclagem", page.Find("h1").TextContent);

        context.Services.GetRequiredService<NavigationManager>().NavigateTo("pesquisa?q=papel%20aria");
        page.WaitForAssertion(() => Assert.Contains(api.Calls, c => c.Call == "GET /api/invoices?view=search&q=papel%20aria"));
        page.WaitForAssertion(() => Assert.Contains("«papel aria»", page.Find("h1").TextContent, StringComparison.Ordinal));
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

        panel.InvokeAsync(() => uploads.AddAsync([new PickedFile("k1", "rede.pdf", 10, null, head), new PickedFile("k2", "zip.pdf", 10, null, "UEsDBA==")], null));
        var network = uploads.Items[0];
        UploadManager.Finish(network, 0, null);
        panel.Render();

        Assert.Contains("Tentar de novo rede.pdf", panel.Markup, StringComparison.Ordinal);
        Assert.DoesNotContain("Tentar de novo zip.pdf", panel.Markup, StringComparison.Ordinal);
        Assert.Contains("Tipo de ficheiro não suportado", panel.Markup, StringComparison.Ordinal);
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
