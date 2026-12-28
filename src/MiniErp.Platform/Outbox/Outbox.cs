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
}

internal sealed class Outbox(PlatformDbContext db, CrossModuleTransaction transaction, TimeProvider clock) : IOutbox
{
    public async Task AddAsync(string type, object payload, CancellationToken cancellationToken)
    {
        await transaction.JoinAsync(db, cancellationToken);
        db.OutboxMessages.Add(new OutboxMessage(type, JsonSerializer.Serialize(payload, JsonSerializerOptions.Web), clock.GetUtcNow()));
        await db.SaveChangesAsync(cancellationToken);
    }
}
