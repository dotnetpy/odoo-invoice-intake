using Microsoft.Extensions.Time.Testing;
using OdooInvoiceIntake.Core;

namespace OdooInvoiceIntake.Tests;

public sealed class BusinessClockTests
{
    [Theory]
    [InlineData("2026-12-31T23:30:00Z", "2026-12-31")] // winter: Lisbon is UTC
    [InlineData("2026-07-31T23:30:00Z", "2026-08-01")] // summer: Lisbon is UTC+1
    public void The_fiscal_date_follows_lisbon(string utc, string expected)
    {
        var time = new FakeTimeProvider(DateTimeOffset.Parse(utc, System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal(DateOnly.Parse(expected, System.Globalization.CultureInfo.InvariantCulture), BusinessClock.FiscalToday(time));
    }

    [Theory]
    [InlineData(1, 0)] // winter: UTC
    [InlineData(7, 1)] // summer: UTC+1
    public void Displayed_times_follow_lisbon(int month, int offsetHours) =>
        Assert.Equal(TimeSpan.FromHours(offsetHours), BusinessClock.DisplayZone.GetUtcOffset(new DateTime(2026, month, 15, 12, 0, 0, DateTimeKind.Utc)));
}
