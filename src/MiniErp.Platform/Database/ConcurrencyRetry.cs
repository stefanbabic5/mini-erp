namespace MiniErp.Platform.Database;

/// <summary>
/// How often, and with what pauses, a unit of work is repeated after a concurrent change (ADR-0008).
/// One place for both kinds of unit: inside one module and across modules (ADR-0013).
/// </summary>
public static class ConcurrencyRetry
{
    public const int MaxAttempts = 10;

    /// <summary>Waits a short random time, so the same requests do not collide again at the same moment.</summary>
    public static Task DelayAsync(int attempt, CancellationToken cancellationToken) =>
        Task.Delay(TimeSpan.FromMilliseconds(Random.Shared.Next(5, 25) * Math.Min(attempt, 6)), cancellationToken);
}
