using System.Collections.Immutable;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using OdooInvoiceIntake.Core.Extraction;
using OdooInvoiceIntake.Core.Processing;
using OdooInvoiceIntake.Core.Reading;
using OdooInvoiceIntake.Core.Tax;
using OdooInvoiceIntake.Core.Validation;
using OdooInvoiceIntake.Functions.Processing;
using OdooInvoiceIntake.Functions.Reading;
using OdooInvoiceIntake.Functions.Storage;
using OdooInvoiceIntake.Tests.Support;

namespace OdooInvoiceIntake.Tests;

public sealed class StorageTests
{
    private static InvoiceRecord Sample()
    {
        var data = Readings.Complete(ExtractionSource.Gemini) with
        {
            DocumentNumber = new("FT A/1", ExtractionSource.Qr),
            SupplyType = new(SupplyType.Services, ExtractionSource.Gemini, 0.85),
        };
        var at = ProcessingRig.Start;
        return new InvoiceRecord
        {
            Id = "0193f7a0c0de7000a000000000000001",
            FileName = "fatura.pdf",
            MediaType = FileTypes.Pdf,
            Size = 1234,
            Sha256 = new string('a', 64),
            BlobName = "originals/x.pdf",
            UploadedAt = at,
            UpdatedAt = at,
            Readings = [new LayerReading(ExtractionSource.Gemini, data)],
            Attempts = [new LayerAttempt(ExtractionSource.Gemini, AttemptResult.Used)],
            Data = data,
            Conflicts = [InvoiceField.Total],
            Issues = [new ValidationIssue(ReviewReason.DryRun, "draft prepared")],
            Plan = new BillPlan(42, "501234560", "Fornecedor Exemplo", "FT A/1", new DateOnly(2024, 6, 1), [new BillLine("Compra", 100.00m, [5])], "<p>nota</p>"),
            History = [new StatusChange(at, InvoiceStatus.Queued, "uploaded")],
            Manual = new InvoiceData { Total = new(123.00m, ExtractionSource.Manual, 1) },
            Corrections = [new FieldCorrection(InvoiceField.Total, "150.00", "123.00", "ana", at)],
            ResolvedBy = ExtractionSource.Manual,
            Calls = [new ServiceCall(ExtractionSource.Gemini, at)],
        }.MoveTo(InvoiceStatus.NeedsReview, at, "DryRun");
    }

    [Fact]
    public void A_record_survives_a_round_trip_through_storage()
    {
        var record = Sample();

        var json = JsonSerializer.Serialize(record, StorageJsonContext.Default.Options);
        var back = JsonSerializer.Deserialize<InvoiceRecord>(json, StorageJsonContext.Default.Options)!;

        Assert.Equal(json, JsonSerializer.Serialize(back, StorageJsonContext.Default.Options));
        Assert.NotNull(back.Data);
        Assert.Equal(record.Data!.Lines, back.Data.Lines);
        Assert.Equal(record.Data.Total, back.Data.Total);
        Assert.Equal(record.Data.SupplyType, back.Data.SupplyType);
        var line = Assert.Single(back.Plan!.Lines);
        Assert.Equal(("Compra", 100.00m), (line.Description, line.Amount));
        Assert.Equal([5], line.TaxIds);
        Assert.Equal(record.Corrections, back.Corrections);
        Assert.Equal(record.Calls, back.Calls);
        Assert.Equal(record.Manual!.Total, back.Manual!.Total);
        Assert.Equal(ExtractionSource.Manual, back.ResolvedBy);
    }

    [Fact]
    public void Stored_documents_are_readable_and_carry_no_computed_fields()
    {
        var json = JsonSerializer.Serialize(Sample(), StorageJsonContext.Default.Options);
        var root = JsonDocument.Parse(json).RootElement;

        Assert.Equal("0193f7a0c0de7000a000000000000001", root.GetProperty("id").GetString());
        Assert.Equal("NeedsReview", root.GetProperty("status").GetString());
        Assert.Equal("Gemini", root.GetProperty("data").GetProperty("total").GetProperty("source").GetString());
        Assert.False(root.GetProperty("data").TryGetProperty("lines", out _));
        Assert.False(root.GetProperty("data").TryGetProperty("isEmpty", out _));
        Assert.False(root.TryGetProperty("isSettled", out _));
    }
}

public sealed class ProcessingRegistrationTests
{
    private static ServiceProvider Provider(Dictionary<string, string?> settings)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Gemini:Enabled"] = "false",
            ["Cosmos:Endpoint"] = "http://localhost:8081/",
            ["Cosmos:Database"] = "test",
            ["AzureWebJobsStorage"] = "UseDevelopmentStorage=true",
        }.Concat(settings).GroupBy(p => p.Key).ToDictionary(g => g.Key, g => g.Last().Value)).Build();
        return new ServiceCollection()
            .AddLogging()
            .AddReading(configuration)
            .AddProcessing(configuration)
            .BuildServiceProvider();
    }

    [Fact]
    public void Everything_resolves_in_a_dry_run_without_an_Odoo_key()
    {
        using var provider = Provider([]);

        Assert.NotNull(provider.GetRequiredService<InvoiceProcessor>());
        Assert.NotNull(provider.GetRequiredService<InvoiceIntake>());
        Assert.Equal(20 * 1024 * 1024, provider.GetRequiredService<InvoiceIntake>().MaxBytes);
        Assert.Equal(OdooInvoiceIntake.Functions.Accounting.OdooMode.DryRun, provider.GetRequiredService<OdooInvoiceIntake.Functions.Accounting.OdooClient>().Mode);
    }

    [Fact]
    public void A_Cosmos_key_is_refused_outside_the_emulator()
    {
        using var provider = Provider(new() { ["Cosmos:Endpoint"] = "https://example.documents.azure.com/", ["Cosmos:Key"] = "abc" });

        var error = Assert.Throws<OptionsValidationException>(() => provider.GetRequiredService<IOptions<CosmosOptions>>().Value);
        Assert.Contains("emulator", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_storage_connection_string_is_refused_outside_the_emulator()
    {
        using var provider = Provider(new() { ["AzureWebJobsStorage"] = "DefaultEndpointsProtocol=https;AccountName=x;AccountKey=abc" });

        Assert.Throws<InvalidOperationException>(() => provider.GetRequiredService<IFileStore>());
    }

    [Fact]
    public void Azure_storage_is_reached_by_account_name_with_the_app_identity()
    {
        using var provider = Provider(new() { ["AzureWebJobsStorage"] = null, ["AzureWebJobsStorage:accountName"] = "invintaketest" });

        Assert.IsType<BlobFileStore>(provider.GetRequiredService<IFileStore>());
        Assert.IsType<QueueScheduler>(provider.GetRequiredService<IProcessingScheduler>());
    }

    [Fact]
    public void A_bad_tax_map_is_refused()
    {
        using var provider = Provider(new() { ["Taxes:PurchaseTaxMap"] = "23=5" });

        Assert.Throws<OptionsValidationException>(() => provider.GetRequiredService<IOptions<TaxOptions>>().Value);
    }

    [Fact]
    public void The_configured_taxes_become_the_tax_map()
    {
        var options = new TaxOptions { PurchaseTaxMap = "23:5, 13:6", IntraEuGoodsTaxId = 9, NonEuTaxId = 11 };

        var map = options.ToTaxMap()!;

        Assert.Equal(ImmutableDictionary<decimal, int>.Empty.Add(23m, 5).Add(13m, 6), map.Domestic);
        Assert.Equal(9, map.IntraEuGoods);
        Assert.Null(map.IntraEuServices);
        Assert.Equal(11, map.NonEu);
        Assert.Null(new TaxOptions().ToTaxMap());
    }
}
