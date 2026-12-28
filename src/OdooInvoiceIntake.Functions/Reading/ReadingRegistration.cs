using System.ClientModel;
using System.ClientModel.Primitives;
using Azure.AI.DocumentIntelligence;
using Azure.Core;
using Azure.Identity;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OdooInvoiceIntake.Core.Extraction;
using OdooInvoiceIntake.Core.Reading;
using OpenAI;

namespace OdooInvoiceIntake.Functions.Reading;

public static class ReadingRegistration
{
    /// <summary>
    /// Registers the QR scanner, the readers and the cascade. A reader without its settings is not
    /// registered, and the cascade treats it as turned off.
    /// </summary>
    public static IServiceCollection AddReading(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<ReadingOptions>().Bind(configuration.GetSection(ReadingOptions.Section)).ValidateOnStart();
        services.AddOptions<GeminiOptions>().Bind(configuration.GetSection(GeminiOptions.Section)).ValidateOnStart();
        services.AddOptions<GroqOptions>().Bind(configuration.GetSection(GroqOptions.Section)).ValidateOnStart();
        services.AddOptions<DocumentIntelligenceOptions>().Bind(configuration.GetSection(DocumentIntelligenceOptions.Section)).ValidateOnStart();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<ReadingOptions>, ReadingOptionsValidator>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<GeminiOptions>, GeminiOptionsValidator>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<GroqOptions>, GroqOptionsValidator>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<DocumentIntelligenceOptions>, DocumentIntelligenceOptionsValidator>());

        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<TokenCredential>(_ => new DefaultAzureCredential());
        services.AddSingleton<ServiceGate>();
        services.AddSingleton<IQrScanner, QrScanner>();
        services.AddSingleton<DocumentPreparer>();
        services.AddSingleton<IDocumentPreparer>(provider => provider.GetRequiredService<DocumentPreparer>());

        var gemini = configuration.GetSection(GeminiOptions.Section).Get<GeminiOptions>() ?? new GeminiOptions();
        if (gemini.Enabled)
        {
            services.AddSingleton<IInvoiceReader>(provider =>
            {
                var options = provider.GetRequiredService<IOptions<GeminiOptions>>().Value;
                var client = new Google.GenAI.Client(
                    apiKey: options.ApiKey,
                    httpOptions: new Google.GenAI.Types.HttpOptions
                    {
                        Timeout = options.TimeoutSeconds * 1000,
                        RetryOptions = new Google.GenAI.Types.HttpRetryOptions { Attempts = 1 },
                    });
                return new ChatInvoiceReader(
                    client.AsIChatClient(options.Model),
                    new ChatReaderSettings { Source = ExtractionSource.Gemini, Classify = AiServiceErrors.Gemini },
                    provider.GetRequiredService<ILogger<ChatInvoiceReader>>());
            });
        }

        if (!string.IsNullOrWhiteSpace(configuration[$"{GroqOptions.Section}:ApiKey"]))
        {
            services.AddSingleton<IInvoiceReader>(provider =>
            {
                var options = provider.GetRequiredService<IOptions<GroqOptions>>().Value;
                var client = new OpenAIClient(
                    new ApiKeyCredential(options.ApiKey!),
                    new OpenAIClientOptions
                    {
                        Endpoint = options.Endpoint,
                        RetryPolicy = new ClientRetryPolicy(maxRetries: 0),
                        NetworkTimeout = TimeSpan.FromSeconds(options.TimeoutSeconds),
                    });
                return new ChatInvoiceReader(
                    client.GetChatClient(options.Model).AsIChatClient(),
                    new ChatReaderSettings
                    {
                        Source = ExtractionSource.Groq,
                        ImagesOnly = true,
                        StrictSchema = true,
                        MaxOutputTokens = options.MaxOutputTokens,
                        Classify = AiServiceErrors.OpenAiCompatible,
                    },
                    provider.GetRequiredService<ILogger<ChatInvoiceReader>>());
            });
        }

        if (!string.IsNullOrWhiteSpace(configuration[$"{DocumentIntelligenceOptions.Section}:Endpoint"]))
        {
            services.AddSingleton(provider =>
            {
                var clientOptions = new DocumentIntelligenceClientOptions();
                clientOptions.Retry.MaxRetries = 0;
                return new DocumentIntelligenceClient(
                    provider.GetRequiredService<IOptions<DocumentIntelligenceOptions>>().Value.Endpoint,
                    provider.GetRequiredService<TokenCredential>(),
                    clientOptions);
            });
            services.AddSingleton<IInvoiceReader, DocumentIntelligenceReader>();
        }

        services.AddSingleton(provider =>
        {
            var reading = provider.GetRequiredService<IOptions<ReadingOptions>>().Value;
            return new ReadingCascade(
                provider.GetRequiredService<IQrScanner>(),
                provider.GetServices<IInvoiceReader>(),
                provider.GetRequiredService<ServiceGate>(),
                provider.GetRequiredService<TimeProvider>(),
                new CascadeSettings { ConfidenceThreshold = reading.ConfidenceThreshold });
        });

        return services;
    }
}
