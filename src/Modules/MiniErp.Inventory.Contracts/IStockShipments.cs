namespace MiniErp.Inventory.Contracts;

/// <summary>
/// Takes stock of the current tenant out of a warehouse for a sales shipment, and back in when it is reversed
/// (ADR-0011). It must be called
/// inside a cross-module transaction (ADR-0013), together with the change of the order, and throws outside one.
/// </summary>
public interface IStockShipments
{
    /// <summary>
    /// For every line: writes a ledger entry, lowers what is on hand and what is reserved, and lowers the
    /// line's reservation, or removes it when nothing is left of it. What to ship and from which warehouse
    /// comes from the reservation. The caller has checked that no line ships more than it has reserved
    /// (BR-04); a line that does throws, because then the order and its reservations disagree.
    /// </summary>
    Task PostAsync(StockShipment shipment, CancellationToken cancellationToken);

    /// <summary>
    /// For every line: writes a ledger entry and raises what is on hand. When the order still waits for the goods, they are
    /// reserved for its line at once, so nobody else can take them; otherwise they are available (BR-35). The caller has
    /// checked that no more comes back than was shipped.
    /// </summary>
    Task ReverseAsync(StockShipmentReversal reversal, CancellationToken cancellationToken);
}

/// <summary>The posted shipment as the ledger records it: its number, when and by whom it was posted, and its lines.</summary>
public sealed record StockShipment(
    string DocumentNo, DateTimeOffset PostedAt, string PostedBy, IReadOnlyCollection<StockShipmentLine> Lines);

/// <summary>How much leaves the warehouse for one sales order line. Each order line is in a shipment at most once.</summary>
public sealed record StockShipmentLine(Guid SalesOrderLineId, decimal Quantity);

/// <summary>The posted reversal of a shipment as the ledger records it, and whether its goods are reserved for the order again.</summary>
public sealed record StockShipmentReversal(
    string DocumentNo, Guid WarehouseId, DateTimeOffset PostedAt, string PostedBy, bool IsReservedAgain, IReadOnlyCollection<StockShipmentReversalLine> Lines);

/// <summary>How much of an item comes back from one sales order line. Each order line is in a reversal at most once.</summary>
public sealed record StockShipmentReversalLine(Guid SalesOrderLineId, Guid ItemId, decimal Quantity);
