using Microsoft.EntityFrameworkCore;
using MiniErp.Invoicing.Contracts;
using MiniErp.Platform.Database;

namespace MiniErp.Invoicing.Invoices;

/// <summary>Invoicing's implementation of <see cref="IInvoicedShipments"/>, on top of its own DbContext and tenant filter.</summary>
internal sealed class InvoicedShipments(InvoicingDbContext db, CrossModuleTransaction transaction) : IInvoicedShipments
{
    public async Task<IReadOnlyDictionary<Guid, decimal>> QuantitiesAsync(Guid shipmentId, CancellationToken cancellationToken)
    {
        await transaction.JoinAsync(db, cancellationToken);

        var quantities = await db.Invoices
            .SelectMany(invoice => invoice.Lines)
            .SelectMany(line => line.Shipments, (line, shipment) => new { line.SalesOrderLineId, shipment.ShipmentId, shipment.Quantity })
            .Where(charged => charged.ShipmentId == shipmentId)
            .GroupBy(charged => charged.SalesOrderLineId)
            .Select(charged => new { SalesOrderLineId = charged.Key, Quantity = charged.Sum(row => row.Quantity) })
            .ToDictionaryAsync(charged => charged.SalesOrderLineId, charged => charged.Quantity, cancellationToken);

        // Every posted credit memo counts, also one that SEF does not have yet: whether the goods are back does not depend on SEF.
        var credited = await db.CreditMemos
            .SelectMany(memo => memo.Lines)
            .SelectMany(line => line.Shipments, (line, shipment) => new { line.SalesOrderLineId, shipment.ShipmentId, shipment.Quantity })
            .Where(shipment => shipment.ShipmentId == shipmentId)
            .ToListAsync(cancellationToken);
        foreach (var shipment in credited)
        {
            quantities[shipment.SalesOrderLineId] -= shipment.Quantity;
        }

        return quantities;
    }
}
