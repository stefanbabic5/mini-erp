using MiniErp.Sales.Contracts;

namespace MiniErp.Invoicing.Invoices;

/// <summary>Which shipments an invoice line charges.</summary>
internal static class ShipmentAllocation
{
    /// <summary>
    /// How much of the order line can be charged now: what the earlier invoices left of its shipments, less the returned
    /// goods that they still charge. Whatever was shipped instead of those waits until the old invoice is corrected (BR-34).
    /// </summary>
    public static decimal Free(OrderLineToInvoice orderLine, IReadOnlyDictionary<(Guid OrderLineId, Guid ShipmentId), decimal> alreadyCharged) =>
        Math.Max(0, orderLine.Shipments.Sum(shipment =>
            Left(orderLine, shipment, alreadyCharged) - ReturnedButCharged(orderLine, shipment, alreadyCharged)));

    // At most what came back, so without a reversal goods that count twice after a late rejection (see Left) do not hold back
    // new ones. After a reversal the two cannot be told apart, and new goods wait until a person settles the case (ADR-0027).
    private static decimal ReturnedButCharged(
        OrderLineToInvoice orderLine, ShippedQuantity shipment, IReadOnlyDictionary<(Guid OrderLineId, Guid ShipmentId), decimal> alreadyCharged) =>
        Math.Clamp(alreadyCharged.GetValueOrDefault((orderLine.Id, shipment.ShipmentId)) - shipment.Quantity, 0, shipment.QuantityReversed);

    // Not less than nothing: goods that were invoiced again count twice when the buyer rejects their credit memo afterwards.
    private static decimal Left(
        OrderLineToInvoice orderLine, ShippedQuantity shipment, IReadOnlyDictionary<(Guid OrderLineId, Guid ShipmentId), decimal> alreadyCharged) =>
        Math.Max(0, shipment.Quantity - alreadyCharged.GetValueOrDefault((orderLine.Id, shipment.ShipmentId)));

    /// <summary>
    /// Divides the quantity over what earlier invoices left of the order line's shipments, the oldest first.
    /// What they left is read, not derived from the order of the shipments: a server clock that was set back
    /// can put a new shipment before one that is already invoiced.
    /// </summary>
    /// <param name="orderLine">The order line with all of its shipments.</param>
    /// <param name="quantity">What is invoiced. The caller has checked it against <see cref="Free"/> (BR-05).</param>
    /// <param name="alreadyCharged">What earlier invoices of the order charge, by order line and shipment.</param>
    /// <returns>The charged shipments, each with the part of its quantity that this line charges.</returns>
    public static IReadOnlyList<ShippedQuantity> Allocate(
        OrderLineToInvoice orderLine, decimal quantity, IReadOnlyDictionary<(Guid OrderLineId, Guid ShipmentId), decimal> alreadyCharged)
    {
        var charged = new List<ShippedQuantity>();
        var left = quantity;
        foreach (var shipment in orderLine.Shipments)
        {
            var taken = Math.Min(left, Left(orderLine, shipment, alreadyCharged));
            left -= taken;
            if (taken > 0)
            {
                charged.Add(shipment with { Quantity = taken });
            }
        }

        return left == 0
            ? charged
            : throw new InvalidOperationException($"Order line {orderLine.Id} invoices {left} more than its shipments have (BR-05).");
    }
}
