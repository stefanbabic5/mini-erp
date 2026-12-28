using Microsoft.EntityFrameworkCore;
using MiniErp.Platform.Database;
using Npgsql;

namespace MiniErp.Inventory.Ledger;

/// <summary>
/// Runs a unit of work that writes stock balances in one transaction, and repeats the whole unit from a
/// fresh read when another transaction changed the same balance rows in between (ADR-0008). Every command
/// of this module that writes balances goes through here, also when it calls another module's
/// contract. An operation that another module leads uses <see cref="CrossModuleTransaction"/> directly (ADR-0013).
/// </summary>
internal static class StockWriteRetry
{
    private const string BalancePrimaryKey = "pk_inventory_balances";

    /// <summary>
    /// Calls <paramref name="buildChanges"/> to load and change entities, saves them, and then calls
    /// <paramref name="afterSave"/> in the same transaction (it stores the response, ADR-0015).
    /// <paramref name="buildChanges"/> returns false to refuse (for example not enough stock, BR-03): nothing is
    /// saved. After a conflict it decides again on fresh rows.
    /// </summary>
    public static Task<CrossModuleOutcome> SaveAsync(
        CrossModuleTransaction transaction,
        InventoryDbContext db,
        Func<Task<bool>> buildChanges,
        Func<Task> afterSave,
        CancellationToken cancellationToken) =>
        transaction.RunAsync(async () =>
        {
            await transaction.JoinAsync(db, cancellationToken);
            if (!await buildChanges())
            {
                return false;
            }

            try
            {
                await db.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateException exception) when (exception.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: BalancePrimaryKey })
            {
                // Two postings created the first balance row of an item at the same time. Like a changed
                // row, it means "read again".
                throw new DbUpdateConcurrencyException("Another transaction created the same balance row.", exception);
            }

            await afterSave();
            return true;
        }, cancellationToken);
}
