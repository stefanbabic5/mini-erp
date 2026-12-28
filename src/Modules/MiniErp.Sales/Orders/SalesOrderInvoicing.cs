using Microsoft.EntityFrameworkCore;
using MiniErp.Platform.Database;
using MiniErp.Sales.Contracts;

namespace MiniErp.Sales.Orders;

internal sealed class SalesOrderInvoicing(SalesDbContext db, CrossModuleTransaction transaction) : ISalesOrderInvoicing
{
    public async Task<OrderToInvoice?> FindAsync(Guid orderId, CancellationToken cancellationToken)
    {
        var order = await db.SalesOrders.AsNoTracking().Include(o => o.Lines).SingleOrDefaultAsync(o => o.Id == orderId, cancellationToken);
        if (order is null)
        {
            return null;
        }

        // A shipment posted after the order was read is not a problem: it also changed the order's version, so
        // TryInvoiceAsync refuses.
        var shipments = await db.Shipments.AsNoTracking()
            .Include(s => s.Lines)
            .Where(s => s.SalesOrderId == orderId)
            .OrderBy(s => s.PostedAt).ThenBy(s => s.Id)
            .ToListAsync(cancellationToken);

        return new OrderToInvoice(
            order.Id,
            order.No,
            order.Version,
            order.CustomerId,
            order.CustomerName,
            order.CustomerTaxId,
            order.CustomerRegistrationNo,
            order.CustomerAddress,
            order.CustomerPostalCode,
            order.CustomerCity,
            order.CustomerLanguage,
            order.PaymentTermsCode,
            order.PaymentDueDays,
            order.Lines
                .OrderBy(line => line.LineNo)
                .Select(line => new OrderLineToInvoice(
                    line.Id,
                    line.LineNo,
                    line.ItemId,
                    line.Sku,
                    line.ItemName,
                    line.UnitPrice,
                    line.VatRate,
                    line.VatPercent,
                    line.VatExemptionCode is null
                        ? null
                        : new OrderLineVatExemption(line.VatExemptionCode, line.VatExemptionTextSr!, line.VatExemptionTextEn!),
                    line.QuantityToInvoice,
                    ShippedOf(line, shipments)))
                .ToList());
    }

    public async Task<bool> TryInvoiceAsync(
        Guid orderId, uint version, IReadOnlyDictionary<Guid, decimal> quantities, CancellationToken cancellationToken)
    {
        await transaction.JoinAsync(db, cancellationToken);

        var order = await db.SalesOrders.Include(o => o.Lines).SingleAsync(o => o.Id == orderId, cancellationToken);
        if (order.Version != version)
        {
            return false;
        }

        // The order's row before its lines, as in every operation on an order (ADR-0016).
        order.Touch();
        await db.SaveChangesAsync(cancellationToken);
        order.Invoice(quantities);
        await db.SaveChangesAsync(cancellationToken);
        return true;
    }

    private static List<ShippedQuantity> ShippedOf(SalesOrderLine line, List<Shipments.PostedShipment> shipments) =>
        shipments
            .SelectMany(shipment => shipment.Lines
                .Where(shipped => shipped.SalesOrderLineId == line.Id)
                .Select(shipped => new ShippedQuantity(shipment.Id, shipment.No, shipment.PostedAt, shipped.Quantity)))
            .ToList();
}
