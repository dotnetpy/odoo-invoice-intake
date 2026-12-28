using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using OdooInvoiceIntake.Core.Validation;

namespace OdooInvoiceIntake.Core.Processing;

/// <summary>The file types accepted, recognized by their first bytes, not by the name or the declared type.</summary>
public static class FileTypes
{
    public const string Pdf = "application/pdf";
    public const string Jpeg = "image/jpeg";
    public const string Png = "image/png";
    public const string WebP = "image/webp";

    public static string? Detect(ReadOnlySpan<byte> content) => content switch
    {
        [0x25, 0x50, 0x44, 0x46, 0x2D, ..] => Pdf,
        [0xFF, 0xD8, 0xFF, ..] => Jpeg,
        [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, ..] => Png,
        [0x52, 0x49, 0x46, 0x46, _, _, _, _, 0x57, 0x45, 0x42, 0x50, ..] => WebP,
        _ => null,
    };

    public static string Extension(string mediaType) => mediaType switch
    {
        Pdf => ".pdf",
        Jpeg => ".jpg",
        Png => ".png",
        WebP => ".webp",
        _ => "",
    };

    /// <summary>The file name without folders or control characters, with the extension of its type.</summary>
    public static string SafeName(string? fileName, string mediaType)
    {
        var name = Path.GetFileName((fileName ?? "").Replace('\\', '/'));
        name = new string([.. name.Where(c => !char.IsControl(c))]).Trim();
        if (name.Length > 120)
        {
            name = name[..120];
        }

        if (name.Length == 0)
        {
            name = "document";
        }

        var extension = Extension(mediaType);
        return name.EndsWith(extension, StringComparison.OrdinalIgnoreCase) ? name : name + extension;
    }

    public static string Sha256(ReadOnlySpan<byte> content) => Convert.ToHexStringLower(SHA256.HashData(content));
}

/// <summary>The keys of <see cref="DuplicateKeys"/> as registry entries.</summary>
public static class DuplicateKeyNames
{
    public static IEnumerable<string> From(DuplicateKeys keys)
    {
        if (keys.FileSha256 is { } sha)
        {
            yield return File(sha);
        }

        if (keys.SupplierDocument is { } document)
        {
            yield return $"doc:{document.SupplierNif}|{document.DocumentNumber}";
        }

        if (keys.Atcud is { } atcud)
        {
            yield return $"atcud:{atcud}";
        }
    }

    public static string File(string sha256) => $"sha:{sha256}";

    /// <summary>A key as a storage id: document numbers hold characters ids cannot, such as '/'.</summary>
    public static string StorageId(string key) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
}

public enum UploadRejection
{
    Empty,
    TooLarge,
    UnsupportedType,
    UnknownFolder,
}

/// <summary>The answer to an upload: the new invoice, or the earlier one it repeats.</summary>
public sealed record UploadResult(string Id, InvoiceStatus Status, string? DuplicateOf = null);

public sealed class UploadRejectedException(UploadRejection rejection)
    : Exception($"Upload rejected: {rejection}.")
{
    public UploadRejection Rejection { get; } = rejection;
}

/// <summary>
/// Receives an uploaded file: stores the original, records the invoice as queued and puts its id in
/// the queue. A file already received is recorded as a duplicate and not stored again.
/// </summary>
public sealed partial class InvoiceIntake(
    IInvoiceStore invoices,
    Library.ILibraryStore library,
    IDuplicateRegistry keys,
    IFileStore files,
    IProcessingScheduler scheduler,
    TimeProvider time,
    ILogger<InvoiceIntake> logger)
{
    public const long DefaultMaxBytes = 20 * 1024 * 1024;

    public long MaxBytes { get; init; } = DefaultMaxBytes;

    public async Task<UploadResult> AcceptAsync(string? fileName, ReadOnlyMemory<byte> content, string? uploadedBy, string? folderId, CancellationToken cancellationToken)
    {
        if (folderId is not null && await library.FolderAsync(folderId, cancellationToken).ConfigureAwait(false) is null)
        {
            throw new UploadRejectedException(UploadRejection.UnknownFolder);
        }

        if (content.IsEmpty)
        {
            throw new UploadRejectedException(UploadRejection.Empty);
        }

        if (content.Length > MaxBytes)
        {
            throw new UploadRejectedException(UploadRejection.TooLarge);
        }

        var mediaType = FileTypes.Detect(content.Span) ?? throw new UploadRejectedException(UploadRejection.UnsupportedType);
        var now = time.GetUtcNow();
        var record = new InvoiceRecord
        {
            Id = Guid.CreateVersion7(now).ToString("N"),
            FileName = FileTypes.SafeName(fileName, mediaType),
            MediaType = mediaType,
            Size = content.Length,
            Sha256 = FileTypes.Sha256(content.Span),
            UploadedBy = uploadedBy,
            FolderId = folderId,
            UploadedAt = now,
            UpdatedAt = now,
        };

        var fileKey = DuplicateKeyNames.File(record.Sha256);
        var owner = await keys.ClaimAsync(fileKey, record.Id, cancellationToken).ConfigureAwait(false);
        if (owner != record.Id)
        {
            var earlier = await invoices.GetAsync(owner, cancellationToken).ConfigureAwait(false);
            if (earlier is not null && earlier.Value.Status != InvoiceStatus.Discarded)
            {
                var duplicate = record.MoveTo(InvoiceStatus.Duplicate, now, "same file") with { DuplicateOf = owner };
                await invoices.CreateAsync(duplicate, cancellationToken).ConfigureAwait(false);
                LogDuplicate(record.Id, owner);
                return new UploadResult(record.Id, InvoiceStatus.Duplicate, owner);
            }

            // The earlier one was discarded: this upload takes its place.
            await keys.AssignAsync(fileKey, record.Id, cancellationToken).ConfigureAwait(false);
        }

        record = record.MoveTo(InvoiceStatus.Queued, now, "uploaded") with
        {
            BlobName = $"originals/{record.Id}{FileTypes.Extension(mediaType)}",
        };
        await files.PutAsync(record.BlobName, content, mediaType, cancellationToken).ConfigureAwait(false);
        await invoices.CreateAsync(record, cancellationToken).ConfigureAwait(false);
        try
        {
            await scheduler.ScheduleAsync(record.Id, TimeSpan.Zero, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            // Without a queue message nothing would process it: undo, so the upload can be sent again.
            await invoices.DeleteAsync(record.Id, CancellationToken.None).ConfigureAwait(false);
            await files.DeleteAsync(record.BlobName, CancellationToken.None).ConfigureAwait(false);
            await keys.ReleaseAsync(fileKey, record.Id, CancellationToken.None).ConfigureAwait(false);
            throw;
        }

        LogQueued(record.Id, mediaType, record.Size);
        return new UploadResult(record.Id, InvoiceStatus.Queued);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Invoice {InvoiceId} queued ({MediaType}, {Size} bytes)")]
    private partial void LogQueued(string invoiceId, string mediaType, long size);

    [LoggerMessage(Level = LogLevel.Information, Message = "Invoice {InvoiceId} is the same file as {EarlierId}")]
    private partial void LogDuplicate(string invoiceId, string earlierId);
}
