using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Queues;
using OdooInvoiceIntake.Core.Processing;

namespace OdooInvoiceIntake.Functions.Storage;

/// <summary>The original files, in one private blob container.</summary>
public sealed class BlobFileStore : IFileStore
{
    private readonly BlobContainerClient _container;
    private readonly Once _ready;

    public BlobFileStore(BlobContainerClient container)
    {
        _container = container;
        _ready = new Once(() => container.CreateIfNotExistsAsync(PublicAccessType.None));
    }

    public async Task PutAsync(string name, ReadOnlyMemory<byte> content, string mediaType, CancellationToken cancellationToken)
    {
        await _ready.RunAsync().WaitAsync(cancellationToken).ConfigureAwait(false);
        await _container.GetBlobClient(name).UploadAsync(
            BinaryData.FromBytes(content),
            new BlobUploadOptions { HttpHeaders = new BlobHttpHeaders { ContentType = mediaType } },
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<byte[]> GetAsync(string name, CancellationToken cancellationToken)
    {
        var response = await _container.GetBlobClient(name).DownloadContentAsync(cancellationToken).ConfigureAwait(false);
        return response.Value.Content.ToArray();
    }

    public async Task DeleteAsync(string name, CancellationToken cancellationToken) =>
        await _container.GetBlobClient(name).DeleteIfExistsAsync(cancellationToken: cancellationToken).ConfigureAwait(false);

}

/// <summary>Sends invoice ids to the processing queue, base64-encoded as the queue trigger expects.</summary>
public sealed class QueueScheduler : IProcessingScheduler
{
    // A queue message can stay hidden for at most seven days.
    private static readonly TimeSpan MaxDelay = TimeSpan.FromDays(7);

    private readonly QueueClient _queue;
    private readonly Once _ready;

    public QueueScheduler(QueueClient queue)
    {
        _queue = queue;
        _ready = new Once(() => queue.CreateIfNotExistsAsync());
    }

    public async Task ScheduleAsync(string invoiceId, TimeSpan delay, CancellationToken cancellationToken)
    {
        await _ready.RunAsync().WaitAsync(cancellationToken).ConfigureAwait(false);
        var hidden = delay <= TimeSpan.Zero ? (TimeSpan?)null : delay < MaxDelay ? delay : MaxDelay;
        await _queue.SendMessageAsync(invoiceId, hidden, cancellationToken: cancellationToken).ConfigureAwait(false);
    }

}
