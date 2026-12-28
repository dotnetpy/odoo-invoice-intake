using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Azure.Cosmos;
using Microsoft.Extensions.Options;
using OdooInvoiceIntake.Core.Library;
using OdooInvoiceIntake.Core.Processing;

namespace OdooInvoiceIntake.Functions.Storage;

/// <summary>One document per duplicate key; the id is a hash of the key, the body names the owner.</summary>
public sealed record DuplicateKeyDocument(string Id, string Type, string InvoiceId)
{
    public const string DocumentKind = "key";

    public string Kind { get; init; } = DocumentKind;
}

/// <summary>A row of the count by status.</summary>
public sealed record StatusCountRow(InvoiceStatus Status, int Count);

/// <summary>How documents are written: camelCase, enums as text, generated at build time.</summary>
[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, UseStringEnumConverter = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(InvoiceRecord))]
[JsonSerializable(typeof(Folder))]
[JsonSerializable(typeof(DuplicateKeyDocument))]
[JsonSerializable(typeof(StatusCountRow))]
[JsonSerializable(typeof(int))]
[JsonSerializable(typeof(ServiceCall))]
[JsonSerializable(typeof(DateTimeOffset))]

// Query pages are read as arrays.
[JsonSerializable(typeof(InvoiceRecord[]))]
[JsonSerializable(typeof(Folder[]))]
[JsonSerializable(typeof(StatusCountRow[]))]
[JsonSerializable(typeof(int[]))]
[JsonSerializable(typeof(ServiceCall[]))]
public sealed partial class StorageJsonContext : JsonSerializerContext;

/// <summary>
/// The one Cosmos container, partitioned by <c>/kind</c>: invoices, folders and duplicate keys
/// each live in their own logical partition, so every query reads a single partition.
/// </summary>
public sealed class CosmosContainer
{
    public const string PartitionKeyPath = "/kind";

    private readonly CosmosClient _client;
    private readonly CosmosOptions _options;
    private readonly Once _ready;

    public CosmosContainer(CosmosClient client, IOptions<CosmosOptions> options)
    {
        _client = client;
        _options = options.Value;
        _ready = new Once(CreateAsync);
    }

    public async Task<Container> GetAsync(CancellationToken cancellationToken)
    {
        if (_options.CreateIfMissing)
        {
            await _ready.RunAsync().WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        return _client.GetContainer(_options.Database, _options.Container);
    }

    private async Task CreateAsync()
    {
        var database = (await _client.CreateDatabaseIfNotExistsAsync(_options.Database).ConfigureAwait(false)).Database;
        await database.CreateContainerIfNotExistsAsync(_options.Container, PartitionKeyPath).ConfigureAwait(false);
    }
}

internal static class CosmosQueries
{
    public static async Task<List<T>> ReadAllAsync<T>(Container container, QueryDefinition query, string kind, int limit, CancellationToken cancellationToken)
    {
        var results = new List<T>();
        using var feed = container.GetItemQueryIterator<T>(query, requestOptions: new QueryRequestOptions { PartitionKey = new PartitionKey(kind) });
        while (feed.HasMoreResults && results.Count < limit)
        {
            results.AddRange(await feed.ReadNextAsync(cancellationToken).ConfigureAwait(false));
        }

        return results.Count > limit ? results[..limit] : results;
    }
}

/// <summary>Invoice records.</summary>
public sealed class CosmosInvoiceStore(CosmosContainer cosmos) : IInvoiceStore
{
    private static readonly PartitionKey Partition = new(InvoiceRecord.DocumentKind);

    public async Task CreateAsync(InvoiceRecord record, CancellationToken cancellationToken)
    {
        var container = await cosmos.GetAsync(cancellationToken).ConfigureAwait(false);
        await container.CreateItemAsync(record, Partition, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    public async Task<Versioned<InvoiceRecord>?> GetAsync(string id, CancellationToken cancellationToken)
    {
        var container = await cosmos.GetAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var response = await container.ReadItemAsync<InvoiceRecord>(id, Partition, cancellationToken: cancellationToken).ConfigureAwait(false);
            return new Versioned<InvoiceRecord>(response.Resource, response.ETag);
        }
        catch (CosmosException error) when (error.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public async Task<Versioned<InvoiceRecord>?> TryReplaceAsync(Versioned<InvoiceRecord> current, InvoiceRecord updated, CancellationToken cancellationToken)
    {
        var container = await cosmos.GetAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var response = await container.ReplaceItemAsync(
                updated,
                updated.Id,
                Partition,
                new ItemRequestOptions { IfMatchEtag = current.Version },
                cancellationToken).ConfigureAwait(false);
            return new Versioned<InvoiceRecord>(response.Resource, response.ETag);
        }
        catch (CosmosException error) when (error.StatusCode is HttpStatusCode.PreconditionFailed or HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public async Task DeleteAsync(string id, CancellationToken cancellationToken)
    {
        var container = await cosmos.GetAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await container.DeleteItemAsync<InvoiceRecord>(id, Partition, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (CosmosException error) when (error.StatusCode == HttpStatusCode.NotFound)
        {
        }
    }
}

public sealed class CosmosDuplicateRegistry(CosmosContainer cosmos) : IDuplicateRegistry
{
    private static readonly PartitionKey Partition = new(DuplicateKeyDocument.DocumentKind);

    public async Task<string> ClaimAsync(string key, string invoiceId, CancellationToken cancellationToken)
    {
        var container = await cosmos.GetAsync(cancellationToken).ConfigureAwait(false);
        var document = Document(key, invoiceId);
        try
        {
            await container.CreateItemAsync(document, Partition, cancellationToken: cancellationToken).ConfigureAwait(false);
            return invoiceId;
        }
        catch (CosmosException error) when (error.StatusCode == HttpStatusCode.Conflict)
        {
            var existing = await container.ReadItemAsync<DuplicateKeyDocument>(document.Id, Partition, cancellationToken: cancellationToken).ConfigureAwait(false);
            return existing.Resource.InvoiceId;
        }
    }

    public async Task AssignAsync(string key, string invoiceId, CancellationToken cancellationToken)
    {
        var container = await cosmos.GetAsync(cancellationToken).ConfigureAwait(false);
        await container.UpsertItemAsync(Document(key, invoiceId), Partition, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    public async Task ReleaseAsync(string key, string invoiceId, CancellationToken cancellationToken)
    {
        var container = await cosmos.GetAsync(cancellationToken).ConfigureAwait(false);
        var id = DuplicateKeyNames.StorageId(key);
        try
        {
            var existing = await container.ReadItemAsync<DuplicateKeyDocument>(id, Partition, cancellationToken: cancellationToken).ConfigureAwait(false);
            if (existing.Resource.InvoiceId == invoiceId)
            {
                await container.DeleteItemAsync<DuplicateKeyDocument>(id, Partition, new ItemRequestOptions { IfMatchEtag = existing.ETag }, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (CosmosException error) when (error.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.PreconditionFailed)
        {
        }
    }

    private static DuplicateKeyDocument Document(string key, string invoiceId) =>
        new(DuplicateKeyNames.StorageId(key), key[..key.IndexOf(':', StringComparison.Ordinal)], invoiceId);
}

/// <summary>Folders and the library's lists, in the invoice and folder partitions.</summary>
public sealed class CosmosLibraryStore(CosmosContainer cosmos) : ILibraryStore
{
    private static readonly PartitionKey FolderPartition = new(Folder.DocumentKind);
    private const string Discarded = nameof(InvoiceStatus.Discarded);

    public async Task<IReadOnlyList<InvoiceRecord>> QueryAsync(InvoiceQuery query, CancellationToken cancellationToken)
    {
        var container = await cosmos.GetAsync(cancellationToken).ConfigureAwait(false);
        var definition = query.View switch
        {
            LibraryView.Folder when query.FolderId is null => new QueryDefinition(
                "SELECT * FROM c WHERE c.status != @discarded AND NOT IS_DEFINED(c.folderId) ORDER BY c.uploadedAt DESC"),
            LibraryView.Folder => new QueryDefinition(
                "SELECT * FROM c WHERE c.status != @discarded AND c.folderId = @folder ORDER BY c.uploadedAt DESC").WithParameter("@folder", query.FolderId),
            LibraryView.Recent => new QueryDefinition(
                "SELECT * FROM c WHERE c.status != @discarded ORDER BY c.updatedAt DESC"),
            LibraryView.Review => new QueryDefinition(
                "SELECT * FROM c WHERE c.status = 'NeedsReview' ORDER BY c.updatedAt DESC"),
            LibraryView.Recycle => new QueryDefinition(
                "SELECT * FROM c WHERE c.status = @discarded ORDER BY c.updatedAt DESC"),
            _ => new QueryDefinition(
                """
                SELECT * FROM c WHERE c.status != @discarded AND (
                    CONTAINS(c.name, @search, true)
                    OR CONTAINS(c.data.supplierName["value"], @search, true)
                    OR CONTAINS(c.data.documentNumber["value"], @search, true)
                    OR STARTSWITH(c.data.supplierNif["value"], @search, true))
                ORDER BY c.uploadedAt DESC
                """).WithParameter("@search", query.Search ?? ""),
        };
        var limit = query.View == LibraryView.Recent ? InvoiceQuery.RecentLimit : Math.Min(query.Limit, InvoiceQuery.MaxLimit);
        return await CosmosQueries.ReadAllAsync<InvoiceRecord>(container, definition.WithParameter("@discarded", Discarded), InvoiceRecord.DocumentKind, limit, cancellationToken).ConfigureAwait(false);
    }

    public async Task<StatusCounts> CountAsync(CancellationToken cancellationToken)
    {
        var container = await cosmos.GetAsync(cancellationToken).ConfigureAwait(false);
        var rows = await CosmosQueries.ReadAllAsync<StatusCountRow>(
            container,
            new QueryDefinition("SELECT c.status AS status, COUNT(1) AS count FROM c GROUP BY c.status"),
            InvoiceRecord.DocumentKind,
            100,
            cancellationToken).ConfigureAwait(false);
        return new StatusCounts(rows.ToDictionary(r => r.Status, r => r.Count));
    }

    public async Task<IReadOnlyList<InvoiceRecord>> UploadedBetweenAsync(DateTimeOffset start, DateTimeOffset until, int limit, CancellationToken cancellationToken)
    {
        var container = await cosmos.GetAsync(cancellationToken).ConfigureAwait(false);
        return await CosmosQueries.ReadAllAsync<InvoiceRecord>(
            container,
            new QueryDefinition("SELECT * FROM c WHERE c.uploadedAt >= @from AND c.uploadedAt < @to ORDER BY c.uploadedAt DESC")
                .WithParameter("@from", start.ToUniversalTime())
                .WithParameter("@to", until.ToUniversalTime()),
            InvoiceRecord.DocumentKind,
            limit,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<InvoiceRecord>> PendingAsync(int limit, CancellationToken cancellationToken)
    {
        var container = await cosmos.GetAsync(cancellationToken).ConfigureAwait(false);
        return await CosmosQueries.ReadAllAsync<InvoiceRecord>(
            container,
            new QueryDefinition($"SELECT TOP {limit} * FROM c WHERE c.status IN ('NeedsReview', 'Queued', 'Processing') ORDER BY c.uploadedAt ASC"),
            InvoiceRecord.DocumentKind,
            limit,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<ServiceCall>> CallsSinceAsync(DateTimeOffset since, CancellationToken cancellationToken)
    {
        var container = await cosmos.GetAsync(cancellationToken).ConfigureAwait(false);

        // A call changes its invoice, so only invoices changed since then can hold one.
        return await CosmosQueries.ReadAllAsync<ServiceCall>(
            container,
            new QueryDefinition("SELECT VALUE k FROM c JOIN k IN c.calls WHERE c.updatedAt >= @since AND k.at >= @since")
                .WithParameter("@since", since.ToUniversalTime()),
            InvoiceRecord.DocumentKind,
            100_000,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<int> CountInFolderAsync(string folderId, CancellationToken cancellationToken)
    {
        var container = await cosmos.GetAsync(cancellationToken).ConfigureAwait(false);
        var counts = await CosmosQueries.ReadAllAsync<int>(
            container,
            new QueryDefinition("SELECT VALUE COUNT(1) FROM c WHERE c.folderId = @folder AND c.status != @discarded")
                .WithParameter("@folder", folderId)
                .WithParameter("@discarded", Discarded),
            InvoiceRecord.DocumentKind,
            10,
            cancellationToken).ConfigureAwait(false);
        return counts.Sum();
    }

    public async Task<IReadOnlyList<Folder>> FoldersAsync(CancellationToken cancellationToken)
    {
        var container = await cosmos.GetAsync(cancellationToken).ConfigureAwait(false);
        return await CosmosQueries.ReadAllAsync<Folder>(container, new QueryDefinition("SELECT * FROM c"), Folder.DocumentKind, 10_000, cancellationToken).ConfigureAwait(false);
    }

    public async Task<Folder?> FolderAsync(string id, CancellationToken cancellationToken)
    {
        var container = await cosmos.GetAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return (await container.ReadItemAsync<Folder>(id, FolderPartition, cancellationToken: cancellationToken).ConfigureAwait(false)).Resource;
        }
        catch (CosmosException error) when (error.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public async Task SaveFolderAsync(Folder folder, CancellationToken cancellationToken)
    {
        var container = await cosmos.GetAsync(cancellationToken).ConfigureAwait(false);
        await container.UpsertItemAsync(folder, FolderPartition, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    public async Task DeleteFolderAsync(string id, CancellationToken cancellationToken)
    {
        var container = await cosmos.GetAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await container.DeleteItemAsync<Folder>(id, FolderPartition, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (CosmosException error) when (error.StatusCode == HttpStatusCode.NotFound)
        {
        }
    }
}
