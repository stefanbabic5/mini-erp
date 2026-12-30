using MiniErp.Platform.Database;

namespace MiniErp.Inventory.Ledger;

/// <summary>
/// Stock of one item in one warehouse: a projection of the ledger (ADR-0004), updated in the same
/// transaction as the ledger entries, so the two never disagree. BC: the SIFT totals over Item
/// Ledger Entries, kept as a row.
/// </summary>
internal sealed class InventoryBalance : ITenantOwned
{
    /// <summary>The database's own guard for BR-03, whatever the code does: <c>on_hand &gt;= 0</c>.</summary>
    public const string OnHandNotNegativeConstraint = "ck_inventory_balances_on_hand_not_negative";

    /// <summary>The database's own guard for BR-02: <c>Available</c> never negative, <c>Reserved</c> neither.</summary>
    public const string ReservedWithinOnHandConstraint = "ck_inventory_balances_reserved_within_on_hand";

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

    /// <summary>Reserved by released sales orders (BR-02): the sum of the reservations.</summary>
    public decimal Reserved { get; private set; }

    public decimal Available => OnHand - Reserved;

    /// <summary>PostgreSQL's row version (xmin): the concurrency token for stock (ADR-0008).</summary>
    public uint Version { get; private set; }

    /// <summary>Adds a signed quantity: positive into the warehouse, negative out of it.</summary>
    public void Apply(decimal quantity) => OnHand += quantity;

    /// <summary>Sets a positive quantity aside. The caller has checked that it is available.</summary>
    public void Reserve(decimal quantity) => Reserved += quantity;

    /// <summary>Makes a positive quantity that was set aside available again.</summary>
    public void Unreserve(decimal quantity) => Reserved -= quantity;

    /// <summary>Takes a positive quantity that was set aside out of the warehouse; what is available stays the same.</summary>
    public void ShipReserved(decimal quantity)
    {
        OnHand -= quantity;
        Reserved -= quantity;
    }

    /// <summary>Takes a positive quantity that was shipped back in: the opposite of <see cref="ShipReserved"/>, or without a reservation, so that it is available.</summary>
    public void TakeBack(decimal quantity, bool isReserved)
    {
        OnHand += quantity;
        if (isReserved)
        {
            Reserved += quantity;
        }
    }
}
