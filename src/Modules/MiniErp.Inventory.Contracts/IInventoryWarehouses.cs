namespace MiniErp.Inventory.Contracts;

/// <summary>
/// Looks up warehouses of the current tenant for other modules (ADR-0011). The tenant comes from the
/// caller's request, as everywhere else; another tenant's warehouse is simply not found (BR-13).
/// </summary>
public interface IInventoryWarehouses
{
    /// <summary>The warehouse with the given id in the current tenant, or null when it is unknown or another tenant's.</summary>
    Task<InventoryWarehouse?> FindAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>
    /// Like <see cref="FindAsync"/>, and nobody can change or block the warehouse until the running cross-module
    /// transaction ends (ADR-0014). Waits for a change in progress. Throws outside such a transaction (ADR-0013).
    /// </summary>
    Task<InventoryWarehouse?> FindAndLockAsync(Guid id, CancellationToken cancellationToken);
}

/// <summary>What another module may know about a warehouse. A blocked one takes no new business (BR-17).</summary>
public sealed record InventoryWarehouse(Guid Id, string Code, string Name, bool IsBlocked);
