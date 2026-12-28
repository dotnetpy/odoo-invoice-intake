using OdooInvoiceIntake.Core.Extraction;
using OdooInvoiceIntake.Core.Library;
using OdooInvoiceIntake.Core.Processing;
using OdooInvoiceIntake.Core.Validation;
using OdooInvoiceIntake.Tests.Support;

namespace OdooInvoiceIntake.Tests;

public sealed class LibraryTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static async Task<(ProcessingRig Rig, LibraryService Library, string Id)> PostedAsync()
    {
        var rig = new ProcessingRig();
        var id = await rig.KnownSupplierInvoiceAsync();
        await rig.ProcessAsync(id);
        return (rig, rig.LibraryService(), id);
    }

    [Fact]
    public async Task Renaming_changes_the_shown_name_and_keeps_the_file_name()
    {
        var (rig, library, id) = await PostedAsync();

        Assert.Equal(LibraryResult.Done, await library.RenameAsync(id, "  Fatura junho  ", Token));

        Assert.Equal("Fatura junho", rig[id].Name);
        Assert.Equal("fatura.pdf", rig[id].FileName);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("a/b")]
    [InlineData("a\\b")]
    public async Task Bad_names_are_refused(string name)
    {
        var (_, library, id) = await PostedAsync();

        Assert.Equal(LibraryResult.Invalid, await library.RenameAsync(id, name, Token));
    }

    [Fact]
    public async Task Invoices_move_between_folders_and_only_into_existing_ones()
    {
        var (rig, library, id) = await PostedAsync();
        var (_, folder) = await library.CreateFolderAsync("Junho", null, "ana", Token);

        Assert.Equal(LibraryResult.Done, await library.MoveAsync(id, folder!.Id, Token));
        Assert.Equal(folder.Id, rig[id].FolderId);
        Assert.Equal(LibraryResult.Invalid, await library.MoveAsync(id, "missing", Token));
        Assert.Equal(LibraryResult.Done, await library.MoveAsync(id, null, Token));
        Assert.Null(rig[id].FolderId);
    }

    [Fact]
    public async Task Discarding_a_posted_invoice_leaves_Odoo_alone_and_restoring_brings_it_back()
    {
        var (rig, library, id) = await PostedAsync();
        var writes = rig.Odoo.Writes;

        Assert.Equal(LibraryResult.Done, await library.DiscardAsync(id, "ana", Token));
        Assert.Equal(InvoiceStatus.Discarded, rig[id].Status);
        Assert.Equal(writes, rig.Odoo.Writes);
        Assert.Empty(await library.ListAsync(new InvoiceQuery(LibraryView.Folder), Token));
        Assert.Single(await library.ListAsync(new InvoiceQuery(LibraryView.Recycle), Token));

        Assert.Equal(LibraryResult.Done, await library.RestoreAsync(id, "ana", Token));
        Assert.Equal(InvoiceStatus.Posted, rig[id].Status);
        Assert.Equal(7001, rig[id].OdooBillId);
        Assert.Equal(LibraryResult.NotAllowed, await library.RestoreAsync(id, "ana", Token));
    }

    [Fact]
    public async Task An_invoice_being_read_cannot_be_discarded()
    {
        var rig = new ProcessingRig();
        var id = await rig.UploadAsync();
        rig.Store.Change(id, r => r.MoveTo(InvoiceStatus.Processing, ProcessingRig.Start));

        Assert.Equal(LibraryResult.NotAllowed, await rig.LibraryService().DiscardAsync(id, null, Token));
    }

    [Fact]
    public async Task Restoring_an_invoice_that_was_waiting_puts_it_back_in_the_queue()
    {
        var rig = new ProcessingRig();
        var id = await rig.UploadAsync();
        var library = rig.LibraryService();
        await library.DiscardAsync(id, null, Token);

        await library.RestoreAsync(id, null, Token);

        Assert.Equal(InvoiceStatus.Queued, rig[id].Status);
        Assert.Equal(2, rig.Scheduler.Scheduled.Count(s => s.Id == id));
    }

    [Fact]
    public async Task Reprocessing_sends_an_invoice_in_review_back_to_the_queue_with_fresh_limits()
    {
        var rig = new ProcessingRig();
        var id = await rig.UploadAsync();
        await rig.ProcessAsync(id);
        RecordAssert.InReview(rig[id], ReviewReason.MissingSupplier);
        rig.Time.Advance(TimeSpan.FromDays(2));

        Assert.Equal(LibraryResult.Done, await rig.LibraryService().ReprocessAsync(id, "ana", Token));

        var record = rig[id];
        Assert.Equal(InvoiceStatus.Queued, record.Status);
        Assert.Empty(record.Issues);
        Assert.Equal(rig.Time.GetUtcNow(), record.ProcessingSince);
        Assert.Equal(ProcessingRig.Start, record.UploadedAt);
        Assert.Equal((id, TimeSpan.Zero), rig.Scheduler.Scheduled[^1]);
        Assert.Contains(record.History, h => h.Note == "reprocess by ana");

        rig.Odoo.Partners["501234560"] = 42;
        await rig.ProcessAsync(id);
        Assert.Equal(InvoiceStatus.Posted, rig[id].Status);
    }

    [Fact]
    public async Task A_posted_invoice_is_not_reprocessed()
    {
        var (_, library, id) = await PostedAsync();

        Assert.Equal(LibraryResult.NotAllowed, await library.ReprocessAsync(id, null, Token));
    }

    [Fact]
    public async Task A_change_made_elsewhere_meanwhile_is_a_conflict()
    {
        var (rig, library, id) = await PostedAsync();
        rig.Store.BeforeReplace = _ => rig.Store.Change(id, r => r with { Name = "outro" });

        Assert.Equal(LibraryResult.Conflict, await library.RenameAsync(id, "novo", Token));
        Assert.Equal("outro", rig[id].Name);
    }

    [Fact]
    public async Task Unknown_invoices_are_not_found()
    {
        var library = new ProcessingRig().LibraryService();

        Assert.Equal(LibraryResult.NotFound, await library.RenameAsync("missing", "x", Token));
        Assert.Null(await library.DetailAsync("missing", Token));
        Assert.Null(await library.OriginalAsync("missing", Token));
    }

    [Fact]
    public async Task A_folder_cannot_go_inside_itself_or_its_subfolders()
    {
        var library = new ProcessingRig().LibraryService();
        var (_, parent) = await library.CreateFolderAsync("2024", null, null, Token);
        var (_, child) = await library.CreateFolderAsync("Junho", parent!.Id, null, Token);

        Assert.Equal(LibraryResult.Invalid, await library.UpdateFolderAsync(parent.Id, new FolderRequest(null, child!.Id, Move: true), Token));
        Assert.Equal(LibraryResult.Invalid, await library.UpdateFolderAsync(parent.Id, new FolderRequest(null, parent.Id, Move: true), Token));
        Assert.Equal(LibraryResult.Done, await library.UpdateFolderAsync(child.Id, new FolderRequest("Julho", null, Move: true), Token));

        var folders = await library.FoldersAsync(Token);
        Assert.Equal([("2024", null), ("Julho", null)], folders.Select(f => (f.Name, f.ParentId)));
    }

    [Fact]
    public async Task Only_an_empty_folder_can_be_deleted()
    {
        var rig = new ProcessingRig();
        var library = rig.LibraryService();
        var (_, folder) = await library.CreateFolderAsync("Junho", null, null, Token);
        var (_, sub) = await library.CreateFolderAsync("Semana 1", folder!.Id, null, Token);
        var id = await rig.UploadAsync(folderId: sub!.Id);

        Assert.Equal(LibraryResult.NotAllowed, await library.DeleteFolderAsync(folder.Id, Token));
        Assert.Equal(LibraryResult.NotAllowed, await library.DeleteFolderAsync(sub.Id, Token));

        await library.DiscardAsync(id, null, Token);
        Assert.Equal(LibraryResult.Done, await library.DeleteFolderAsync(sub.Id, Token));
        Assert.Equal(LibraryResult.Done, await library.DeleteFolderAsync(folder.Id, Token));
        Assert.Equal(LibraryResult.NotFound, await library.DeleteFolderAsync(folder.Id, Token));
    }

    [Fact]
    public async Task An_upload_into_a_missing_folder_is_refused()
    {
        var rig = new ProcessingRig();

        var error = await Assert.ThrowsAsync<UploadRejectedException>(() => rig.UploadAsync(folderId: "missing"));

        Assert.Equal(UploadRejection.UnknownFolder, error.Rejection);
    }

    [Fact]
    public async Task Counts_show_review_work_in_progress_and_the_recycle_bin()
    {
        var rig = new ProcessingRig();
        var review = await rig.UploadAsync();
        await rig.ProcessAsync(review);
        await rig.UploadAsync([.. ProcessingRig.PdfBytes, 1]);
        var discarded = await rig.UploadAsync([.. ProcessingRig.PdfBytes, 2]);
        var library = rig.LibraryService();
        await library.DiscardAsync(discarded, null, Token);

        Assert.Equal(new LibraryCounts(Review: 1, InProgress: 1, Recycle: 1, Posted: 0, Duplicate: 0), await library.CountsAsync(Token));
    }

    [Fact]
    public async Task The_detail_shows_each_field_with_its_source()
    {
        var (_, library, id) = await PostedAsync();

        var detail = await library.DetailAsync(id, Token);

        Assert.NotNull(detail);
        Assert.Equal(InvoiceStatus.Posted, detail.Summary.Status);
        Assert.Equal("501234560", detail.Summary.SupplierNif);
        Assert.Equal(123.00m, detail.Summary.Total);
        var total = Assert.Single(detail.Fields, f => f.Field == InvoiceField.Total);
        Assert.Equal(("123.00", ExtractionSource.Qr), (total.Value, total.Source));
        Assert.Equal("100.00 + 23.00", Assert.Single(detail.Fields, f => f.Field == InvoiceField.VatLines).Value);
        Assert.Null(Assert.Single(detail.Fields, f => f.Field == InvoiceField.SupplierName).Value);
    }

    [Fact]
    public async Task The_original_is_served_with_its_type()
    {
        var (_, library, id) = await PostedAsync();

        var original = await library.OriginalAsync(id, Token);

        Assert.NotNull(original);
        Assert.Equal(FileTypes.Pdf, original.Value.Record.MediaType);
        Assert.Equal(ProcessingRig.PdfBytes, original.Value.Content);
    }
}
