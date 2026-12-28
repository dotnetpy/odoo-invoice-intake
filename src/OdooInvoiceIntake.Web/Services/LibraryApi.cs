using System.Collections.Immutable;
using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Components.WebAssembly.Authentication;
using OdooInvoiceIntake.Core.Library;

namespace OdooInvoiceIntake.Web.Services;

/// <summary>Where the API is.</summary>
public sealed record ApiSettings(Uri BaseAddress)
{
    public Uri Invoices => new(BaseAddress, "invoices");

    public Uri File(string id, bool download = false) =>
        new(BaseAddress, $"invoices/{Uri.EscapeDataString(id)}/file{(download ? "?download=1" : "")}");
}

/// <summary>The API could not be reached, or answered with an error code.</summary>
public sealed class ApiException(string code, HttpStatusCode? status = null)
    : Exception($"API error: {code}")
{
    public string Code { get; } = code;

    public HttpStatusCode? Status { get; } = status;
}

/// <summary>The library API, through the shared generated JSON.</summary>
public sealed class LibraryApi(HttpClient http)
{
    private static ApiJsonContext Json => ApiJsonContext.Default;

    public Task<ImmutableArray<InvoiceSummary>> ListAsync(LibraryView view, string? folderId, string? search, CancellationToken cancellationToken) =>
        ListAsync(view, folderId, search, null, cancellationToken);

    public Task<ImmutableArray<InvoiceSummary>> ListAsync(LibraryView view, string? folderId, string? search, ReportFilter? report, CancellationToken cancellationToken)
    {
        var query = $"invoices?view={view.ToString().ToLowerInvariant()}";
        if (report is not null)
        {
            query += "&" + ReportLinks.Query(report);
        }

        if (folderId is not null)
        {
            query += $"&folder={Uri.EscapeDataString(folderId)}";
        }

        if (!string.IsNullOrWhiteSpace(search))
        {
            query += $"&q={Uri.EscapeDataString(search.Trim())}";
        }

        return GetAsync(query, Json.ImmutableArrayInvoiceSummary, cancellationToken);
    }

    public async Task<InvoiceDetail?> DetailAsync(string id, CancellationToken cancellationToken)
    {
        try
        {
            return await GetAsync($"invoices/{Uri.EscapeDataString(id)}", Json.InvoiceDetail, cancellationToken);
        }
        catch (ApiException error) when (error.Status == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public async Task<CorrectionAnswer> CorrectAsync(string id, CorrectionRequest request, CancellationToken cancellationToken)
    {
        using var response = await SendAsync(
            HttpMethod.Post,
            $"invoices/{Uri.EscapeDataString(id)}/correct",
            JsonContent.Create(request, Json.CorrectionRequest),
            cancellationToken);
        return await response.Content.ReadFromJsonAsync(Json.CorrectionAnswer, cancellationToken) ?? throw new ApiException("empty");
    }

    public Task<DashboardReport> DashboardAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken) =>
        GetAsync($"dashboard?{ReportLinks.Query(new ReportFilter(from, to))}", Json.DashboardReport, cancellationToken);

    public Task<CallerInfo> MeAsync(CancellationToken cancellationToken) =>
        GetAsync("me", Json.CallerInfo, cancellationToken);

    /// <summary>The original file, read with the session's token.</summary>
    public async Task<(byte[] Content, string MediaType)> FileAsync(string id, CancellationToken cancellationToken)
    {
        using var response = await SendAsync(HttpMethod.Get, $"invoices/{Uri.EscapeDataString(id)}/file", null, cancellationToken);
        var content = await response.Content.ReadAsByteArrayAsync(cancellationToken);
        return (content, response.Content.Headers.ContentType?.MediaType ?? "application/octet-stream");
    }

    public Task<ImmutableArray<FolderInfo>> FoldersAsync(CancellationToken cancellationToken) =>
        GetAsync("folders", Json.ImmutableArrayFolderInfo, cancellationToken);

    public Task<LibraryCounts> CountsAsync(CancellationToken cancellationToken) =>
        GetAsync("library/counts", Json.LibraryCounts, cancellationToken);

    public Task RenameAsync(string id, string name, CancellationToken cancellationToken) =>
        SendAsync(HttpMethod.Patch, $"invoices/{Uri.EscapeDataString(id)}", JsonContent.Create(new RenameRequest(name), Json.RenameRequest), cancellationToken);

    public async Task<BatchAnswer> BatchAsync(string action, IEnumerable<string> ids, string? folderId, CancellationToken cancellationToken)
    {
        using var response = await SendAsync(
            HttpMethod.Post,
            $"invoices/batch/{action}",
            JsonContent.Create(new BatchRequest([.. ids], folderId), Json.BatchRequest),
            cancellationToken);
        return await response.Content.ReadFromJsonAsync(Json.BatchAnswer, cancellationToken) ?? new BatchAnswer([]);
    }

    public async Task<FolderInfo> CreateFolderAsync(string name, string? parentId, CancellationToken cancellationToken)
    {
        using var response = await SendAsync(HttpMethod.Post, "folders", JsonContent.Create(new FolderRequest(name, parentId), Json.FolderRequest), cancellationToken);
        return await response.Content.ReadFromJsonAsync(Json.FolderInfo, cancellationToken) ?? throw new ApiException("invalid");
    }

    public Task UpdateFolderAsync(string id, FolderRequest request, CancellationToken cancellationToken) =>
        SendAsync(HttpMethod.Patch, $"folders/{Uri.EscapeDataString(id)}", JsonContent.Create(request, Json.FolderRequest), cancellationToken);

    public Task DeleteFolderAsync(string id, CancellationToken cancellationToken) =>
        SendAsync(HttpMethod.Delete, $"folders/{Uri.EscapeDataString(id)}", null, cancellationToken);

    private async Task<T> GetAsync<T>(string path, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> type, CancellationToken cancellationToken)
    {
        using var response = await SendAsync(HttpMethod.Get, path, null, cancellationToken);
        return await response.Content.ReadFromJsonAsync(type, cancellationToken) ?? throw new ApiException("empty");
    }

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, HttpContent? content, CancellationToken cancellationToken)
    {
        HttpResponseMessage response;
        try
        {
            using var request = new HttpRequestMessage(method, path) { Content = content };
            response = await http.SendAsync(request, cancellationToken);
        }
        catch (HttpRequestException)
        {
            throw new ApiException("offline");
        }
        catch (AccessTokenNotAvailableException missing)
        {
            // The session expired or never started: back to the sign-in page.
            missing.Redirect();
            throw new ApiException("unauthorized", HttpStatusCode.Unauthorized);
        }

        if (response.IsSuccessStatusCode)
        {
            return response;
        }

        using (response)
        {
            var error = await ReadErrorAsync(response, cancellationToken);
            throw new ApiException(error, response.StatusCode);
        }
    }

    private static async Task<string> ReadErrorAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            return (await response.Content.ReadFromJsonAsync(Json.ApiError, cancellationToken))?.Error ?? "error";
        }
        catch (System.Text.Json.JsonException)
        {
            return "error";
        }
    }
}
