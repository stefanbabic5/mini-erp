using MiniErp.Platform.Database;

namespace MiniErp.Inventory.Ledger;

/// <summary>
/// Stock of one item in one warehouse: a projection of the ledger (ADR-0004), updated in the same
/// transaction as the ledger entries, so the two never disagree. BC: the SIFT totals over Item
/// Ledger Entries, kept as a row.
/// </summary>
internal sealed class InventoryBalance : ITenantOwned
{
    // For EF Core, which materialises rows through this constructor and private setters.
    private InventoryBalance()
    {
    }

    public InventoryBalance(Guid itemId, Guid warehouseId)
    {
        ItemId = itemId;
        WarehouseId = warehouseId;
    }

    /// <summary>Set by the tenant interceptor when the row is inserted.</summary>
    public Guid TenantId { get; private set; }

    public Guid ItemId { get; private set; }

    public Guid WarehouseId { get; private set; }

    /// <summary>The sum of the ledger entries for this item and warehouse.</summary>
    public decimal OnHand { get; private set; }

    /// <summary>Reserved by released sales orders (BR-02; phase 2, not built yet).</summary>
    public decimal Reserved { get; private set; }

    public decimal Available => OnHand - Reserved;

    /// <summary>PostgreSQL's row version (xmin): the concurrency token for stock (ADR-0008).</summary>
    public uint Version { get; private set; }

    public void Receive(decimal quantity) => OnHand += quantity;
}
