using Microsoft.EntityFrameworkCore;

namespace MiniErp.Sales.Shipments;

/// <summary>
/// How much of the lines of posted shipments came back (BR-35). Added up from the reversals, because the shipment's own
/// lines cannot change (BR-06).
/// </summary>
internal static class ReversedQuantities
{
    /// <summary>By the id of the shipment's line; a line of which nothing came back is missing.</summary>
    public static Task<Dictionary<Guid, decimal>> OfShipmentAsync(SalesDbContext db, Guid shipmentId, CancellationToken cancellationToken) =>
        SumAsync(db.ShipmentReversals.Where(reversal => reversal.ShipmentId == shipmentId), cancellationToken);

    /// <summary>The same for all shipments of an order.</summary>
    public static Task<Dictionary<Guid, decimal>> OfOrderAsync(SalesDbContext db, Guid orderId, CancellationToken cancellationToken) =>
        SumAsync(db.ShipmentReversals.Where(reversal => reversal.SalesOrderId == orderId), cancellationToken);

    private static Task<Dictionary<Guid, decimal>> SumAsync(IQueryable<PostedShipmentReversal> reversals, CancellationToken cancellationToken) =>
        reversals
            .SelectMany(reversal => reversal.Lines)
            .GroupBy(line => line.ShipmentLineId)
            .Select(lines => new { ShipmentLineId = lines.Key, Quantity = lines.Sum(line => line.Quantity) })
            .ToDictionaryAsync(line => line.ShipmentLineId, line => line.Quantity, cancellationToken);
}
