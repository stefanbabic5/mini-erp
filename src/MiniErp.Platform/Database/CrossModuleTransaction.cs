using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace MiniErp.Platform.Database;

/// <summary>How a unit of work across modules ended.</summary>
public enum CrossModuleOutcome
{
    /// <summary>The changes of every module were committed in one transaction.</summary>
    Committed,

    /// <summary>The unit of work decided not to go on (for example not enough stock). Nothing was kept.</summary>
    Refused,

    /// <summary>Every attempt met a concurrent change of the same rows. Nothing was kept.</summary>
    Conflict,
}

/// <summary>
/// One database transaction for an operation that changes several modules (ADR-0013). Each module has its
/// own DbContext and each DbContext its own connection, so by themselves they would commit separately.
/// Here they all use one connection and one transaction: everything is committed, or nothing.
/// BC: everything between two Commits is one transaction already, whichever codeunit wrote it.
/// <para>
/// The module that owns the operation calls <see cref="RunAsync"/>. Every module that writes in it calls
/// <see cref="JoinAsync"/> with its own DbContext first, also behind a contract (ADR-0011), so contracts
/// carry no connection and no transaction. An endpoint that accepts an idempotency key uses it even for one
/// module, because the key is saved with the work (ADR-0015), and so does a change of an order line, which
/// saves the order's row before the line: what counts is more than one write (ADR-0016). Registered per request, like the DbContexts.
/// </para>
/// </summary>
public sealed class CrossModuleTransaction
{
    private readonly DatabaseSession _session;
    private readonly List<ModuleDbContext> _participants = [];
    private NpgsqlTransaction? _transaction;

    // Internal, because DatabaseSession is.
    internal CrossModuleTransaction(DatabaseSession session) => _session = session;

    /// <summary>
    /// Runs <paramref name="unitOfWork"/> in a transaction and commits when it returns true. False rolls
    /// back. After a concurrent change (<see cref="DbUpdateConcurrencyException"/>) the whole unit runs
    /// again in a new transaction, so it must read what it changes inside, not before. Any other
    /// exception rolls back and is passed on. Keep the unit short, and call
    /// only contract methods that join it: one that does not takes a second connection while this one is held.
    /// </summary>
    public async Task<CrossModuleOutcome> RunAsync(Func<Task<bool>> unitOfWork, CancellationToken cancellationToken)
    {
        if (_transaction is not null)
        {
            throw new InvalidOperationException("A cross-module transaction is already running in this request.");
        }

        for (var attempt = 1; attempt <= ConcurrencyRetry.MaxAttempts; attempt++)
        {
            try
            {
                return await RunOnceAsync(unitOfWork, cancellationToken)
                    ? CrossModuleOutcome.Committed
                    : CrossModuleOutcome.Refused;
            }
            catch (DbUpdateConcurrencyException)
            {
                await ConcurrencyRetry.DelayAsync(attempt, cancellationToken);
            }
        }

        return CrossModuleOutcome.Conflict;
    }

    /// <summary>Makes the DbContext use the running transaction. Throws when none is running.</summary>
    public async Task JoinAsync(ModuleDbContext db, CancellationToken cancellationToken)
    {
        if (_transaction is null)
        {
            throw new InvalidOperationException("This change must run inside a cross-module transaction (ADR-0013).");
        }

        if (_participants.Contains(db))
        {
            return;
        }

        db.Database.SetDbConnection(_transaction.Connection);
        _participants.Add(db);
        await db.Database.UseTransactionAsync(_transaction, cancellationToken);
    }

    private async Task<bool> RunOnceAsync(Func<Task<bool>> unitOfWork, CancellationToken cancellationToken)
    {
        // Disposing a transaction that was not committed rolls it back.
        await using var connection = await _session.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        _transaction = transaction;

        var committed = false;
        try
        {
            if (await unitOfWork())
            {
                await transaction.CommitAsync(cancellationToken);
                committed = true;
            }

            return committed;
        }
        finally
        {
            Release(keepTrackedEntities: committed);
        }
    }

    /// <summary>
    /// Gives every participant its own connection back. Without a commit their tracked entities do not
    /// match the database, so they are forgotten and the next attempt reads fresh rows.
    /// </summary>
    private void Release(bool keepTrackedEntities)
    {
        foreach (var db in _participants)
        {
            if (!keepTrackedEntities)
            {
                db.ChangeTracker.Clear();
            }

            db.Database.UseTransaction(null);
            db.Database.SetDbConnection(null);
        }

        _participants.Clear();
        _transaction = null;
    }
}
