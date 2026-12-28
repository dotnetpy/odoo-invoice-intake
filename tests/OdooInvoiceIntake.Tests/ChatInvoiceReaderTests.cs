using System.ClientModel;
using System.ClientModel.Primitives;
using System.Collections.Immutable;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using OdooInvoiceIntake.Core.Extraction;
using OdooInvoiceIntake.Core.Reading;
using OdooInvoiceIntake.Functions.Reading;
using OdooInvoiceIntake.Tests.Support;

namespace OdooInvoiceIntake.Tests;

public sealed class ChatInvoiceReaderTests
{
    private const string ValidAnswer = """
        {"supplier_nif":"501234560","supplier_name":"Fornecedor Exemplo","buyer_nif":null,"document_number":"FT A/1",
         "issue_date":"2024-06-01","total":"123.00","total_vat":"23.00","vat_lines":[{"base":"100.00","vat":"23.00","rate":"23"}],
         "currency":"EUR","supply_type":null}
        """;

    private static readonly ReadRequest Request = new(InvoiceData.Empty, [.. Enum.GetValues<InvoiceField>()]);

    private static ChatInvoiceReader Reader(FakeChatClient client, ExtractionSource source = ExtractionSource.Gemini, bool imagesOnly = false, bool strict = false) =>
        new(client, new ChatReaderSettings
        {
            Source = source,
            ImagesOnly = imagesOnly,
            StrictSchema = strict,
            MaxOutputTokens = strict ? 1024 : null,
            Classify = source == ExtractionSource.Gemini ? AiServiceErrors.Gemini : AiServiceErrors.OpenAiCompatible,
        }, NullLogger<ChatInvoiceReader>.Instance);

    private static Task<ReadOutcome> Read(ChatInvoiceReader reader, InvoiceDocument? document = null) =>
        reader.ReadAsync(document ?? Readings.Photo, Request, TestContext.Current.CancellationToken);

    [Fact]
    public async Task Sends_the_document_with_the_prompt_and_the_json_schema()
    {
        var client = new FakeChatClient(_ => ValidAnswer);

        var outcome = await Read(Reader(client), Readings.Pdf);

        Assert.True(outcome.IsRead);
        Assert.Equal(123.00m, outcome.Data.Total?.Value);
        Assert.Equal(ExtractionSource.Gemini, outcome.Data.Total?.Source);
        var message = Assert.Single(client.Messages);
        Assert.Contains(message.Contents, c => c is TextContent text && text.Text.Contains("Fill ONLY", StringComparison.Ordinal));
        Assert.Contains(message.Contents, c => c is DataContent { MediaType: InvoiceDocument.PdfMediaType });
        Assert.IsType<ChatResponseFormatJson>(client.Options?.ResponseFormat);
        Assert.Equal(0f, client.Options?.Temperature);
        Assert.Null(client.Options?.AdditionalProperties);
    }

    [Fact]
    public async Task Openai_compatible_services_ask_for_a_strict_schema()
    {
        var client = new FakeChatClient(_ => ValidAnswer);

        await Read(Reader(client, ExtractionSource.Groq, imagesOnly: true, strict: true));

        Assert.Equal(true, client.Options?.AdditionalProperties?["strict"]);
        Assert.Equal(1024, client.Options?.MaxOutputTokens);
    }

    [Fact]
    public async Task A_reader_of_images_refuses_a_pdf_without_calling_the_service()
    {
        var client = new FakeChatClient(_ => ValidAnswer);

        var outcome = await Read(Reader(client, ExtractionSource.Groq, imagesOnly: true), Readings.Pdf);

        Assert.Equal(ReadFailure.Rejected, outcome.Failure);
        Assert.Empty(client.Messages);
    }

    [Fact]
    public async Task An_answer_that_is_not_the_schema_is_rejected() =>
        Assert.Equal(ReadFailure.Rejected, (await Read(Reader(new FakeChatClient(_ => "Sorry, I cannot read this.")))).Failure);

    public static TheoryData<Exception, ReadFailure, double?> GeminiErrors => new()
    {
        { new Google.GenAI.ClientError("""{"error":{"code":429,"details":[{"quotaId":"GenerateRequestsPerDayPerProjectPerModel-FreeTier"},{"retryDelay":"3600s"}]}}""", 429, "RESOURCE_EXHAUSTED", null!), ReadFailure.QuotaExhausted, 3600 },
        { new Google.GenAI.ClientError("""{"error":{"code":429,"details":[{"quotaId":"GenerateRequestsPerMinutePerProjectPerModel-FreeTier"},{"retryDelay":"17s"}]}}""", 429, "RESOURCE_EXHAUSTED", null!), ReadFailure.RateLimited, 17 },
        { new Google.GenAI.ServerError("overloaded", 503, "UNAVAILABLE", null!), ReadFailure.Unavailable, null },
        { new Google.GenAI.ClientError("bad request", 400, "INVALID_ARGUMENT", null!), ReadFailure.Rejected, null },
        { new HttpRequestException("network down"), ReadFailure.Unavailable, null },
        { new TaskCanceledException("timeout"), ReadFailure.Unavailable, null },
    };

    [Theory]
    [MemberData(nameof(GeminiErrors))]
    public async Task Gemini_errors_become_failures(Exception error, ReadFailure failure, double? retryAfterSeconds)
    {
        var outcome = await Read(Reader(new FakeChatClient(_ => throw error)));

        Assert.Equal(failure, outcome.Failure);
        Assert.Equal(retryAfterSeconds, outcome.RetryAfter?.TotalSeconds);
        Assert.DoesNotContain("quotaId", outcome.Detail, StringComparison.Ordinal);
    }

    public static TheoryData<int, string?, ReadFailure> GroqErrors => new()
    {
        { 429, "2", ReadFailure.RateLimited },
        { 429, null, ReadFailure.RateLimited },
        { 429, "7200", ReadFailure.QuotaExhausted },
        { 503, null, ReadFailure.Unavailable },
        { 400, null, ReadFailure.Rejected },
    };

    [Theory]
    [MemberData(nameof(GroqErrors))]
    public async Task Openai_compatible_errors_become_failures(int status, string? retryAfter, ReadFailure failure)
    {
        var error = new ClientResultException(new FakeResponse(status, retryAfter));

        var outcome = await Read(Reader(new FakeChatClient(_ => throw error), ExtractionSource.Groq));

        Assert.Equal(failure, outcome.Failure);
        if (retryAfter is not null)
        {
            Assert.Equal(double.Parse(retryAfter, System.Globalization.CultureInfo.InvariantCulture), outcome.RetryAfter?.TotalSeconds);
        }
    }

    [Fact]
    public async Task An_unknown_exception_is_a_bug_and_is_not_hidden() =>
        await Assert.ThrowsAsync<InvalidOperationException>(() => Read(Reader(new FakeChatClient(_ => throw new InvalidOperationException()))));

    [Fact]
    public async Task Cancellation_is_not_turned_into_a_failure()
    {
        using var cancel = new CancellationTokenSource();
        await cancel.CancelAsync();
        var reader = Reader(new FakeChatClient(_ => throw new TaskCanceledException()));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reader.ReadAsync(Readings.Photo, Request, cancel.Token));
    }

    private sealed class FakeChatClient(Func<IList<ChatMessage>, string> answer) : IChatClient
    {
        public List<ChatMessage> Messages { get; } = [];

        public ChatOptions? Options { get; private set; }

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            var list = messages.ToList();
            Messages.AddRange(list);
            Options = options;
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, answer(list))));
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    private sealed class FakeResponse(int status, string? retryAfter) : PipelineResponse
    {
        private readonly FakeHeaders _headers = new(retryAfter);

        public override int Status => status;

        public override string ReasonPhrase => "test";

        public override Stream? ContentStream { get; set; }

        public override BinaryData Content => BinaryData.FromString("{}");

        protected override PipelineResponseHeaders HeadersCore => _headers;

        public override BinaryData BufferContent(CancellationToken cancellationToken = default) => Content;

        public override ValueTask<BinaryData> BufferContentAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult(Content);

        public override void Dispose()
        {
        }
    }

    private sealed class FakeHeaders(string? retryAfter) : PipelineResponseHeaders
    {
        private ImmutableDictionary<string, string> Values => retryAfter is null
            ? ImmutableDictionary<string, string>.Empty
            : ImmutableDictionary<string, string>.Empty.Add("retry-after", retryAfter);

        public override bool TryGetValue(string name, out string? value) => Values.TryGetValue(name, out value);

        public override bool TryGetValues(string name, out IEnumerable<string>? values)
        {
            values = Values.TryGetValue(name, out var value) ? [value] : null;
            return values is not null;
        }

        public override IEnumerator<KeyValuePair<string, string>> GetEnumerator() => Values.GetEnumerator();
    }
}
