using MiniErp.Invoicing.Invoices;

namespace MiniErp.Invoicing.CreditMemos;

/// <summary>A shipment and how much of an invoice line it still charges.</summary>
internal sealed record ChargedShipment(Guid ShipmentId, string ShipmentNo, DateTimeOffset ShippedAt, decimal Quantity);

/// <summary>What earlier credit memos left of an invoice line (BR-31).</summary>
/// <param name="Quantity">The quantity that is still charged.</param>
/// <param name="UnitPrice">What the customer still owes for one unit of it.</param>
/// <param name="Shipments">Where that quantity was delivered from, the newest shipment first.</param>
internal sealed record CreditableLine(PostedInvoiceLine InvoiceLine, decimal Quantity, decimal UnitPrice, IReadOnlyList<ChargedShipment> Shipments)
{
    /// <param name="credited">The lines of every earlier credit memo of the invoice.</param>
    public static CreditableLine From(PostedInvoiceLine invoiceLine, IEnumerable<PostedCreditMemoLine> credited)
    {
        var ofThisLine = credited.Where(line => line.InvoiceLineId == invoiceLine.Id).ToList();
        var givenBack = ofThisLine.SelectMany(line => line.Shipments).ToLookup(shipment => shipment.ShipmentId, shipment => shipment.Quantity);
        return new CreditableLine(
            invoiceLine,
            invoiceLine.Quantity - ofThisLine.Where(line => line.Kind == CreditKind.Quantity).Sum(line => line.Quantity),
            // A reduction is of everything that was left on the line, so one price holds for all of the rest.
            invoiceLine.UnitPrice - ofThisLine.Where(line => line.Kind == CreditKind.Price).Sum(line => line.UnitPrice),
            invoiceLine.Shipments
                .OrderByDescending(shipment => shipment.ShippedAt).ThenByDescending(shipment => shipment.ShipmentId)
                .Select(shipment => new ChargedShipment(
                    shipment.ShipmentId, shipment.ShipmentNo, shipment.ShippedAt, shipment.Quantity - givenBack[shipment.ShipmentId].Sum()))
                .Where(shipment => shipment.Quantity > 0)
                .ToList());
    }

    /// <summary>
    /// Divides a credited quantity over the shipments, the newest first: the opposite of an invoice, which charges the
    /// oldest first (<see cref="ShipmentAllocation"/>). The caller has checked it against <see cref="Quantity"/>.
    /// </summary>
    public IReadOnlyList<ChargedShipment> GiveBack(decimal quantity)
    {
        var givenBack = new List<ChargedShipment>();
        var left = quantity;
        foreach (var shipment in Shipments)
        {
            var taken = Math.Min(left, shipment.Quantity);
            left -= taken;
            if (taken > 0)
            {
                givenBack.Add(shipment with { Quantity = taken });
            }
        }

        return left == 0
            ? givenBack
            : throw new InvalidOperationException($"Invoice line {InvoiceLine.Id} is credited {left} more than it charges (BR-31).");
    }
}
