using System.Text;
using MiniErp.Platform.Database;

namespace MiniErp.Platform.Outbox;

/// <summary>
/// Work that was promised by a committed transaction and is done after it (BR-24, ADR-0005).
/// BC equivalent: Job Queue Entry. It is open until it is processed or, after too many attempts, failed.
/// </summary>
internal sealed class OutboxMessage : ITenantOwned
{
    public const int MaxTypeLength = 100;
    public const int MaxErrorLength = 1000;
    public const int TraceParentLength = 55;

    private const string NoAttemptLeft = "No attempt is left. If the last one was interrupted, its work may have been done.";

    // For EF Core, which materialises rows through this constructor and private setters.
    private OutboxMessage()
    {
        Type = string.Empty;
        Payload = string.Empty;
    }

    /// <param name="notBefore">When the work may start. A moment in the past puts the message before no other.</param>
    /// <param name="traceParent">The current span. Not kept for work that is planned for later.</param>
    public OutboxMessage(string type, string payload, DateTimeOffset occurredAt, DateTimeOffset? notBefore = null, string? traceParent = null)
    {
        Id = Guid.CreateVersion7();
        Type = type;
        Payload = payload;
        OccurredAt = occurredAt;
        NextAttemptAt = notBefore > occurredAt ? notBefore.Value : occurredAt;
        TraceParent = notBefore > occurredAt ? null : traceParent;
    }

    public Guid Id { get; private set; }

    /// <summary>Set by the tenant interceptor when the row is inserted; the message is processed for this tenant.</summary>
    public Guid TenantId { get; private set; }

    /// <summary>Which handler does the work, e.g. InvoicePosted.</summary>
    public string Type { get; private set; }

    /// <summary>JSON for the handler.</summary>
    public string Payload { get; private set; }

    public DateTimeOffset OccurredAt { get; private set; }

    /// <summary>
    /// The span that left the message, as W3C writes it (<c>traceparent</c>): the attempts continue its trace (ADR-0028).
    /// Null when nothing was traced, and for work that is planned for later, which begins a trace of its own: a message
    /// that leaves the next one every day would never end the trace.
    /// </summary>
    public string? TraceParent { get; private set; }

    /// <summary>How many times a dispatcher has taken the message, counted before the work starts.</summary>
    public int Attempts { get; private set; }

    /// <summary>
    /// No dispatcher takes the message before this moment: the pause after a failed attempt, and the end of
    /// the lease while one is running (ADR-0019).
    /// </summary>
    public DateTimeOffset NextAttemptAt { get; private set; }

    public DateTimeOffset? ProcessedAt { get; private set; }

    /// <summary>Set when the last allowed attempt failed. Only a restart opens the message again.</summary>
    public DateTimeOffset? FailedAt { get; private set; }

    public string? LastError { get; private set; }

    /// <summary>PostgreSQL's row version (xmin).</summary>
    public uint Version { get; private set; }

    public void Complete(DateTimeOffset now)
    {
        ProcessedAt = now;
        LastError = null;
    }

    public void RetryAt(DateTimeOffset nextAttemptAt, string error)
    {
        NextAttemptAt = nextAttemptAt;
        LastError = Storable(error);
    }

    public void Fail(string error, DateTimeOffset now)
    {
        FailedAt = now;
        LastError = Storable(error);
    }

    /// <summary>
    /// No attempt is left: the end of the last one was never saved, or the limit was lowered meanwhile. This
    /// claim only found that out, so it does not count.
    /// </summary>
    public void FailWithoutAttempt(DateTimeOffset now)
    {
        Attempts--;

        // A restarted message still has the text of its last failure, which can be this one.
        var error = LastError switch
        {
            null => NoAttemptLeft,
            var last when last.StartsWith(NoAttemptLeft, StringComparison.Ordinal) => last,
            var last => $"{NoAttemptLeft} The last known error: {last}",
        };
        Fail(error, now);
    }

    /// <summary>The handler could not work, and not because of this message: the attempt does not count.</summary>
    public void Postpone(DateTimeOffset nextAttemptAt, string reason)
    {
        Attempts--;
        RetryAt(nextAttemptAt, reason);
    }

    /// <summary>The application is stopping in the middle of the attempt: as if it had not been taken.</summary>
    public void GiveBack(DateTimeOffset now)
    {
        Attempts--;
        NextAttemptAt = now;
    }

    /// <summary>All attempts again, the first one at once. The last error stays until the message succeeds.</summary>
    public void Restart(DateTimeOffset now)
    {
        FailedAt = null;
        Attempts = 0;
        NextAttemptAt = now;
    }

    /// <summary>
    /// The error as PostgreSQL can store it: without NUL characters, not too long, and with no half of a
    /// surrogate pair. An error that could not be saved would leave the attempt without an end.
    /// </summary>
    private static string Storable(string error)
    {
        var text = error.Replace("\0", string.Empty, StringComparison.Ordinal);
        if (text.Length > MaxErrorLength)
        {
            text = text[..(char.IsHighSurrogate(text[MaxErrorLength - 1]) ? MaxErrorLength - 1 : MaxErrorLength)];
        }

        return Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(text)); // a lone half becomes U+FFFD
    }
}
