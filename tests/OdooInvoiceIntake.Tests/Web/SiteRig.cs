using System.Collections.Immutable;
using System.Net;
using System.Text;
using System.Text.Json;
using Bunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.FluentUI.AspNetCore.Components;
using OdooInvoiceIntake.Core.Library;
using OdooInvoiceIntake.Core.Processing;
using OdooInvoiceIntake.Core.Validation;
using OdooInvoiceIntake.Web.Services;

namespace OdooInvoiceIntake.Tests.Web;

/// <summary>A fake API: answers by method and path, and records what the site sent.</summary>
internal sealed class FakeApi : HttpMessageHandler
{
    private readonly Dictionary<string, Func<HttpRequestMessage, (HttpStatusCode, string)>> _routes = new(StringComparer.Ordinal);

    public List<(string Call, string? Body)> Calls { get; } = [];

    public FakeApi On(string call, Func<HttpRequestMessage, (HttpStatusCode, string)> answer)
    {
        _routes[call] = answer;
        return this;
    }

    public FakeApi On(string call, string json, HttpStatusCode status = HttpStatusCode.OK) => On(call, _ => (status, json));

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var call = $"{request.Method} {request.RequestUri!.PathAndQuery}";
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        Calls.Add((call, body));
        var match = _routes.Keys.Where(k => call.StartsWith(k, StringComparison.Ordinal)).OrderByDescending(k => k.Length).FirstOrDefault();
        var (status, json) = match is null ? (HttpStatusCode.NotFound, """{"error":"not_found"}""") : _routes[match](request);
        return new HttpResponseMessage(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    }
}

internal static class SiteRig
{
    public static readonly DateTimeOffset Now = new(2024, 6, 30, 9, 0, 0, TimeSpan.Zero);

    public static FakeApi Api(params InvoiceSummary[] invoices) => new FakeApi()
        .On("GET /api/invoices?view=", Json(invoices.ToImmutableArray(), ApiJsonContext.Default.ImmutableArrayInvoiceSummary))
        .On("GET /api/folders", Json(ImmutableArray.Create(new FolderInfo("f1", "Suppliers", null)), ApiJsonContext.Default.ImmutableArrayFolderInfo))
        .On("GET /api/me", Json(new CallerInfo("Ana Sintética", ["Admin"]), ApiJsonContext.Default.CallerInfo))
        .On("GET /api/library/counts", Json(new LibraryCounts(1, 0, 0, 1, 0), ApiJsonContext.Default.LibraryCounts));

    public static BunitContext Context(FakeApi api)
    {
        var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        var settings = new ApiSettings(new Uri("http://localhost:7071/api/"));
        context.Services.AddSingleton(settings);
        context.Services.AddSingleton(new HttpClient(api) { BaseAddress = settings.BaseAddress });
        context.Services.AddScoped<LibraryApi>();
        context.Services.AddScoped<LibraryScript>();
        context.Services.AddScoped<UploadManager>();
        context.Services.AddScoped<LibraryState>();
        context.Services.AddScoped<OriginalFiles>();
        context.Services.AddSingleton(new SiteAuthSettings(null, null, null));
        context.Services.AddScoped<ApiToken>();
        context.Services.AddSingleton<TimeProvider>(new Microsoft.Extensions.Time.Testing.FakeTimeProvider(Now));
        context.Services.AddFluentUIComponents();
        return context;
    }

    public static InvoiceSummary Invoice(
        string id,
        string name,
        InvoiceStatus status,
        string? supplier = "Fornecedor Sintético Lda",
        decimal? total = 123.00m,
        ImmutableArray<ReviewReason> reasons = default,
        bool hasOriginal = true) =>
        new(id, name, null, status, "application/pdf", 2048, Now, Now, null, supplier, "501234560", "FT A/1", new DateOnly(2024, 6, 1),
            total, reasons.IsDefault ? [] : reasons, status == InvoiceStatus.Posted ? 77 : null, null, hasOriginal);

    public static string Json<T>(T value, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> type) => JsonSerializer.Serialize(value, type);
}
