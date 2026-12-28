using System.ComponentModel.DataAnnotations;
using Microsoft.Extensions.Options;

namespace OdooInvoiceIntake.Functions.Storage;

/// <summary>Names of the queues; the poison queue is the one the Functions runtime fills.</summary>
public static class QueueNames
{
    public const string Invoices = "invoice-intake-invoices";
    public const string Poison = Invoices + "-poison";
}

/// <summary>
/// Cosmos DB, reached with the app's identity. <see cref="Key"/> is only for the local emulator,
/// and is refused for any other endpoint.
/// </summary>
public sealed class CosmosOptions
{
    public const string Section = "Cosmos";

    [Required]
    public Uri? Endpoint { get; set; }

    [Required]
    public string? Database { get; set; }

    /// <summary>The one container for invoices, folders and duplicate keys, partitioned by kind.</summary>
    [Required]
    public string Container { get; set; } = "invoice-intake";

    public string? Key { get; set; }

    /// <summary>Creates the database and the container when missing. For the emulator only: in Azure they are created at deploy.</summary>
    public bool CreateIfMissing { get; set; }

    public bool IsLocal => Endpoint is { IsLoopback: true };
}

public sealed class CosmosOptionsValidator : IValidateOptions<CosmosOptions>
{
    public ValidateOptionsResult Validate(string? name, CosmosOptions options)
    {
        var builder = new ValidateOptionsResultBuilder();
        builder.AddResult(new CosmosAnnotationsValidator().Validate(name, options));
        if (!string.IsNullOrEmpty(options.Key) && !options.IsLocal)
        {
            builder.AddError("Cosmos:Key is only accepted for the local emulator; Azure uses the app's identity.");
        }

        if (options.CreateIfMissing && !options.IsLocal)
        {
            builder.AddError("Cosmos:CreateIfMissing is only accepted for the local emulator.");
        }

        return builder.Build();
    }
}

[OptionsValidator]
internal sealed partial class CosmosAnnotationsValidator : IValidateOptions<CosmosOptions>;

public sealed class BlobOptions
{
    public const string Section = "Blob";

    [Required]
    public string Container { get; set; } = "invoice-intake-originals";
}

[OptionsValidator]
public sealed partial class BlobOptionsValidator : IValidateOptions<BlobOptions>;
