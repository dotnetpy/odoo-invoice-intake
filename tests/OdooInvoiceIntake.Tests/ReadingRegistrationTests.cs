using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using OdooInvoiceIntake.Core.Extraction;
using OdooInvoiceIntake.Core.Reading;
using OdooInvoiceIntake.Functions.Reading;

namespace OdooInvoiceIntake.Tests;

public sealed class ReadingRegistrationTests
{
    private static ServiceProvider Provider(Dictionary<string, string?> settings)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        return new ServiceCollection().AddLogging().AddReading(configuration).BuildServiceProvider();
    }

    [Fact]
    public void Every_configured_reader_is_registered()
    {
        using var provider = Provider(new()
        {
            ["Gemini:ApiKey"] = "test-key",
            ["Gemini:Model"] = "test-model",
            ["Groq:ApiKey"] = "test-key",
            ["DocumentIntelligence:Endpoint"] = "https://example.invalid/",
        });

        Assert.Equal(
            [ExtractionSource.DocumentIntelligence, ExtractionSource.Gemini, ExtractionSource.Groq],
            provider.GetServices<IInvoiceReader>().Select(r => r.Source).Order());
        Assert.NotNull(provider.GetRequiredService<ReadingCascade>());
    }

    [Fact]
    public void Gemini_can_be_turned_off_by_configuration_alone()
    {
        using var provider = Provider(new() { ["Gemini:Enabled"] = "false" });

        Assert.Empty(provider.GetServices<IInvoiceReader>());
        Assert.False(provider.GetRequiredService<IOptions<GeminiOptions>>().Value.Enabled);
    }

    [Fact]
    public void Gemini_on_without_a_key_is_refused()
    {
        using var provider = Provider(new() { ["Gemini:Model"] = "test-model" });

        var error = Assert.Throws<OptionsValidationException>(() => provider.GetRequiredService<IOptions<GeminiOptions>>().Value);
        Assert.Contains("Gemini:ApiKey", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_threshold_out_of_range_is_refused()
    {
        using var provider = Provider(new() { ["Gemini:Enabled"] = "false", ["Reading:ConfidenceThreshold"] = "1.5" });

        Assert.Throws<OptionsValidationException>(() => provider.GetRequiredService<IOptions<ReadingOptions>>().Value);
    }
}
