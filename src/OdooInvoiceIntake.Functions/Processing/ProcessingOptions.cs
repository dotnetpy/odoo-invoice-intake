using System.Collections.Immutable;
using System.ComponentModel.DataAnnotations;
using Microsoft.Extensions.Options;
using OdooInvoiceIntake.Core.Extraction;
using OdooInvoiceIntake.Core.Library;
using OdooInvoiceIntake.Core.Tax;

namespace OdooInvoiceIntake.Functions.Processing;

public sealed class ProcessingOptions
{
    public const string Section = "Processing";

    [Range(1, 10)]
    public int MaxTransientFailures { get; set; } = 3;

    [Range(1, 168)]
    public int MaxWaitHours { get; set; } = 24;

    [Range(1, 60)]
    public int TransientWaitMinutes { get; set; } = 2;

    [Range(1, 20)]
    public int MaxUploadMegabytes { get; set; } = 20;
}

/// <summary>A free-tier limit of a reading service, as its console shows it. Empty: not shown.</summary>
public sealed class QuotaLimitOptions
{
    [Range(1, 10_000_000)]
    public int? PerDay { get; set; }

    [Range(1, 10_000_000)]
    public int? PerMonth { get; set; }
}

/// <summary>
/// The free-tier limits the dashboard compares the calls with. Nothing is assumed: the limits differ
/// by plan and model and are read from each service's console.
/// </summary>
public sealed class QuotaOptions
{
    public const string Section = "Quotas";

    [ValidateObjectMembers]
    public QuotaLimitOptions? Gemini { get; set; }

    [ValidateObjectMembers]
    public QuotaLimitOptions? Groq { get; set; }

    [ValidateObjectMembers]
    public QuotaLimitOptions? DocumentIntelligence { get; set; }

    public QuotaSettings ToSettings()
    {
        var limits = ImmutableDictionary.CreateBuilder<ExtractionSource, QuotaLimit>();
        void Add(ExtractionSource source, QuotaLimitOptions? options)
        {
            if (options is { PerDay: not null } or { PerMonth: not null })
            {
                limits[source] = new QuotaLimit(options.PerDay, options.PerMonth);
            }
        }

        Add(ExtractionSource.Gemini, Gemini);
        Add(ExtractionSource.Groq, Groq);
        Add(ExtractionSource.DocumentIntelligence, DocumentIntelligence);
        return new QuotaSettings { Limits = limits.ToImmutable() };
    }
}

/// <summary>
/// The Odoo purchase taxes to use. <see cref="PurchaseTaxMap"/> maps domestic rates to tax ids,
/// such as <c>23:5,13:6,6:7,0:8</c>. With nothing set, only rates held by a single Odoo tax are used.
/// </summary>
public sealed class TaxOptions
{
    public const string Section = "Taxes";

    public string? PurchaseTaxMap { get; set; }

    public int? IntraEuGoodsTaxId { get; set; }

    public int? IntraEuServicesTaxId { get; set; }

    public int? NonEuTaxId { get; set; }

    /// <summary>Used for intra-EU invoices that do not say whether they are goods or services.</summary>
    public SupplyType IntraEuDefaultSupply { get; set; } = SupplyType.Goods;

    /// <summary>The configured map, or null when nothing is configured.</summary>
    public TaxMap? ToTaxMap()
    {
        if (!TaxMap.TryParseDomestic(PurchaseTaxMap, out var domestic, out var error))
        {
            throw new OptionsValidationException(Section, typeof(TaxOptions), [error!]);
        }

        if (domestic.IsEmpty && IntraEuGoodsTaxId is null && IntraEuServicesTaxId is null && NonEuTaxId is null)
        {
            return null;
        }

        return new TaxMap
        {
            Domestic = domestic,
            IntraEuGoods = IntraEuGoodsTaxId,
            IntraEuServices = IntraEuServicesTaxId,
            NonEu = NonEuTaxId,
        };
    }
}

public sealed class TaxOptionsValidator : IValidateOptions<TaxOptions>
{
    public ValidateOptionsResult Validate(string? name, TaxOptions options) =>
        TaxMap.TryParseDomestic(options.PurchaseTaxMap, out _, out var error)
            ? ValidateOptionsResult.Success
            : ValidateOptionsResult.Fail($"Taxes:PurchaseTaxMap: {error}");
}

[OptionsValidator]
public sealed partial class ProcessingOptionsValidator : IValidateOptions<ProcessingOptions>;

[OptionsValidator]
public sealed partial class QuotaOptionsValidator : IValidateOptions<QuotaOptions>;
