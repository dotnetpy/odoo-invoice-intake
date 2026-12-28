using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using OdooInvoiceIntake.Core.Processing;
using OdooInvoiceIntake.Core.Tax;
using OdooInvoiceIntake.Functions.Accounting;

namespace OdooInvoiceIntake.Tests;

/// <summary>An HTTP handler that answers from a function and records each request.</summary>
internal sealed class FakeOdooHandler(Func<HttpRequestMessage, JsonObject, HttpResponseMessage> answer) : HttpMessageHandler
{
    public List<(HttpRequestMessage Request, JsonObject Body)> Requests { get; } = [];

    public IEnumerable<string> Calls => Requests.Select(r => r.Request.RequestUri!.AbsolutePath);

    public static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancellationToken))!.AsObject();
        Requests.Add((request, body));
        return answer(request, body);
    }
}

internal sealed class FakeHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
{
    public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
}

public sealed class OdooClientTests
{
    private const string TestKey = "test-api-key";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    internal static OdooOptions Options(OdooMode mode = OdooMode.Live) => new()
    {
        Mode = mode,
        Url = new Uri("https://odoo.example.invalid/"),
        Database = "test-db",
        ApiKey = TestKey,
    };

    internal static OdooClient Client(FakeOdooHandler handler, OdooOptions? options = null) =>
        new(new FakeHttpClientFactory(handler), Microsoft.Extensions.Options.Options.Create(options ?? Options()), NullLogger<OdooClient>.Instance);

    private static FakeOdooHandler Answering(string json) => new((_, _) => FakeOdooHandler.Json(json));

    private static JsonObject DraftBill(string moveType = "in_invoice") => new()
    {
        ["vals_list"] = new JsonArray(new JsonObject { ["move_type"] = moveType, ["partner_id"] = 1 }),
    };

    [Fact]
    public async Task A_call_posts_to_the_JSON_2_route_with_the_key_and_database()
    {
        var handler = Answering("[1,2]");

        var result = await Client(handler).CallAsync("res.partner", "search", new JsonObject { ["domain"] = new JsonArray() }, Token);

        Assert.Equal("[1,2]", result!.ToJsonString());
        var (request, body) = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("https://odoo.example.invalid/json/2/res.partner/search", request.RequestUri!.AbsoluteUri);
        Assert.Equal("bearer", request.Headers.Authorization!.Scheme);
        Assert.Equal(TestKey, request.Headers.Authorization.Parameter);
        Assert.Equal(["test-db"], request.Headers.GetValues("X-Odoo-Database"));
        Assert.True(body.ContainsKey("domain"));
    }

    [Theory]
    [InlineData("account.move", "create")]
    [InlineData("res.partner", "create")]
    [InlineData("ir.attachment", "create")]
    [InlineData("account.move", "write")]
    [InlineData("account.move", "unlink")]
    [InlineData("account.move", "action_post")]
    public async Task A_dry_run_refuses_every_write_before_it_is_sent(string model, string method)
    {
        var handler = Answering("[1]");

        var error = await Assert.ThrowsAsync<AccountingException>(
            () => Client(handler, Options(OdooMode.DryRun)).CallAsync(model, method, DraftBill(), Token));

        Assert.Equal(AccountingFailure.WriteRefused, error.Failure);
        Assert.Empty(handler.Requests);
    }

    [Theory]
    [InlineData("search")]
    [InlineData("search_read")]
    [InlineData("search_count")]
    [InlineData("read")]
    [InlineData("fields_get")]
    public async Task A_dry_run_lets_reads_through(string method)
    {
        var handler = Answering("[]");

        await Client(handler, Options(OdooMode.DryRun)).CallAsync("account.move", method, [], Token);

        Assert.Single(handler.Requests);
    }

    [Theory]
    [InlineData("account.move", "write")]
    [InlineData("account.move", "action_post")]
    [InlineData("res.partner", "write")]
    [InlineData("res.partner", "unlink")]
    [InlineData("account.tax", "create")]
    public async Task Live_refuses_writes_outside_drafts_attachments_and_suppliers(string model, string method)
    {
        var handler = Answering("true");

        var error = await Assert.ThrowsAsync<AccountingException>(() => Client(handler).CallAsync(model, method, DraftBill(), Token));

        Assert.Equal(AccountingFailure.WriteRefused, error.Failure);
        Assert.Empty(handler.Requests);
    }

    [Theory]
    [InlineData("out_invoice")]
    [InlineData("entry")]
    [InlineData("in_refund")]
    public async Task Live_creates_only_vendor_bills(string moveType)
    {
        var handler = Answering("[1]");

        await Assert.ThrowsAsync<AccountingException>(() => Client(handler).CallAsync("account.move", "create", DraftBill(moveType), Token));

        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task Live_never_creates_a_bill_with_a_state()
    {
        var handler = Answering("[1]");
        var posted = DraftBill();
        posted["vals_list"]![0]!["state"] = "posted";

        await Assert.ThrowsAsync<AccountingException>(() => Client(handler).CallAsync("account.move", "create", posted, Token));

        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task Live_attaches_only_to_bills()
    {
        var handler = Answering("[1]");
        var other = new JsonObject { ["vals_list"] = new JsonArray(new JsonObject { ["res_model"] = "res.partner", ["res_id"] = 1 }) };

        await Assert.ThrowsAsync<AccountingException>(() => Client(handler).CallAsync("ir.attachment", "create", other, Token));

        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task Live_deletes_only_a_bill_it_created()
    {
        var handler = new FakeOdooHandler((request, _) =>
            FakeOdooHandler.Json(request.RequestUri!.AbsolutePath.EndsWith("/create", StringComparison.Ordinal) ? "[31]" : "true"));
        var client = Client(handler);

        await Assert.ThrowsAsync<AccountingException>(() => client.CallAsync("account.move", "unlink", new JsonObject { ["ids"] = new JsonArray(31) }, Token));
        await client.CallAsync("account.move", "create", DraftBill(), Token);
        await Assert.ThrowsAsync<AccountingException>(() => client.CallAsync("account.move", "unlink", new JsonObject { ["ids"] = new JsonArray(31, 32) }, Token));
        await client.CallAsync("account.move", "unlink", new JsonObject { ["ids"] = new JsonArray(31) }, Token);

        Assert.Equal(["/json/2/account.move/create", "/json/2/account.move/unlink"], handler.Calls);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, AccountingFailure.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden, AccountingFailure.Unauthorized)]
    [InlineData(HttpStatusCode.TooManyRequests, AccountingFailure.Transient)]
    [InlineData(HttpStatusCode.RequestTimeout, AccountingFailure.Transient)]
    [InlineData(HttpStatusCode.InternalServerError, AccountingFailure.Transient)]
    [InlineData(HttpStatusCode.BadGateway, AccountingFailure.Transient)]
    [InlineData(HttpStatusCode.ServiceUnavailable, AccountingFailure.Transient)]
    [InlineData(HttpStatusCode.UnprocessableContent, AccountingFailure.Rejected)]
    [InlineData(HttpStatusCode.NotFound, AccountingFailure.Rejected)]
    [InlineData(HttpStatusCode.BadRequest, AccountingFailure.Rejected)]
    public void Statuses_are_classified(HttpStatusCode status, AccountingFailure expected) =>
        Assert.Equal(expected, OdooClient.Classify(status));

    [Fact]
    public async Task An_error_names_the_status_and_Odoo_error_but_not_its_message_the_URL_or_the_key()
    {
        const string Body = """{"name": "odoo.exceptions.ValidationError", "message": "VAT PT501234560 of Fornecedor Exemplo is invalid", "arguments": []}""";
        var handler = new FakeOdooHandler((_, _) => FakeOdooHandler.Json(Body, HttpStatusCode.UnprocessableContent));

        var error = await Assert.ThrowsAsync<AccountingException>(() => Client(handler).CallAsync("res.partner", "search", [], Token));

        Assert.Equal(AccountingFailure.Rejected, error.Failure);
        Assert.Equal("odoo res.partner.search: HTTP 422 odoo.exceptions.ValidationError", error.Message);
        Assert.DoesNotContain("501234560", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("example.invalid", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(TestKey, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_rate_limit_carries_the_wait_Odoo_asked_for()
    {
        var handler = new FakeOdooHandler((_, _) =>
        {
            var response = FakeOdooHandler.Json("{}", HttpStatusCode.TooManyRequests);
            response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(20));
            return response;
        });

        var error = await Assert.ThrowsAsync<AccountingException>(() => Client(handler).CallAsync("res.partner", "search", [], Token));

        Assert.Equal(AccountingFailure.Transient, error.Failure);
        Assert.Equal(TimeSpan.FromSeconds(20), error.RetryAfter);
    }

    [Fact]
    public async Task A_network_failure_is_transient()
    {
        var handler = new FakeOdooHandler((_, _) => throw new HttpRequestException(HttpRequestError.ConnectionError, "refused"));

        var error = await Assert.ThrowsAsync<AccountingException>(() => Client(handler).CallAsync("res.partner", "search", [], Token));

        Assert.Equal(AccountingFailure.Transient, error.Failure);
    }

    [Fact]
    public async Task Without_a_key_nothing_is_sent()
    {
        var handler = Answering("[]");
        var options = Options(OdooMode.DryRun);
        options.ApiKey = null;

        var error = await Assert.ThrowsAsync<AccountingException>(() => Client(handler, options).CallAsync("res.partner", "search", [], Token));

        Assert.Equal(AccountingFailure.NotConfigured, error.Failure);
        Assert.Empty(handler.Requests);
    }

    [Theory]
    [InlineData("https://odoo.example.invalid/json/2/account.move/search", true)]
    [InlineData("https://odoo.example.invalid/json/2/account.tax/search_read", true)]
    [InlineData("https://odoo.example.invalid/json/2/account.move/create", false)]
    [InlineData("https://odoo.example.invalid/json/2/account.move/unlink", false)]
    [InlineData("https://odoo.example.invalid/json/2/ir.attachment/create", false)]
    public void Only_reads_may_be_retried(string url, bool read) =>
        Assert.Equal(read, OdooClient.IsRead(new Uri(url)));

    [Fact]
    public void Live_needs_the_whole_connection_and_https()
    {
        var validator = new OdooOptionsValidator();
        var live = Options();
        live.ApiKey = "";
        var plain = Options(OdooMode.DryRun);
        plain.Url = new Uri("http://odoo.example.invalid/");

        Assert.True(validator.Validate(null, Options()).Succeeded);
        Assert.True(validator.Validate(null, new OdooOptions()).Succeeded);
        Assert.False(validator.Validate(null, live).Succeeded);
        Assert.False(validator.Validate(null, plain).Succeeded);
    }

    [Theory]
    [InlineData("http://localhost:8069/", true)]
    [InlineData("http://127.0.0.1:8069/", true)]
    [InlineData("http://odoo.example.invalid/", false)]
    [InlineData("http://10.0.0.5:8069/", false)]
    [InlineData("ftp://localhost/", false)]
    public void Plain_http_is_allowed_only_for_a_server_on_this_machine(string url, bool valid)
    {
        var options = Options(OdooMode.DryRun);
        options.Url = new Uri(url);

        Assert.Equal(valid, new OdooOptionsValidator().Validate(null, options).Succeeded);
    }
}

public sealed class OdooAccountingTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static OdooAccounting Accounting(FakeOdooHandler handler, OdooMode mode = OdooMode.Live)
    {
        var options = OdooClientTests.Options(mode);
        return new OdooAccounting(OdooClientTests.Client(handler, options), Options.Create(options), NullLogger<OdooAccounting>.Instance);
    }

    private static string Route(HttpRequestMessage request) => request.RequestUri!.AbsolutePath["/json/2/".Length..];

    private static DraftBillRequest Request() => new(
        "0193f7a0c0de7000a000000000000001",
        42,
        "FT A/1",
        new DateOnly(2024, 6, 1),
        [new BillLine("Compra", 100.00m, [5]), new BillLine("Compra (selo)", 0.50m, [])],
        "<p>Odoo Invoice Intake: 0193f7a0c0de7000a000000000000001</p>",
        "fatura.pdf",
        "%PDF"u8.ToArray());

    [Fact]
    public async Task Purchase_taxes_are_read_with_their_rates()
    {
        var handler = new FakeOdooHandler((_, _) => FakeOdooHandler.Json("""[{"id": 5, "name": "IVA 23%", "amount": 23.0}, {"id": 8, "name": "IVA 0%", "amount": 0}]"""));

        var taxes = await Accounting(handler, OdooMode.DryRun).PurchaseTaxesAsync(Token);

        Assert.Equal([new PurchaseTax(5, "IVA 23%", 23m), new PurchaseTax(8, "IVA 0%", 0m)], taxes);
        var domain = handler.Requests[0].Body["domain"]!.ToJsonString();
        Assert.Contains("\"type_tax_use\",\"=\",\"purchase\"", domain, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_Portuguese_supplier_is_found_with_or_without_the_PT_prefix()
    {
        var handler = new FakeOdooHandler((_, _) => FakeOdooHandler.Json("""[{"id": 42, "name": "Papelaria Exemplo, Lda"}]"""));
        Assert.True(VatId.TryParse("501234560", out var vatId));

        Assert.Equal(new KnownPartner(42, "Papelaria Exemplo, Lda"), await Accounting(handler, OdooMode.DryRun).FindPartnerAsync(vatId!, Token));
        Assert.Equal("""[["vat","in",["PT501234560","501234560"]]]""", handler.Requests[0].Body["domain"]!.ToJsonString());
    }

    [Fact]
    public async Task A_draft_bill_has_one_line_per_rate_and_the_file_attached()
    {
        var handler = new FakeOdooHandler((request, _) => Route(request) switch
        {
            "account.move/create" => FakeOdooHandler.Json("[31]"),
            "ir.attachment/fields_get" => FakeOdooHandler.Json("""{"datas": {"type": "binary"}}"""),
            _ => FakeOdooHandler.Json("[77]"),
        });

        var id = await Accounting(handler).CreateDraftBillAsync(Request(), Token);

        Assert.Equal(31, id);
        Assert.Equal(["/json/2/account.move/create", "/json/2/ir.attachment/fields_get", "/json/2/ir.attachment/create"], handler.Calls);
        var bill = handler.Requests[0].Body["vals_list"]![0]!;
        Assert.Equal("in_invoice", bill["move_type"]!.GetValue<string>());
        Assert.Equal("2024-06-01", bill["invoice_date"]!.GetValue<string>());
        Assert.Equal("FT A/1", bill["ref"]!.GetValue<string>());
        Assert.Equal(
            """[[0,0,{"name":"Compra","quantity":1,"price_unit":100.00,"tax_ids":[[6,0,[5]]]}],[0,0,{"name":"Compra (selo)","quantity":1,"price_unit":0.50,"tax_ids":[[6,0,[]]]}]]""",
            bill["invoice_line_ids"]!.ToJsonString());
        var attachment = handler.Requests[2].Body["vals_list"]![0]!;
        Assert.Equal("account.move", attachment["res_model"]!.GetValue<string>());
        Assert.Equal(31, attachment["res_id"]!.GetValue<int>());
        Assert.Equal(Convert.ToBase64String("%PDF"u8), attachment["datas"]!.GetValue<string>());
    }

    [Fact]
    public async Task When_the_attachment_fails_the_new_draft_is_deleted()
    {
        var handler = new FakeOdooHandler((request, _) => Route(request) switch
        {
            "account.move/create" => FakeOdooHandler.Json("[31]"),
            "ir.attachment/fields_get" => FakeOdooHandler.Json("""{"datas": {}}"""),
            "ir.attachment/create" => FakeOdooHandler.Json("""{"name": "odoo.exceptions.UserError"}""", HttpStatusCode.UnprocessableContent),
            _ => FakeOdooHandler.Json("true"),
        });

        var error = await Assert.ThrowsAsync<AccountingException>(() => Accounting(handler).CreateDraftBillAsync(Request(), Token));

        Assert.Equal(AccountingFailure.Rejected, error.Failure);
        Assert.Equal("/json/2/account.move/unlink", handler.Calls.Last());
        Assert.Equal("[31]", handler.Requests[^1].Body["ids"]!.ToJsonString());
    }

    [Fact]
    public async Task An_earlier_bill_is_found_by_its_marker_with_its_attachment_count()
    {
        var handler = new FakeOdooHandler((request, _) => FakeOdooHandler.Json(Route(request) == "account.move/search" ? "[31]" : "0"));

        var bill = await Accounting(handler, OdooMode.DryRun).FindBillAsync("abc", Token);

        Assert.Equal(new ExistingBill(31, HasAttachment: false), bill);
        Assert.Contains("\"narration\",\"ilike\",\"Odoo Invoice Intake: abc\"", handler.Requests[0].Body["domain"]!.ToJsonString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_new_supplier_gets_the_app_tag_and_its_VAT_id_with_the_country()
    {
        var handler = new FakeOdooHandler((request, _) => Route(request) switch
        {
            "res.partner.category/search" => FakeOdooHandler.Json("[]"),
            "res.partner.category/create" => FakeOdooHandler.Json("[3]"),
            _ => FakeOdooHandler.Json("[901]"),
        });
        Assert.True(VatId.TryParse("501234560", out var vatId));

        var id = await Accounting(handler).CreatePartnerAsync(vatId!, "Fornecedor Exemplo", Token);

        Assert.Equal(901, id);
        var partner = handler.Requests[^1].Body["vals_list"]![0]!;
        Assert.Equal("PT501234560", partner["vat"]!.GetValue<string>());
        Assert.Equal("[[4,3]]", partner["category_id"]!.ToJsonString());
        Assert.Equal("Created by Odoo Invoice Intake", handler.Requests[1].Body["vals_list"]![0]!["name"]!.GetValue<string>());
    }
}
