using System.Diagnostics;
using System.Text.Json;
using MiniErp.Platform.Database;

namespace MiniErp.Platform.Outbox;

/// <summary>Leaves work for after the commit: a call to another system, which a transaction cannot take back.</summary>
public interface IOutbox
{
    /// <summary>
    /// Saves a message in the running <see cref="CrossModuleTransaction"/>, so it exists exactly when the work
    /// of that transaction does (BR-24). Throws when none is running. The payload is saved as JSON: ids of
    /// documents that do not change, not copies of them.
    /// </summary>
    Task AddAsync(string type, object payload, CancellationToken cancellationToken);

    /// <summary>The same, for work that must not start before <paramref name="notBefore"/>. BC: Earliest Start Date/Time.</summary>
    Task AddAsync(string type, object payload, DateTimeOffset notBefore, CancellationToken cancellationToken);
}

internal sealed class Outbox(PlatformDbContext db, CrossModuleTransaction transaction, TimeProvider clock) : IOutbox
{
    public Task AddAsync(string type, object payload, CancellationToken cancellationToken) =>
        AddAsync(type, payload, clock.GetUtcNow(), cancellationToken);

    public async Task AddAsync(string type, object payload, DateTimeOffset notBefore, CancellationToken cancellationToken)
    {
        await transaction.JoinAsync(db, cancellationToken);

        // An id in the older format of .NET has no fixed length, and could be too long for the column.
        var traceParent = Activity.Current is { IdFormat: ActivityIdFormat.W3C } span ? span.Id : null;
        db.OutboxMessages.Add(new OutboxMessage(
            type, JsonSerializer.Serialize(payload, JsonSerializerOptions.Web), clock.GetUtcNow(), notBefore, traceParent));
        await db.SaveChangesAsync(cancellationToken);
    }
}
