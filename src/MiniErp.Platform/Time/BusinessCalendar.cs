namespace MiniErp.Platform.Time;

/// <summary>
/// Which calendar day it is for the business. The tenants are Serbian companies, so a new document's
/// date is today's date in Belgrade, not in UTC: between midnight and 01:00 (02:00 in summer) UTC is
/// still on the day before. The server's clock comes from <see cref="TimeProvider"/>, so tests
/// can set it.
/// </summary>
public static class BusinessCalendar
{
    /// <summary>The IANA time zone of the business day.</summary>
    public const string TimeZoneId = "Europe/Belgrade";

    private static readonly TimeZoneInfo TimeZone = TimeZoneInfo.FindSystemTimeZoneById(TimeZoneId);

    /// <summary>Today's date in Belgrade, by the given clock.</summary>
    public static DateOnly Today(TimeProvider clock) =>
        DateOf(clock.GetUtcNow());

    /// <summary>The date in Belgrade at the given moment.</summary>
    public static DateOnly DateOf(DateTimeOffset moment) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(moment, TimeZone).DateTime);

    /// <summary>The moment of a date and time in Belgrade. Not for the hour between 2 and 3, which one night in spring does not have.</summary>
    public static DateTimeOffset At(DateOnly date, TimeOnly time) =>
        new(TimeZoneInfo.ConvertTimeToUtc(date.ToDateTime(time), TimeZone), TimeSpan.Zero);
}
