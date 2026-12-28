using System.ComponentModel.DataAnnotations;
using Microsoft.Extensions.Options;

namespace OdooInvoiceIntake.Functions.Accounting;

public enum OdooMode
{
    /// <summary>Reads from Odoo; every write is refused before it is sent.</summary>
    DryRun,

    /// <summary>Creates draft vendor bills, their attachment and new suppliers.</summary>
    Live,
}

/// <summary>The Odoo connection (JSON-2 API, Odoo 19 or later). The API key belongs in secrets, never in files.</summary>
public sealed class OdooOptions
{
    public const string Section = "Odoo";

    public OdooMode Mode { get; set; } = OdooMode.DryRun;

    public Uri? Url { get; set; }

    public string? Database { get; set; }

    public string? ApiKey { get; set; }

    [Range(5, 300)]
    public int TimeoutSeconds { get; set; } = 60;

    /// <summary>Tag put on suppliers created by Odoo Invoice Intake.</summary>
    [Required]
    public string PartnerTag { get; set; } = "Created by Odoo Invoice Intake";

    /// <summary>True when the URL, database and key are all set.</summary>
    public bool IsConfigured => Url is not null && !string.IsNullOrWhiteSpace(Database) && !string.IsNullOrWhiteSpace(ApiKey);
}

/// <summary>Odoo is reached over HTTPS only; Live needs the whole connection.</summary>
public sealed class OdooOptionsValidator : IValidateOptions<OdooOptions>
{
    public ValidateOptionsResult Validate(string? name, OdooOptions options)
    {
        var builder = new ValidateOptionsResultBuilder();
        builder.AddResult(new OdooAnnotationsValidator().Validate(name, options));
        if (options.Url is { } url && !(url.IsAbsoluteUri && (url.Scheme == Uri.UriSchemeHttps || (url.Scheme == Uri.UriSchemeHttp && url.IsLoopback))))
        {
            builder.AddError("Odoo:Url must be an absolute https URL (plain http only for a server on this machine).");
        }

        if (options.Mode == OdooMode.Live && !options.IsConfigured)
        {
            builder.AddError("Odoo:Mode Live needs Odoo:Url, Odoo:Database and Odoo:ApiKey.");
        }

        return builder.Build();
    }
}

[OptionsValidator]
internal sealed partial class OdooAnnotationsValidator : IValidateOptions<OdooOptions>;
