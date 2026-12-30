using MiniErp.Platform.Database;

namespace MiniErp.Inventory.Reservations;

/// <summary>
/// Stock set aside for one line of a released sales order. BC: Reservation Entry. The balance's
/// <c>Reserved</c> is the sum of these rows and changes in the same transaction (BR-02).
/// </summary>
internal sealed class Reservation : ITenantOwned
{
    // For EF Core, which materialises rows through this constructor and private setters.
    private Reservation()
    {
    }

    public Reservation(Guid itemId, Guid warehouseId, Guid salesOrderLineId, decimal quantity)
    {
        Id = Guid.CreateVersion7();
        ItemId = itemId;
        WarehouseId = warehouseId;
        SalesOrderLineId = salesOrderLineId;
        Quantity = quantity;
        CreatedAt = DateTimeOffset.UtcNow;
    }

    public Guid Id { get; private set; }

    /// <summary>Set by the tenant interceptor when the row is inserted.</summary>
    public Guid TenantId { get; private set; }

    public Guid ItemId { get; private set; }

    public Guid WarehouseId { get; private set; }

    /// <summary>The line lives in Sales; it has at most one reservation.</summary>
    public Guid SalesOrderLineId { get; private set; }

    /// <summary>What is still reserved: a partial shipment lowers it, and the rest is the back order (BR-16). Its reversal raises it (BR-35).</summary>
    public decimal Quantity { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    /// <summary>Takes out a part that has been shipped. A reservation shipped in full is deleted instead.</summary>
    public void Ship(decimal quantity) => Quantity -= quantity;

    /// <summary>Adds a part that was shipped and came back (BR-35).</summary>
    public void TakeBack(decimal quantity) => Quantity += quantity;
}
