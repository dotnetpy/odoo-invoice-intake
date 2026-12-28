using System.ComponentModel.DataAnnotations;
using Microsoft.Extensions.Options;

namespace OdooInvoiceIntake.Functions.Reading;

public sealed class ReadingOptions
{
    public const string Section = "Reading";

    [Range(0.0, 1.0)]
    public double ConfidenceThreshold { get; set; } = 0.8;

    /// <summary>Longest side, in pixels, of a photo sent to the readers.</summary>
    [Range(512, 8192)]
    public int MaxImageSide { get; set; } = 2048;
}

/// <summary>Gemini. Turning it off, or moving to the paid plan, is configuration only.</summary>
public sealed class GeminiOptions
{
    public const string Section = "Gemini";

    public bool Enabled { get; set; } = true;

    public string? ApiKey { get; set; }

    public string? Model { get; set; }

    [Range(10, 600)]
    public int TimeoutSeconds { get; set; } = 90;
}

/// <summary>Groq, the first reserve for photos. Without an API key it is not used.</summary>
public sealed class GroqOptions
{
    public const string Section = "Groq";

    public string? ApiKey { get; set; }

    [Required]
    public Uri Endpoint { get; set; } = new("https://api.groq.com/openai/v1");

    [Required]
    public string Model { get; set; } = "qwen/qwen3.8-27b";

    [Range(256, 16384)]
    public int MaxOutputTokens { get; set; } = 1024;

    [Range(10, 600)]
    public int TimeoutSeconds { get; set; } = 60;
}

/// <summary>Document Intelligence, reached with the app's managed identity. Without an endpoint it is not used.</summary>
public sealed class DocumentIntelligenceOptions
{
    public const string Section = "DocumentIntelligence";

    public Uri? Endpoint { get; set; }

    /// <summary>The free tier reads only the first two pages.</summary>
    [Required]
    public string Pages { get; set; } = "1-2";
}

[OptionsValidator]
public sealed partial class ReadingOptionsValidator : IValidateOptions<ReadingOptions>;

[OptionsValidator]
public sealed partial class GroqOptionsValidator : IValidateOptions<GroqOptions>;

[OptionsValidator]
public sealed partial class DocumentIntelligenceOptionsValidator : IValidateOptions<DocumentIntelligenceOptions>;

/// <summary>Gemini needs a key and a model when it is on.</summary>
public sealed class GeminiOptionsValidator : IValidateOptions<GeminiOptions>
{
    public ValidateOptionsResult Validate(string? name, GeminiOptions options)
    {
        var builder = new ValidateOptionsResultBuilder();
        builder.AddResult(new GeminiAnnotationsValidator().Validate(name, options));
        if (options.Enabled && string.IsNullOrWhiteSpace(options.ApiKey))
        {
            builder.AddError("Gemini:ApiKey is required when Gemini:Enabled is true.");
        }

        if (options.Enabled && string.IsNullOrWhiteSpace(options.Model))
        {
            builder.AddError("Gemini:Model is required when Gemini:Enabled is true.");
        }

        return builder.Build();
    }
}

[OptionsValidator]
internal sealed partial class GeminiAnnotationsValidator : IValidateOptions<GeminiOptions>;
