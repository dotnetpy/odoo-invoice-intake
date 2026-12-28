namespace OdooInvoiceIntake.Core;

/// <summary>Time zones for business dates and displayed times.</summary>
public static class BusinessClock
{
    /// <summary>Fiscal dates follow Portugal.</summary>
    public static TimeZoneInfo FiscalZone { get; } = TimeZoneInfo.FindSystemTimeZoneById("Europe/Lisbon");

    /// <summary>Times shown on the site and the dashboard's periods, also in Portugal.</summary>
    public static TimeZoneInfo DisplayZone => FiscalZone;

    /// <summary>Today's date in Portugal, which the date rules compare against.</summary>
    public static DateOnly FiscalToday(TimeProvider time) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(time.GetUtcNow(), FiscalZone).DateTime);
}
