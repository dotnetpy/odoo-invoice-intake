using OdooInvoiceIntake.Core.Extraction;
using OdooInvoiceIntake.Core.Validation;

namespace OdooInvoiceIntake.Tests;

public sealed class ModelTests
{
    [Theory]
    [InlineData(-0.1)]
    [InlineData(1.1)]
    public void Confidence_out_of_range_is_rejected(double confidence)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new Extracted<string>("x", ExtractionSource.Qr, confidence));
        var valid = new Extracted<string>("x", ExtractionSource.Qr);
        Assert.Throws<ArgumentOutOfRangeException>(() => valid with { Confidence = confidence });
    }

    public static TheoryData<DuplicateKeys, bool> Others => new()
    {
        { new DuplicateKeys(FileSha256: "h1"), true },
        { new DuplicateKeys(SupplierDocument: new SupplierDocument("501234560", "FT A/1")), true },
        { new DuplicateKeys(Atcud: "ABC-1"), true },
        { new DuplicateKeys("h2", Atcud: "ABC-2"), false },
        { new DuplicateKeys(), false },
    };

    [Theory]
    [MemberData(nameof(Others))]
    public void Duplicate_keys_match_on_any_shared_key(DuplicateKeys other, bool expected)
    {
        var mine = new DuplicateKeys("h1", new SupplierDocument("501234560", "FT A/1"), "ABC-1");
        Assert.Equal(expected, mine.Matches(other));
    }

    [Fact]
    public void Empty_keys_never_match_each_other() => Assert.False(new DuplicateKeys().Matches(new DuplicateKeys()));

    [Fact]
    public void Empty_data_is_empty()
    {
        Assert.True(InvoiceData.Empty.IsEmpty);
        Assert.False((InvoiceData.Empty with { Currency = new("EUR", ExtractionSource.Qr) }).IsEmpty);
    }
}
