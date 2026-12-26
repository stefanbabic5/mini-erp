namespace MiniErp.Inventory.Contracts;

/// <summary>
/// Reserves stock of the current tenant for sales orders (ADR-0011, BR-02). It must be called inside a
/// cross-module transaction (ADR-0013), together with the change of the order, and throws outside one.
/// </summary>
public interface IStockReservations
{
    /// <summary>
    /// Reserves every line in the warehouse, or nothing. Returns the items that fall short; an empty list
    /// means all lines are reserved. After shortages the caller must roll the transaction back.
    /// </summary>
    Task<IReadOnlyList<StockReservationShortage>> ReserveAsync(
        Guid warehouseId, IReadOnlyCollection<StockReservationLine> lines, CancellationToken cancellationToken);

    /// <summary>
    /// Removes what is still reserved for the given order lines, so it is available again. Lines without a
    /// reservation are skipped.
    /// </summary>
    Task RemoveAsync(IReadOnlyCollection<Guid> salesOrderLineIds, CancellationToken cancellationToken);
}

/// <summary>What one sales order line needs.</summary>
public sealed record StockReservationLine(Guid SalesOrderLineId, Guid ItemId, decimal Quantity);

/// <summary>An item with less available stock than the lines ask for.</summary>
public sealed record StockReservationShortage(Guid ItemId, decimal Available, decimal Requested);
