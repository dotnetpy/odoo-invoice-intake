using OdooInvoiceIntake.Core.Library;

namespace OdooInvoiceIntake.Web.Services;

/// <summary>
/// The original documents, always read through the API with the session's token and shown from
/// page-local addresses, so a link to the API never works without signing in.
/// </summary>
public sealed class OriginalFiles(LibraryApi api, LibraryScript script)
{
    /// <summary>A page-local address for the document; release it with <see cref="ReleaseAsync"/>.</summary>
    public async Task<string?> UrlAsync(InvoiceSummary invoice, CancellationToken cancellationToken)
    {
        var (content, mediaType) = await api.FileAsync(invoice.Id, cancellationToken);
        return await script.ObjectUrlAsync(content, mediaType);
    }

    public ValueTask ReleaseAsync(string url) => script.ReleaseUrlAsync(url);

    public async Task OpenAsync(InvoiceSummary invoice, CancellationToken cancellationToken = default)
    {
        var (content, mediaType) = await api.FileAsync(invoice.Id, cancellationToken);
        await script.OpenBytesAsync(content, mediaType);
    }

    public async Task SaveAsync(InvoiceSummary invoice, CancellationToken cancellationToken = default)
    {
        var (content, mediaType) = await api.FileAsync(invoice.Id, cancellationToken);
        await script.SaveAsync(invoice.Name, mediaType, content);
    }
}
