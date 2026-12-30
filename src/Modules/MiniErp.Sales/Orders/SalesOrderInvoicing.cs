using Microsoft.EntityFrameworkCore;
using MiniErp.Catalog.Contracts;
using MiniErp.Platform.Database;
using MiniErp.Sales.Contracts;

namespace MiniErp.Sales.Orders;

internal sealed class SalesOrderInvoicing(SalesDbContext db, CrossModuleTransaction transaction, ICatalogItems catalogItems) : ISalesOrderInvoicing
{
    public async Task<OrderToInvoice?> FindAsync(Guid orderId, CancellationToken cancellationToken)
    {
        var order = await db.SalesOrders.AsNoTracking().Include(o => o.Lines).SingleOrDefaultAsync(o => o.Id == orderId, cancellationToken);
        if (order is null)
        {
            return null;
        }

        // A shipment or a reversal posted after the order was read is not a problem: it also changed the order's version, so
        // TryInvoiceAsync refuses.
        var shipments = await db.Shipments.AsNoTracking()
            .Include(s => s.Lines)
            .Where(s => s.SalesOrderId == orderId)
            .OrderBy(s => s.PostedAt).ThenBy(s => s.Id)
            .ToListAsync(cancellationToken);

        var reversed = await Shipments.ReversedQuantities.OfOrderAsync(db, orderId, cancellationToken);

        // Lines from before a rule existed (BR-23, BR-25). They are shipped, so nobody can remove them and add them again.
        var incompleteItemIds = order.Lines.Where(IsIncomplete).Select(line => line.ItemId).ToList();
        var items = incompleteItemIds.Count == 0
            ? new Dictionary<Guid, CatalogItem>()
            : await catalogItems.FindAsync(incompleteItemIds, cancellationToken);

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
                    VatExemptionOf(line, items),
                    UnitOf(line, items),
                    line.QuantityToInvoice,
                    ShippedOf(line, shipments, reversed)))
                .ToList());
    }

    public async Task<bool> TryInvoiceAsync(
        OrderToInvoice toInvoice, IReadOnlyDictionary<Guid, decimal> quantities, CancellationToken cancellationToken)
    {
        await transaction.JoinAsync(db, cancellationToken);

        var order = await db.SalesOrders.Include(o => o.Lines).SingleAsync(o => o.Id == toInvoice.Id, cancellationToken);
        if (order.Version != toInvoice.Version)
        {
            return false;
        }

        // The order's row before its lines, as in every operation on an order (ADR-0016).
        order.Touch();
        await db.SaveChangesAsync(cancellationToken);
        foreach (var line in toInvoice.Lines.Where(line => quantities.ContainsKey(line.Id)))
        {
            order.Lines.Single(l => l.Id == line.Id).Complete(line.UnitOfMeasure, line.VatExemption);
        }

        order.Invoice(quantities);
        await db.SaveChangesAsync(cancellationToken);
        return true;
    }

    public async Task<bool> TryLockForCreditAsync(Guid orderId, uint expectedVersion, CancellationToken cancellationToken)
    {
        await transaction.JoinAsync(db, cancellationToken);

        var order = await db.SalesOrders.Include(o => o.Lines).SingleAsync(o => o.Id == orderId, cancellationToken);
        if (order.Version != expectedVersion)
        {
            return false;
        }

        // The order's row before its lines, as in every operation on an order (ADR-0016). The changed row is what makes
        // two credit memos of one invoice wait for each other.
        order.Touch();
        await db.SaveChangesAsync(cancellationToken);
        return true;
    }

    public async Task CreditAsync(Guid orderId, IReadOnlyDictionary<Guid, decimal> quantities, CancellationToken cancellationToken)
    {
        await transaction.JoinAsync(db, cancellationToken);

        var order = await db.SalesOrders.Include(o => o.Lines).SingleAsync(o => o.Id == orderId, cancellationToken);
        order.Credit(quantities);
        await db.SaveChangesAsync(cancellationToken);
    }

    private static bool IsIncomplete(SalesOrderLine line) =>
        line.UnitOfMeasureCode is null || (line.VatPercent == 0 && line.VatExemptionCategory is null);

    /// <summary>
    /// A line without a reason gets the item's. A line with one keeps it and gets only its category, and only while the
    /// item still has the same reason.
    /// </summary>
    private static OrderLineVatExemption? VatExemptionOf(SalesOrderLine line, IReadOnlyDictionary<Guid, CatalogItem> items)
    {
        if (line.VatPercent != 0)
        {
            return null;
        }

        var ofItem = items.GetValueOrDefault(line.ItemId)?.VatExemption;
        if (line.VatExemptionCode is null)
        {
            return ofItem is null ? null : new OrderLineVatExemption(ofItem.Code, ofItem.Category, ofItem.TextSr, ofItem.TextEn);
        }

        var category = line.VatExemptionCategory ?? (ofItem?.Code == line.VatExemptionCode ? ofItem.Category : null);
        return new OrderLineVatExemption(line.VatExemptionCode, category, line.VatExemptionTextSr!, line.VatExemptionTextEn!);
    }

    private static OrderLineUnitOfMeasure? UnitOf(SalesOrderLine line, IReadOnlyDictionary<Guid, CatalogItem> items)
    {
        if (line.UnitOfMeasureCode is not null)
        {
            return new OrderLineUnitOfMeasure(line.UnitOfMeasureCode, line.UnitOfMeasureOfficialCode!);
        }

        return items.GetValueOrDefault(line.ItemId)?.UnitOfMeasure is { } unit ? new OrderLineUnitOfMeasure(unit.Code, unit.OfficialCode) : null;
    }

    /// <summary>What the shipments took of the line, and how much of it came back (BR-35).</summary>
    private static List<ShippedQuantity> ShippedOf(
        SalesOrderLine line, List<Shipments.PostedShipment> shipments, Dictionary<Guid, decimal> reversed) =>
        shipments
            .SelectMany(shipment => shipment.Lines
                .Where(shipped => shipped.SalesOrderLineId == line.Id)
                .Select(shipped => (Line: shipped, Reversed: reversed.GetValueOrDefault(shipped.Id)))
                .Select(shipped => new ShippedQuantity(
                    shipment.Id, shipment.No, shipment.PostedAt, shipped.Line.Quantity - shipped.Reversed, shipped.Reversed)))
            .ToList();
}
