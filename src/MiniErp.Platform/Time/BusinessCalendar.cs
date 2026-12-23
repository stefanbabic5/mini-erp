namespace MiniErp.Platform.Time;

/// <summary>
/// Which calendar day it is for the business. The tenants are Serbian companies, so a new document's
/// date is today's date in Belgrade, not in UTC: between midnight and 01:00 (02:00 in summer) UTC is
/// still on the day before (D2-36). The server's clock comes from <see cref="TimeProvider"/>, so tests
/// can set it.
/// </summary>
public static class BusinessCalendar
{
    /// <summary>The IANA time zone of the business day.</summary>
    public const string TimeZoneId = "Europe/Belgrade";

    private static readonly TimeZoneInfo TimeZone = TimeZoneInfo.FindSystemTimeZoneById(TimeZoneId);

    /// <summary>Today's date in Belgrade, by the given clock.</summary>
    public static DateOnly Today(TimeProvider clock) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(clock.GetUtcNow(), TimeZone).DateTime);
}
