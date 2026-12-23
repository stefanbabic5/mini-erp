using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace MiniErp.Inventory.Ledger;

/// <summary>How a unit of work that writes stock ended.</summary>
internal enum StockWriteOutcome
{
    /// <summary>Saved in one transaction.</summary>
    Saved,

    /// <summary>The unit of work decided, from current balances, not to save (for example not enough stock, BR-03).</summary>
    Refused,

    /// <summary>Every attempt met a concurrent change of the same balance rows.</summary>
    Conflict,
}

/// <summary>
/// Runs a unit of work that writes stock balances, and repeats the whole unit from a fresh read when
/// another transaction changed the same balance rows in between (ADR-0008). Every command that
/// writes balances goes through here.
/// </summary>
internal static class StockWriteRetry
{
    public const int MaxAttempts = 10;
    private const string BalancePrimaryKey = "pk_inventory_balances";

    /// <summary>
    /// Calls <paramref name="buildChanges"/> to load and change entities, then saves. The callback returns
    /// false to refuse: nothing is saved. On a conflict the change tracker is cleared, so the next attempt
    /// reads current rows instead of the stale ones, and the callback decides again on fresh data.
    /// </summary>
    public static async Task<StockWriteOutcome> SaveAsync(
        InventoryDbContext db, Func<Task<bool>> buildChanges, CancellationToken cancellationToken)
    {
        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            if (!await buildChanges())
            {
                db.ChangeTracker.Clear();
                return StockWriteOutcome.Refused;
            }

            try
            {
                await db.SaveChangesAsync(cancellationToken);
                return StockWriteOutcome.Saved;
            }
            catch (DbUpdateException exception) when (IsConflict(exception))
            {
                db.ChangeTracker.Clear();
                await Task.Delay(JitteredDelay(attempt), cancellationToken);
            }
        }

        return StockWriteOutcome.Conflict;
    }

    // A balance row changed since it was read (xmin mismatch), or two postings created the first
    // balance row of an item at the same time (primary key violation): both mean "read again".
    private static bool IsConflict(DbUpdateException exception) =>
        exception is DbUpdateConcurrencyException
        || exception.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: BalancePrimaryKey };

    // Spreads the retries out so the same requests do not collide again at the same moment.
    private static TimeSpan JitteredDelay(int attempt) =>
        TimeSpan.FromMilliseconds(Random.Shared.Next(5, 25) * Math.Min(attempt, 6));
}
