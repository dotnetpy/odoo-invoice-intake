using System.ClientModel;
using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using OdooInvoiceIntake.Core.Extraction;
using OdooInvoiceIntake.Core.Reading;

namespace OdooInvoiceIntake.Functions.Reading;

/// <summary>How one AI service is used.</summary>
public sealed record ChatReaderSettings
{
    public required ExtractionSource Source { get; init; }

    /// <summary>Groq does not read PDFs.</summary>
    public bool ImagesOnly { get; init; }

    /// <summary>Ask for strict structured output (OpenAI-compatible services).</summary>
    public bool StrictSchema { get; init; }

    public int? MaxOutputTokens { get; init; }

    /// <summary>Turns a service-specific exception into a failure; null for exceptions it does not know.</summary>
    public required Func<Exception, ReadOutcome?> Classify { get; init; }
}

/// <summary>
/// One reader for every AI service, over <see cref="IChatClient"/>: Gemini and Groq differ only in
/// their settings. The model gets the pending fields and answers with the shared JSON Schema.
/// </summary>
public sealed partial class ChatInvoiceReader(IChatClient client, ChatReaderSettings settings, ILogger<ChatInvoiceReader> logger) : IInvoiceReader
{
    public ExtractionSource Source => settings.Source;

    public async Task<ReadOutcome> ReadAsync(InvoiceDocument document, ReadRequest request, CancellationToken cancellationToken)
    {
        if (settings.ImagesOnly && !document.ReadingMediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
        {
            return ReadOutcome.Failed(ReadFailure.Rejected, "reads only images");
        }

        ChatMessage message = new(ChatRole.User, [new TextContent(AiInvoiceRequest.Prompt(request)), new DataContent(document.ForReading, document.ReadingMediaType)]);
        var options = new ChatOptions
        {
            Temperature = 0,
            MaxOutputTokens = settings.MaxOutputTokens,
            ResponseFormat = ChatResponseFormat.ForJsonSchema(AiInvoiceRequest.Schema, "invoice"),
        };
        if (settings.StrictSchema)
        {
            options.AdditionalProperties = new() { ["strict"] = true };
        }

        ReadOutcome outcome;
        try
        {
            var response = await client.GetResponseAsync([message], options, cancellationToken).ConfigureAwait(false);
            outcome = AiInvoiceRequest.ParseAnswer(response.Text) is { } answer
                ? ReadOutcome.Read(AiInvoiceRequest.ToInvoiceData(answer, request.Pending, Source))
                : ReadOutcome.Failed(ReadFailure.Rejected, "invalid structure");
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested
            && (settings.Classify(exception) ?? AiServiceErrors.Common(exception)) is { } failure)
        {
            outcome = failure;
        }

        if (!outcome.IsRead)
        {
            LogFailed(logger, Source, outcome.Failure, outcome.Detail);
        }

        return outcome;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Source} gave no reading: {Failure} ({Detail})")]
    private static partial void LogFailed(ILogger logger, ExtractionSource source, ReadFailure? failure, string detail);
}

/// <summary>Turns AI service errors into failures. Details hold status codes only, never content or keys.</summary>
public static partial class AiServiceErrors
{
    /// <summary>A per-minute wait longer than this is the daily limit.</summary>
    public static readonly TimeSpan LongestRateLimitWait = TimeSpan.FromSeconds(60);

    /// <summary>Gemini. A 429 for a daily quota names it ("PerDay") in the error.</summary>
    public static ReadOutcome? Gemini(Exception exception)
    {
        if (exception is not Google.GenAI.ApiException api)
        {
            return null;
        }

        var retryAfter = RetryDelay().Match(api.Message) is { Success: true } match
            && double.TryParse(match.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds)
                ? TimeSpan.FromSeconds(seconds)
                : (TimeSpan?)null;
        return api.StatusCode switch
        {
            429 when api.Message.Contains("PerDay", StringComparison.Ordinal) => ReadOutcome.Failed(ReadFailure.QuotaExhausted, "HTTP 429 daily", retryAfter),
            429 => ReadOutcome.Failed(ReadFailure.RateLimited, "HTTP 429", retryAfter),
            0 or 408 or >= 500 => ReadOutcome.Failed(ReadFailure.Unavailable, $"HTTP {api.StatusCode}"),
            _ => ReadOutcome.Failed(ReadFailure.Rejected, $"HTTP {api.StatusCode}"),
        };
    }

    /// <summary>OpenAI-compatible services (Groq). A 429 asking to wait more than a minute is the daily limit.</summary>
    public static ReadOutcome? OpenAiCompatible(Exception exception)
    {
        if (exception is not ClientResultException result)
        {
            return null;
        }

        TimeSpan? retryAfter = null;
        if (result.GetRawResponse()?.Headers.TryGetValue("retry-after", out var value) == true
            && double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds))
        {
            retryAfter = TimeSpan.FromSeconds(seconds);
        }

        return result.Status switch
        {
            429 when retryAfter > LongestRateLimitWait => ReadOutcome.Failed(ReadFailure.QuotaExhausted, "HTTP 429 daily", retryAfter),
            429 => ReadOutcome.Failed(ReadFailure.RateLimited, "HTTP 429", retryAfter),
            0 or 408 or >= 500 => ReadOutcome.Failed(ReadFailure.Unavailable, $"HTTP {result.Status}"),
            _ => ReadOutcome.Failed(ReadFailure.Rejected, $"HTTP {result.Status}"),
        };
    }

    /// <summary>Network failures and timeouts, from any service.</summary>
    public static ReadOutcome? Common(Exception exception) => exception switch
    {
        HttpRequestException { StatusCode: null } => ReadOutcome.Failed(ReadFailure.Unavailable, "network"),
        HttpRequestException { StatusCode: { } status } when (int)status >= 500 => ReadOutcome.Failed(ReadFailure.Unavailable, $"HTTP {(int)status}"),
        TaskCanceledException or TimeoutException => ReadOutcome.Failed(ReadFailure.Unavailable, "timeout"),
        _ => null,
    };

    [GeneratedRegex(@"""retryDelay""\s*:\s*""(\d+(?:\.\d+)?)s""")]
    private static partial Regex RetryDelay();
}
