using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Globalization;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using OdooInvoiceIntake.Core.Library;
using OdooInvoiceIntake.Core.Processing;
using OdooInvoiceIntake.Core.Reading;
using OdooInvoiceIntake.Core.Tax;
using OdooInvoiceIntake.Core.Validation;

namespace OdooInvoiceIntake.Tests.Support;

internal sealed class InMemoryInvoiceStore : IInvoiceStore
{
    private readonly ConcurrentDictionary<string, Versioned<InvoiceRecord>> _items = new();
    private int _version;

    /// <summary>Called before each replace; lets a test change the record "elsewhere".</summary>
    public Action<string>? BeforeReplace { get; set; }

    public InvoiceRecord this[string id] => _items[id].Value;

    public IEnumerable<InvoiceRecord> All => _items.Values.Select(v => v.Value);

    public Task CreateAsync(InvoiceRecord record, CancellationToken cancellationToken)
    {
        if (!_items.TryAdd(record.Id, new(record, NextVersion())))
        {
            throw new InvalidOperationException("exists");
        }

        return Task.CompletedTask;
    }

    public Task<Versioned<InvoiceRecord>?> GetAsync(string id, CancellationToken cancellationToken) =>
        Task.FromResult(_items.TryGetValue(id, out var item) ? item : null);

    public Task<Versioned<InvoiceRecord>?> TryReplaceAsync(Versioned<InvoiceRecord> current, InvoiceRecord updated, CancellationToken cancellationToken)
    {
        BeforeReplace?.Invoke(updated.Id);
        if (!_items.TryGetValue(updated.Id, out var stored) || stored.Version != current.Version)
        {
            return Task.FromResult<Versioned<InvoiceRecord>?>(null);
        }

        var next = new Versioned<InvoiceRecord>(updated, NextVersion());
        _items[updated.Id] = next;
        return Task.FromResult<Versioned<InvoiceRecord>?>(next);
    }

    public Task DeleteAsync(string id, CancellationToken cancellationToken)
    {
        _items.TryRemove(id, out _);
        return Task.CompletedTask;
    }

    /// <summary>Changes a record as another process would (a new version).</summary>
    public void Change(string id, Func<InvoiceRecord, InvoiceRecord> change) =>
        _items[id] = new(change(_items[id].Value), NextVersion());

    private string NextVersion() => Interlocked.Increment(ref _version).ToString(CultureInfo.InvariantCulture);
}

internal sealed class InMemoryLibrary(InMemoryInvoiceStore invoices) : ILibraryStore
{
    public Dictionary<string, Folder> Folders { get; } = [];

    public Task<IReadOnlyList<InvoiceRecord>> QueryAsync(InvoiceQuery query, CancellationToken cancellationToken)
    {
        var live = invoices.All.Where(r => r.Status != InvoiceStatus.Discarded);
        IEnumerable<InvoiceRecord> result = query.View switch
        {
            LibraryView.Folder => live.Where(r => r.FolderId == query.FolderId).OrderByDescending(r => r.UploadedAt),
            LibraryView.Recent => live.OrderByDescending(r => r.UpdatedAt).Take(InvoiceQuery.RecentLimit),
            LibraryView.Review => invoices.All.Where(r => r.Status == InvoiceStatus.NeedsReview).OrderByDescending(r => r.UpdatedAt),
            LibraryView.Recycle => invoices.All.Where(r => r.Status == InvoiceStatus.Discarded).OrderByDescending(r => r.UpdatedAt),
            _ => live.Where(r => r.Name.Contains(query.Search ?? "", StringComparison.OrdinalIgnoreCase)
                || (r.Data?.SupplierName?.Value.Contains(query.Search ?? "", StringComparison.OrdinalIgnoreCase) ?? false)),
        };
        return Task.FromResult<IReadOnlyList<InvoiceRecord>>([.. result.Take(query.Limit)]);
    }

    public Task<StatusCounts> CountAsync(CancellationToken cancellationToken) =>
        Task.FromResult(new StatusCounts(invoices.All.GroupBy(r => r.Status).ToDictionary(g => g.Key, g => g.Count())));

    public Task<IReadOnlyList<InvoiceRecord>> UploadedBetweenAsync(DateTimeOffset start, DateTimeOffset until, int limit, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<InvoiceRecord>>([.. invoices.All.Where(r => r.UploadedAt >= start && r.UploadedAt < until).OrderByDescending(r => r.UploadedAt).Take(limit)]);

    public Task<IReadOnlyList<InvoiceRecord>> PendingAsync(int limit, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<InvoiceRecord>>([.. invoices.All
            .Where(r => r.Status is InvoiceStatus.NeedsReview or InvoiceStatus.Queued or InvoiceStatus.Processing)
            .OrderBy(r => r.UploadedAt).Take(limit)]);

    public Task<IReadOnlyList<ServiceCall>> CallsSinceAsync(DateTimeOffset since, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<ServiceCall>>([.. invoices.All.SelectMany(r => r.Calls).Where(c => c.At >= since)]);

    public Task<int> CountInFolderAsync(string folderId, CancellationToken cancellationToken) =>
        Task.FromResult(invoices.All.Count(r => r.FolderId == folderId && r.Status != InvoiceStatus.Discarded));

    public Task<IReadOnlyList<Folder>> FoldersAsync(CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<Folder>>([.. Folders.Values]);

    public Task<Folder?> FolderAsync(string id, CancellationToken cancellationToken) =>
        Task.FromResult(Folders.GetValueOrDefault(id));

    public Task SaveFolderAsync(Folder folder, CancellationToken cancellationToken)
    {
        Folders[folder.Id] = folder;
        return Task.CompletedTask;
    }

    public Task DeleteFolderAsync(string id, CancellationToken cancellationToken)
    {
        Folders.Remove(id);
        return Task.CompletedTask;
    }
}

internal sealed class InMemoryKeys : IDuplicateRegistry
{
    public ConcurrentDictionary<string, string> Owners { get; } = new();

    public Task<string> ClaimAsync(string key, string invoiceId, CancellationToken cancellationToken) =>
        Task.FromResult(Owners.GetOrAdd(key, invoiceId));

    public Task AssignAsync(string key, string invoiceId, CancellationToken cancellationToken)
    {
        Owners[key] = invoiceId;
        return Task.CompletedTask;
    }

    public Task ReleaseAsync(string key, string invoiceId, CancellationToken cancellationToken)
    {
        Owners.TryRemove(new KeyValuePair<string, string>(key, invoiceId));
        return Task.CompletedTask;
    }
}

internal sealed class InMemoryFiles : IFileStore
{
    public ConcurrentDictionary<string, byte[]> Files { get; } = new();

    public Task PutAsync(string name, ReadOnlyMemory<byte> content, string mediaType, CancellationToken cancellationToken)
    {
        Files[name] = content.ToArray();
        return Task.CompletedTask;
    }

    public Task<byte[]> GetAsync(string name, CancellationToken cancellationToken) => Task.FromResult(Files[name]);

    public Task DeleteAsync(string name, CancellationToken cancellationToken)
    {
        Files.TryRemove(name, out _);
        return Task.CompletedTask;
    }
}

internal sealed class RecordingScheduler : IProcessingScheduler
{
    public List<(string Id, TimeSpan Delay)> Scheduled { get; } = [];

    public Exception? Failure { get; set; }

    public Task ScheduleAsync(string invoiceId, TimeSpan delay, CancellationToken cancellationToken)
    {
        if (Failure is not null)
        {
            throw Failure;
        }

        Scheduled.Add((invoiceId, delay));
        return Task.CompletedTask;
    }
}

/// <summary>An Odoo stand-in: partners by VAT id, bills, and failures queued per operation.</summary>
internal sealed class FakeAccounting : IAccounting
{
    public ImmutableArray<PurchaseTax> Taxes { get; set; } = [new(5, "IVA 23%", 23m), new(6, "IVA 13%", 13m), new(7, "IVA 6%", 6m)];

    public Dictionary<string, int> Partners { get; } = [];

    public Dictionary<int, string> PartnerNames { get; } = [];

    public List<(int PartnerId, string Reference)> ExistingBills { get; } = [];

    public Dictionary<string, ExistingBill> BillsByInvoice { get; } = [];

    public List<DraftBillRequest> Created { get; } = [];

    public List<(VatId VatId, string Name)> CreatedPartners { get; } = [];

    public List<int> Attached { get; } = [];

    public int TaxReads { get; private set; }

    /// <summary>One entry per call, in order: a failure to throw, or null to answer normally.</summary>
    public Queue<AccountingException?> Failures { get; } = new();

    /// <summary>Every call that would write to Odoo.</summary>
    public int Writes => Created.Count + CreatedPartners.Count + Attached.Count;

    public Task<ImmutableArray<PurchaseTax>> PurchaseTaxesAsync(CancellationToken cancellationToken)
    {
        Fail();
        TaxReads++;
        return Task.FromResult(Taxes);
    }

    public Task<KnownPartner?> FindPartnerAsync(VatId vatId, CancellationToken cancellationToken)
    {
        Fail();
        return Task.FromResult(Partners.TryGetValue(vatId.Canonical, out var id)
            ? new KnownPartner(id, PartnerNames.GetValueOrDefault(id, ""))
            : null);
    }

    public Task<int> CreatePartnerAsync(VatId vatId, string name, CancellationToken cancellationToken)
    {
        Fail();
        CreatedPartners.Add((vatId, name));
        var id = 900 + CreatedPartners.Count;
        Partners[vatId.Canonical] = id;
        return Task.FromResult(id);
    }

    public Task<bool> BillExistsAsync(int partnerId, string reference, CancellationToken cancellationToken)
    {
        Fail();
        return Task.FromResult(ExistingBills.Contains((partnerId, reference)));
    }

    public Task<ExistingBill?> FindBillAsync(string invoiceId, CancellationToken cancellationToken)
    {
        Fail();
        return Task.FromResult(BillsByInvoice.GetValueOrDefault(invoiceId));
    }

    public Task<int> CreateDraftBillAsync(DraftBillRequest request, CancellationToken cancellationToken)
    {
        Fail();
        Created.Add(request);
        return Task.FromResult(7000 + Created.Count);
    }

    public Task AttachAsync(int billId, string name, ReadOnlyMemory<byte> content, CancellationToken cancellationToken)
    {
        Fail();
        Attached.Add(billId);
        return Task.CompletedTask;
    }

    private void Fail()
    {
        if (Failures.TryDequeue(out var failure) && failure is not null)
        {
            throw failure;
        }
    }
}

internal sealed class AsIsPreparer : IDocumentPreparer
{
    public InvoiceDocument Prepare(ReadOnlyMemory<byte> content, string mediaType) => InvoiceDocument.AsIs(content, mediaType);
}

/// <summary>A processor wired to in-memory fakes, at a fixed time.</summary>
internal sealed class ProcessingRig
{
    public static readonly DateTimeOffset Start = new(2024, 6, 30, 9, 0, 0, TimeSpan.Zero);

    public static readonly byte[] PdfBytes = "%PDF-1.7 synthetic"u8.ToArray();

    public static readonly byte[] JpegBytes = [0xFF, 0xD8, 0xFF, 0xE0, 1, 2, 3];

    public ProcessingRig(ProcessingSettings? settings = null, FakeQrScanner? qr = null, params IInvoiceReader[] readers)
    {
        Settings = settings ?? new ProcessingSettings { Live = true, Taxes = new TaxMap { Domestic = ImmutableDictionary<decimal, int>.Empty.Add(23m, 5).Add(13m, 6).Add(6m, 7) } };
        Qr = qr ?? new FakeQrScanner(Readings.QrPayload);
        Readers = readers;
        Cascade = new ReadingCascade(Qr, readers, new ServiceGate(Time), Time, new CascadeSettings());
        Library = new InMemoryLibrary(Store);
    }

    public InMemoryLibrary Library { get; }

    public FakeTimeProvider Time { get; } = new(Start);

    public InMemoryInvoiceStore Store { get; } = new();

    public InMemoryKeys Keys { get; } = new();

    public InMemoryFiles Files { get; } = new();

    public RecordingScheduler Scheduler { get; } = new();

    public FakeAccounting Odoo { get; } = new();

    public FakeQrScanner Qr { get; }

    public IInvoiceReader[] Readers { get; }

    public ReadingCascade Cascade { get; }

    public ProcessingSettings Settings { get; }

    public InvoiceProcessor Processor() => new(
        Store, Keys, Files, Scheduler, Odoo, Cascade, new AsIsPreparer(), Time, Settings, NullLogger<InvoiceProcessor>.Instance);

    public InvoiceIntake Intake() => new(Store, Library, Keys, Files, Scheduler, Time, NullLogger<InvoiceIntake>.Instance);

    public LibraryService LibraryService() => new(Store, Library, Files, Scheduler, Time, NullLogger<LibraryService>.Instance);

    public ReviewService ReviewService() => new(Store, Scheduler, Time, Settings.Validation, NullLogger<ReviewService>.Instance);

    public DashboardService DashboardService(QuotaSettings? quotas = null) => new(Library, Time, quotas ?? new QuotaSettings());

    /// <summary>Uploads a file and returns its id.</summary>
    public async Task<string> UploadAsync(byte[]? content = null, string name = "fatura.pdf", string? folderId = null)
    {
        var result = await Intake().AcceptAsync(name, content ?? PdfBytes, "tester", folderId, TestContext.Current.CancellationToken);
        return result.Id;
    }

    /// <summary>An invoice whose QR has everything, with its supplier known in Odoo.</summary>
    public async Task<string> KnownSupplierInvoiceAsync(byte[]? content = null)
    {
        Odoo.Partners["501234560"] = 42;
        return await UploadAsync(content);
    }

    public Task<ProcessResult> ProcessAsync(string id) => Processor().ProcessAsync(id, TestContext.Current.CancellationToken);

    public InvoiceRecord this[string id] => Store[id];
}

internal static class RecordAssert
{
    public static void InReview(InvoiceRecord record, ReviewReason reason)
    {
        Assert.Equal(InvoiceStatus.NeedsReview, record.Status);
        Assert.Contains(record.Issues, issue => issue.Reason == reason);
    }
}
