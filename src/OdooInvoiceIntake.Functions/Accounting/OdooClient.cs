using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OdooInvoiceIntake.Core.Processing;

namespace OdooInvoiceIntake.Functions.Accounting;

/// <summary>
/// Calls Odoo's JSON-2 API: <c>POST /json/2/&lt;model&gt;/&lt;method&gt;</c> with a bearer API key.
/// Every call passes a guard before anything is sent:
/// <list type="bullet">
/// <item>read methods always pass;</item>
/// <item>in <see cref="OdooMode.DryRun"/> every other method is refused;</item>
/// <item>in <see cref="OdooMode.Live"/> only these writes pass: creating suppliers and their tag,
/// creating draft vendor bills (<c>in_invoice</c>), creating attachments on bills, and deleting a
/// bill this client created.</item>
/// </list>
/// Errors carry the status and Odoo's error name, never the message, the URL or the key.
/// </summary>
public sealed partial class OdooClient
{
    public static readonly FrozenSet<string> ReadMethods =
        new[] { "search", "search_read", "search_count", "read", "fields_get" }.ToFrozenSet();

    /// <summary>The name of the HTTP client, configured with its retry policy at registration.</summary>
    public const string HttpClientName = "odoo";

    private readonly IHttpClientFactory _http;
    private readonly OdooOptions _options;
    private readonly ILogger<OdooClient> _logger;
    private readonly ConcurrentDictionary<long, byte> _createdBills = new();

    public OdooClient(IHttpClientFactory http, IOptions<OdooOptions> options, ILogger<OdooClient> logger)
    {
        _http = http;
        _options = options.Value;
        _logger = logger;
    }

    /// <summary>True for a call that only reads, the only kind that may be retried.</summary>
    public static bool IsRead(Uri? requestUri) =>
        requestUri is not null && ReadMethods.Contains(requestUri.Segments[^1].TrimEnd('/'));

    public OdooMode Mode => _options.Mode;

    /// <summary>Calls <paramref name="model"/>.<paramref name="method"/> with named arguments (and <c>ids</c>).</summary>
    public async Task<JsonNode?> CallAsync(string model, string method, JsonObject arguments, CancellationToken cancellationToken)
    {
        Guard(model, method, arguments);
        if (!_options.IsConfigured)
        {
            throw new AccountingException(AccountingFailure.NotConfigured, "odoo is not configured");
        }

        var what = $"odoo {model}.{method}";
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(BaseUri, $"json/2/{model}/{method}"))
        {
            Content = JsonContent.Create(arguments),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("bearer", _options.ApiKey);
        request.Headers.Add("X-Odoo-Database", _options.Database);
        request.Headers.UserAgent.Add(new ProductInfoHeaderValue("OdooInvoiceIntake", "1.0"));

        HttpResponseMessage response;
        try
        {
            response = await _http.CreateClient(HttpClientName).SendAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException error)
        {
            throw new AccountingException(AccountingFailure.Transient, $"{what}: unreachable ({error.HttpRequestError})", innerException: error);
        }
        catch (TaskCanceledException error) when (!cancellationToken.IsCancellationRequested)
        {
            throw new AccountingException(AccountingFailure.Transient, $"{what}: timed out", innerException: error);
        }

        using (response)
        {
            var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
            {
                var result = body.Length == 0 ? null : JsonNode.Parse(body);
                Remember(model, method, result);
                return result;
            }

            var failure = Classify(response.StatusCode);
            var detail = $"{what}: HTTP {(int)response.StatusCode} {ErrorName(body)}".TrimEnd();
            LogFailed(model, method, (int)response.StatusCode, failure);
            throw new AccountingException(failure, detail, RetryAfter(response));
        }
    }

    internal static AccountingFailure Classify(HttpStatusCode status) => (int)status switch
    {
        401 or 403 => AccountingFailure.Unauthorized,
        408 or 429 or >= 500 => AccountingFailure.Transient,
        _ => AccountingFailure.Rejected,
    };

    private Uri BaseUri => new(_options.Url!.AbsoluteUri.TrimEnd('/') + "/");

    private void Guard(string model, string method, JsonObject arguments)
    {
        if (ReadMethods.Contains(method))
        {
            return;
        }

        if (_options.Mode != OdooMode.Live)
        {
            throw Refused(model, method, "dry run");
        }

        bool allowed;
        try
        {
            allowed = (model, method) switch
            {
                ("res.partner", "create") or ("res.partner.category", "create") => true,
                ("account.move", "create") => IsDraftVendorBill(arguments),
                ("account.move", "unlink") => IdsOf(arguments) is { Count: > 0 } ids && ids.All(_createdBills.ContainsKey),
                ("ir.attachment", "create") => AllValues(arguments, vals => vals["res_model"]?.GetValue<string>() == "account.move"),
                _ => false,
            };
        }
        catch (Exception error) when (error is InvalidOperationException or FormatException)
        {
            allowed = false;
        }

        if (!allowed)
        {
            throw Refused(model, method, "not allowed");
        }
    }

    private AccountingException Refused(string model, string method, string why)
    {
        LogRefused(model, method, why);
        return new AccountingException(AccountingFailure.WriteRefused, $"odoo {model}.{method} refused before sending: {why}");
    }

    // A bill is created only as a vendor bill, and never with a state: Odoo creates it as a draft.
    private static bool IsDraftVendorBill(JsonObject arguments) =>
        AllValues(arguments, vals => vals["move_type"]?.GetValue<string>() == "in_invoice" && !vals.ContainsKey("state"));

    private static bool AllValues(JsonObject arguments, Func<JsonObject, bool> check) =>
        arguments["vals_list"] is JsonArray { Count: > 0 } list && list.All(item => item is JsonObject vals && check(vals));

    private static List<long>? IdsOf(JsonObject arguments) =>
        arguments["ids"] is JsonArray ids ? [.. ids.Select(id => AsLong(id) ?? 0)] : null;

    private void Remember(string model, string method, JsonNode? result)
    {
        if (model == "account.move" && method == "create" && result is JsonArray ids)
        {
            foreach (var id in ids)
            {
                if (AsLong(id) is { } created)
                {
                    _createdBills.TryAdd(created, 0);
                }
            }
        }
    }

    // Ids come back from Odoo as JSON numbers, and are built in code as ints.
    private static long? AsLong(JsonNode? node) => node switch
    {
        JsonValue value when value.TryGetValue<long>(out var number) => number,
        JsonValue value when value.TryGetValue<int>(out var number) => number,
        _ => null,
    };

    // Odoo's error body names the exception class; its message can hold record data, so it is left out.
    private static string ErrorName(string body)
    {
        try
        {
            return JsonNode.Parse(body)?["name"]?.GetValue<string>() ?? "";
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException)
        {
            return "";
        }
    }

    private static TimeSpan? RetryAfter(HttpResponseMessage response) =>
        response.Headers.RetryAfter switch
        {
            { Delta: { } delta } => delta,
            { Date: { } date } => date - DateTimeOffset.UtcNow,
            _ => null,
        };

    [LoggerMessage(Level = LogLevel.Warning, Message = "Odoo {Model}.{Method} refused before sending: {Why}")]
    private partial void LogRefused(string model, string method, string why);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Odoo {Model}.{Method} failed with HTTP {Status} ({Failure})")]
    private partial void LogFailed(string model, string method, int status, AccountingFailure failure);
}
