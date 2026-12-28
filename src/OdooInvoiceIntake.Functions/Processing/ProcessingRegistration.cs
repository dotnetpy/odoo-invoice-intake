using System.Net;
using Azure.Core;
using Azure.Identity;
using Azure.Storage.Blobs;
using Azure.Storage.Queues;
using Microsoft.Azure.Cosmos;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Http.Resilience;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OdooInvoiceIntake.Core.Library;
using OdooInvoiceIntake.Core.Processing;
using OdooInvoiceIntake.Core.Reading;
using OdooInvoiceIntake.Core.Validation;
using OdooInvoiceIntake.Functions.Accounting;
using OdooInvoiceIntake.Functions.Storage;
using Polly;

namespace OdooInvoiceIntake.Functions.Processing;

public static class ProcessingRegistration
{
    /// <summary>The storage setting the Functions runtime also uses for its queues.</summary>
    public const string StorageSetting = "AzureWebJobsStorage";

    /// <summary>
    /// Registers Odoo, the stores, the queue, the intake and the processor. Azure services are
    /// reached with the app's identity; keys and connection strings are accepted only for the local
    /// emulators.
    /// </summary>
    public static IServiceCollection AddProcessing(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<OdooOptions>().Bind(configuration.GetSection(OdooOptions.Section)).ValidateOnStart();
        services.AddOptions<ProcessingOptions>().Bind(configuration.GetSection(ProcessingOptions.Section)).ValidateOnStart();
        services.AddOptions<QuotaOptions>().Bind(configuration.GetSection(QuotaOptions.Section)).ValidateOnStart();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<QuotaOptions>, QuotaOptionsValidator>());
        services.AddOptions<TaxOptions>().Bind(configuration.GetSection(TaxOptions.Section)).ValidateOnStart();
        services.AddOptions<CosmosOptions>().Bind(configuration.GetSection(CosmosOptions.Section)).ValidateOnStart();
        services.AddOptions<BlobOptions>().Bind(configuration.GetSection(BlobOptions.Section)).ValidateOnStart();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<OdooOptions>, OdooOptionsValidator>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<ProcessingOptions>, ProcessingOptionsValidator>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<TaxOptions>, TaxOptionsValidator>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<CosmosOptions>, CosmosOptionsValidator>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<BlobOptions>, BlobOptionsValidator>());

        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<TokenCredential>(_ => new DefaultAzureCredential());

        // Reads are retried twice on a transient failure; writes never are: the processor's lookup
        // by invoice id decides whether a write that may have happened needs doing again.
        services.AddHttpClient(OdooClient.HttpClientName, (provider, http) =>
                http.Timeout = TimeSpan.FromSeconds(provider.GetRequiredService<IOptions<OdooOptions>>().Value.TimeoutSeconds))
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AutomaticDecompression = DecompressionMethods.All })
            .AddResilienceHandler("odoo-reads", pipeline => pipeline.AddRetry(new HttpRetryStrategyOptions
            {
                MaxRetryAttempts = 2,
                Delay = TimeSpan.FromSeconds(1),
                BackoffType = DelayBackoffType.Exponential,
                UseJitter = true,
                ShouldRetryAfterHeader = false,
                ShouldHandle = args => ValueTask.FromResult(
                    OdooClient.IsRead(args.Context.GetRequestMessage()?.RequestUri)
                    && args.Outcome.Result?.StatusCode != HttpStatusCode.TooManyRequests
                    && HttpClientResiliencePredicates.IsTransient(args.Outcome)),
            }));
        services.AddSingleton<OdooClient>();
        services.AddSingleton<IAccounting, OdooAccounting>();

        services.AddSingleton(provider =>
        {
            var options = provider.GetRequiredService<IOptions<CosmosOptions>>().Value;
            var clientOptions = new CosmosClientOptions
            {
                UseSystemTextJsonSerializerWithOptions = StorageJsonContext.Default.Options,
                ApplicationName = "OdooInvoiceIntake",
            };
            if (options.IsLocal)
            {
                // The emulator answers on one local endpoint, over the gateway.
                clientOptions.ConnectionMode = ConnectionMode.Gateway;
                clientOptions.LimitToEndpoint = true;
            }

            return string.IsNullOrEmpty(options.Key)
                ? new CosmosClient(options.Endpoint!.AbsoluteUri, provider.GetRequiredService<TokenCredential>(), clientOptions)
                : new CosmosClient(options.Endpoint!.AbsoluteUri, options.Key, clientOptions);
        });
        services.AddSingleton<CosmosContainer>();
        services.AddSingleton<IInvoiceStore, CosmosInvoiceStore>();
        services.AddSingleton<IDuplicateRegistry, CosmosDuplicateRegistry>();
        services.AddSingleton<ILibraryStore, CosmosLibraryStore>();

        services.AddSingleton<IFileStore>(provider =>
        {
            var container = provider.GetRequiredService<IOptions<BlobOptions>>().Value.Container;
            var blobs = StorageClients.Blobs(configuration, provider.GetRequiredService<TokenCredential>());
            return new BlobFileStore(blobs.GetBlobContainerClient(container));
        });
        services.AddSingleton<IProcessingScheduler>(provider =>
        {
            var queues = StorageClients.Queues(configuration, provider.GetRequiredService<TokenCredential>());
            return new QueueScheduler(queues.GetQueueClient(QueueNames.Invoices));
        });

        services.AddSingleton(provider => new InvoiceIntake(
            provider.GetRequiredService<IInvoiceStore>(),
            provider.GetRequiredService<ILibraryStore>(),
            provider.GetRequiredService<IDuplicateRegistry>(),
            provider.GetRequiredService<IFileStore>(),
            provider.GetRequiredService<IProcessingScheduler>(),
            provider.GetRequiredService<TimeProvider>(),
            provider.GetRequiredService<ILogger<InvoiceIntake>>())
        {
            MaxBytes = provider.GetRequiredService<IOptions<ProcessingOptions>>().Value.MaxUploadMegabytes * 1024L * 1024L,
        });

        services.AddSingleton<LibraryService>();
        services.TryAddSingleton(new ValidationSettings());
        services.AddSingleton<ReviewService>();
        services.AddSingleton(provider => new DashboardService(
            provider.GetRequiredService<ILibraryStore>(),
            provider.GetRequiredService<TimeProvider>(),
            provider.GetRequiredService<IOptions<QuotaOptions>>().Value.ToSettings()));

        services.AddSingleton(provider =>
        {
            var processing = provider.GetRequiredService<IOptions<ProcessingOptions>>().Value;
            var taxes = provider.GetRequiredService<IOptions<TaxOptions>>().Value;
            var odoo = provider.GetRequiredService<IOptions<OdooOptions>>().Value;
            var settings = new ProcessingSettings
            {
                MaxTransientFailures = processing.MaxTransientFailures,
                MaxWait = TimeSpan.FromHours(processing.MaxWaitHours),
                TransientWait = TimeSpan.FromMinutes(processing.TransientWaitMinutes),
                DefaultSupply = taxes.IntraEuDefaultSupply,
                Live = odoo.Mode == OdooMode.Live,
                Taxes = taxes.ToTaxMap(),
                Validation = provider.GetRequiredService<ValidationSettings>(),
            };
            return new InvoiceProcessor(
                provider.GetRequiredService<IInvoiceStore>(),
                provider.GetRequiredService<IDuplicateRegistry>(),
                provider.GetRequiredService<IFileStore>(),
                provider.GetRequiredService<IProcessingScheduler>(),
                provider.GetRequiredService<IAccounting>(),
                provider.GetRequiredService<ReadingCascade>(),
                provider.GetRequiredService<IDocumentPreparer>(),
                provider.GetRequiredService<TimeProvider>(),
                settings,
                provider.GetRequiredService<ILogger<InvoiceProcessor>>());
        });

        return services;
    }
}

/// <summary>
/// Blob and queue clients from the same setting the Functions runtime uses: the account name (or
/// service URIs) with the app's identity in Azure, or the local emulator's connection string.
/// </summary>
internal static class StorageClients
{
    public static BlobServiceClient Blobs(IConfiguration configuration, TokenCredential credential) =>
        LocalConnection(configuration) is { } connection
            ? new BlobServiceClient(connection)
            : new BlobServiceClient(ServiceUri(configuration, "blob"), credential);

    public static QueueServiceClient Queues(IConfiguration configuration, TokenCredential credential)
    {
        var options = new QueueClientOptions { MessageEncoding = QueueMessageEncoding.Base64 };
        return LocalConnection(configuration) is { } connection
            ? new QueueServiceClient(connection, options)
            : new QueueServiceClient(ServiceUri(configuration, "queue"), credential, options);
    }

    private static string? LocalConnection(IConfiguration configuration)
    {
        var connection = configuration[ProcessingRegistration.StorageSetting];
        if (string.IsNullOrWhiteSpace(connection))
        {
            return null;
        }

        var local = connection.Contains("UseDevelopmentStorage=true", StringComparison.OrdinalIgnoreCase)
            || connection.Contains("127.0.0.1", StringComparison.Ordinal)
            || connection.Contains("localhost", StringComparison.OrdinalIgnoreCase);
        return local
            ? connection
            : throw new InvalidOperationException($"{ProcessingRegistration.StorageSetting} as a connection string is only accepted for the local emulator; set {ProcessingRegistration.StorageSetting}__accountName instead.");
    }

    private static Uri ServiceUri(IConfiguration configuration, string service)
    {
        var section = configuration.GetSection(ProcessingRegistration.StorageSetting);
        if (section[$"{service}ServiceUri"] is { Length: > 0 } uri)
        {
            return new Uri(uri);
        }

        var account = section["accountName"];
        return string.IsNullOrWhiteSpace(account)
            ? throw new InvalidOperationException($"Set {ProcessingRegistration.StorageSetting}__accountName for the blob and queue services.")
            : new Uri($"https://{account}.{service}.core.windows.net");
    }
}
