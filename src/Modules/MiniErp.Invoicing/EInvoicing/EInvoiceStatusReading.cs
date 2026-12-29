using MiniErp.Platform.Database;
using MiniErp.Platform.Time;

namespace MiniErp.Invoicing.EInvoicing;

/// <summary>
/// How far one company has read the decisions of its buyers (BR-30, ADR-0024). SEF lists the changes of one past day, so
/// every day is read once it is over. Created with the company's API key.
/// </summary>
internal sealed class EInvoiceStatusReading : ITenantOwned
{
    /// <summary>SEF keeps the changes for a month, and the shortest one has 28 days. An older day could come back empty.</summary>
    public const int MaxDaysBack = 28;

    // For EF Core, which materialises rows through this constructor and private setters.
    private EInvoiceStatusReading()
    {
    }

    public EInvoiceStatusReading(DateOnly firstDay)
    {
        NextDay = firstDay;
    }

    /// <summary>The key of the row. Set by the tenant interceptor when it is inserted.</summary>
    public Guid TenantId { get; private set; }

    /// <summary>The first day that has not been read. It also tells an old message from the current one.</summary>
    public DateOnly NextDay { get; private set; }

    public DateTimeOffset? LastReadAt { get; private set; }

    /// <summary>Why the last reading failed; null when it did not. It is repeated the next day.</summary>
    public string? Error { get; private set; }

    /// <summary>PostgreSQL's row version (xmin): of two readings of one day only one is saved.</summary>
    public uint Version { get; private set; }

    /// <summary>When the changes of a day are read: early the next morning, at an hour that no change of the clocks skips or repeats.</summary>
    public static DateTimeOffset DueAt(DateOnly day) => BusinessCalendar.At(day.AddDays(1), new TimeOnly(4, 0));

    public void HasRead(DateOnly day, DateTimeOffset now)
    {
        NextDay = day.AddDays(1);
        LastReadAt = now;
        Error = null;
    }

    public void Failed(string error) => Error = AnswerText.Clean(error, EInvoiceAttempt.MaxErrorLength);
}
