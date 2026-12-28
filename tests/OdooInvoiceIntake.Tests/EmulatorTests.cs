using Azure.Core;
using Azure.Identity;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using OdooInvoiceIntake.Core.Extraction;
using OdooInvoiceIntake.Core.Library;
using OdooInvoiceIntake.Core.Processing;
using OdooInvoiceIntake.Functions.Processing;
using OdooInvoiceIntake.Functions.Reading;
using OdooInvoiceIntake.Tests.Support;

namespace OdooInvoiceIntake.Tests;

/// <summary>
/// The real stores against the local emulators (Cosmos DB emulator and Azurite). They run only when
/// <c>INVOICE_INTAKE_EMULATORS=1</c>, with the emulator key in <c>INVOICE_INTAKE_COSMOS_KEY</c>.
/// </summary>
public sealed class EmulatorTests : IAsyncDisposable
{
    private readonly ServiceProvider? _provider;
    private readonly string _database = $"invoice-intake-tests-{Guid.NewGuid():N}";

    public EmulatorTests()
    {
        if (Environment.GetEnvironmentVariable("INVOICE_INTAKE_EMULATORS") != "1")
        {
            return;
        }

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Gemini:Enabled"] = "false",
            ["Cosmos:Endpoint"] = Environment.GetEnvironmentVariable("INVOICE_INTAKE_COSMOS_ENDPOINT") ?? "http://localhost:8081/",
            ["Cosmos:Key"] = Environment.GetEnvironmentVariable("INVOICE_INTAKE_COSMOS_KEY"),
            ["Cosmos:Database"] = _database,
            ["Cosmos:CreateIfMissing"] = "true",
            ["AzureWebJobsStorage"] = "UseDevelopmentStorage=true",
        }).Build();
        _provider = new ServiceCollection()
            .AddLogging()
            .AddSingleton<TokenCredential>(new DefaultAzureCredential())
            .AddReading(configuration)
            .AddProcessing(configuration)
            .BuildServiceProvider();
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private ServiceProvider Provider
    {
        get
        {
            Assert.SkipUnless(_provider is not null, "Set INVOICE_INTAKE_EMULATORS=1 with the emulators running.");
            return _provider!;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_provider is null)
        {
            return;
        }

        await _provider.GetRequiredService<Microsoft.Azure.Cosmos.CosmosClient>().GetDatabase(_database).DeleteAsync();
        await _provider.DisposeAsync();
    }

    private static InvoiceRecord NewRecord() => new()
    {
        Id = Guid.CreateVersion7().ToString("N"),
        FileName = "fatura.pdf",
        MediaType = FileTypes.Pdf,
        Sha256 = new string('0', 64),
        UploadedAt = ProcessingRig.Start,
        UpdatedAt = ProcessingRig.Start,
    };

    [Fact]
    public async Task Records_are_stored_and_replaced_only_at_the_version_read()
    {
        var store = Provider.GetRequiredService<IInvoiceStore>();
        var record = NewRecord();
        await store.CreateAsync(record, Token);

        var read = await store.GetAsync(record.Id, Token);
        Assert.NotNull(read);
        Assert.Equal(record.FileName, read.Value.FileName);

        var moved = await store.TryReplaceAsync(read, read.Value.MoveTo(InvoiceStatus.Processing, ProcessingRig.Start), Token);
        Assert.NotNull(moved);
        Assert.Equal(InvoiceStatus.Processing, moved.Value.Status);

        // A replace from the old version loses.
        Assert.Null(await store.TryReplaceAsync(read, read.Value.MoveTo(InvoiceStatus.Discarded, ProcessingRig.Start), Token));

        await store.DeleteAsync(record.Id, Token);
        Assert.Null(await store.GetAsync(record.Id, Token));
    }

    [Fact]
    public async Task The_dashboard_queries_read_the_period_the_pending_invoices_and_the_calls()
    {
        var store = Provider.GetRequiredService<IInvoiceStore>();
        var library = Provider.GetRequiredService<ILibraryStore>();
        var start = ProcessingRig.Start;
        InvoiceRecord At(TimeSpan offset, InvoiceStatus status, params ServiceCall[] calls) =>
            NewRecord() with { UploadedAt = start + offset, UpdatedAt = start + offset + TimeSpan.FromMinutes(1), Status = status, Calls = [.. calls] };

        var before = At(TimeSpan.FromSeconds(-1), InvoiceStatus.Posted);
        var first = At(TimeSpan.Zero, InvoiceStatus.NeedsReview, new ServiceCall(ExtractionSource.Gemini, start + TimeSpan.FromSeconds(30)));
        var second = At(TimeSpan.FromHours(1), InvoiceStatus.Posted, new ServiceCall(ExtractionSource.Groq, start - TimeSpan.FromDays(1)));
        var after = At(TimeSpan.FromHours(2), InvoiceStatus.Queued);
        foreach (var record in new[] { before, first, second, after })
        {
            await store.CreateAsync(record, Token);
        }

        var period = await library.UploadedBetweenAsync(start, start + TimeSpan.FromHours(2), 100, Token);
        var pending = await library.PendingAsync(10, Token);
        var calls = await library.CallsSinceAsync(start, Token);

        Assert.Equal([second.Id, first.Id], period.Select(r => r.Id));
        Assert.Equal([first.Id, after.Id], pending.Select(r => r.Id));
        Assert.Equal([new ServiceCall(ExtractionSource.Gemini, start + TimeSpan.FromSeconds(30))], calls);
    }

    [Fact]
    public async Task A_key_has_one_owner_until_released()
    {
        var keys = Provider.GetRequiredService<IDuplicateRegistry>();
        var key = $"doc:501234560|FT A/{Guid.NewGuid():N}";

        Assert.Equal("first", await keys.ClaimAsync(key, "first", Token));
        Assert.Equal("first", await keys.ClaimAsync(key, "second", Token));
        await keys.ReleaseAsync(key, "second", Token);
        Assert.Equal("first", await keys.ClaimAsync(key, "second", Token));
        await keys.AssignAsync(key, "second", Token);
        Assert.Equal("second", await keys.ClaimAsync(key, "third", Token));
        await keys.ReleaseAsync(key, "second", Token);
        Assert.Equal("third", await keys.ClaimAsync(key, "third", Token));
    }

    [Fact]
    public async Task An_upload_lands_in_blob_storage_and_the_queue()
    {
        var intake = Provider.GetRequiredService<InvoiceIntake>();
        var files = Provider.GetRequiredService<IFileStore>();
        var content = SyntheticFiles.PdfWithQr(Readings.QrPayload);

        var result = await intake.AcceptAsync("fatura.pdf", content, null, null, Token);

        var record = await Provider.GetRequiredService<IInvoiceStore>().GetAsync(result.Id, Token);
        Assert.Equal(InvoiceStatus.Queued, record!.Value.Status);
        Assert.Equal(content, await files.GetAsync(record.Value.BlobName, Token));
    }

    [Fact]
    public async Task The_library_queries_run_on_Cosmos()
    {
        var store = Provider.GetRequiredService<IInvoiceStore>();
        var library = Provider.GetRequiredService<LibraryService>();
        var (_, folder) = await library.CreateFolderAsync("Junho", null, null, Token);
        var top = NewRecord() with { Name = "Fatura de topo.pdf" };
        var inFolder = NewRecord() with
        {
            FolderId = folder!.Id,
            Status = InvoiceStatus.NeedsReview,
            Data = Readings.Complete(ExtractionSource.Gemini),
        };
        var discarded = NewRecord() with { Status = InvoiceStatus.Discarded, FolderId = folder.Id };
        foreach (var record in new[] { top, inFolder, discarded })
        {
            await store.CreateAsync(record, Token);
        }

        async Task<IEnumerable<string>> Ids(InvoiceQuery query) => (await library.ListAsync(query, Token)).Select(s => s.Id);

        Assert.Equal([top.Id], await Ids(new InvoiceQuery(LibraryView.Folder)));
        Assert.Equal([inFolder.Id], await Ids(new InvoiceQuery(LibraryView.Folder, folder.Id)));
        Assert.Equal([inFolder.Id], await Ids(new InvoiceQuery(LibraryView.Review)));
        Assert.Equal([discarded.Id], await Ids(new InvoiceQuery(LibraryView.Recycle)));
        Assert.Equal([inFolder.Id], await Ids(new InvoiceQuery(LibraryView.Search, Search: "exemplo")));
        Assert.Equal([top.Id], await Ids(new InvoiceQuery(LibraryView.Search, Search: "TOPO")));
        Assert.Equal([inFolder.Id], await Ids(new InvoiceQuery(LibraryView.Search, Search: "5012")));
        Assert.Equal(2, (await library.ListAsync(new InvoiceQuery(LibraryView.Recent), Token)).Count);
        Assert.Equal(new LibraryCounts(Review: 1, InProgress: 1, Recycle: 1, Posted: 0, Duplicate: 0), await library.CountsAsync(Token));
        Assert.Equal(LibraryResult.NotAllowed, await library.DeleteFolderAsync(folder.Id, Token));
        Assert.Equal(["Junho"], (await library.FoldersAsync(Token)).Select(f => f.Name));
    }
}
