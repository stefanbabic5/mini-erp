using Microsoft.EntityFrameworkCore;
using MiniErp.Inventory.Contracts;
using MiniErp.Inventory.Ledger;
using MiniErp.Inventory.Reservations;
using MiniErp.Platform.Database;

namespace MiniErp.Inventory.Shipments;

/// <summary>Inventory's implementation of <see cref="IStockShipments"/>, on top of its own DbContext and tenant filter.</summary>
internal sealed class StockShipments(InventoryDbContext db, CrossModuleTransaction transaction) : IStockShipments
{
    /// <summary>The document type on the ledger entries. The document itself lives in Sales.</summary>
    private const string DocumentType = "Shipment";

    private const string ReversalDocumentType = "ShipmentReversal";

    public async Task PostAsync(StockShipment shipment, CancellationToken cancellationToken)
    {
        await transaction.JoinAsync(db, cancellationToken);

        var lineIds = shipment.Lines.Select(line => line.SalesOrderLineId).ToList();
        var reservations = await db.Reservations
            .Where(reservation => lineIds.Contains(reservation.SalesOrderLineId))
            .ToDictionaryAsync(reservation => reservation.SalesOrderLineId, cancellationToken);

        var shipped = new List<(Guid WarehouseId, Guid ItemId, decimal Quantity)>();
        foreach (var line in shipment.Lines)
        {
            if (!reservations.TryGetValue(line.SalesOrderLineId, out var reservation) || reservation.Quantity < line.Quantity)
            {
                throw new InvalidOperationException(
                    $"Sales order line {line.SalesOrderLineId} ships {line.Quantity} but has {reservation?.Quantity ?? 0m} reserved (BR-04).");
            }

            shipped.Add((reservation.WarehouseId, reservation.ItemId, line.Quantity));
            db.LedgerEntries.Add(new InventoryLedgerEntry(
                reservation.ItemId, reservation.WarehouseId, LedgerEntryType.Shipment, -line.Quantity,
                DocumentType, shipment.DocumentNo, shipment.PostedAt, shipment.PostedBy));

            if (reservation.Quantity == line.Quantity)
            {
                db.Reservations.Remove(reservation);
            }
            else
            {
                reservation.Ship(line.Quantity);
            }
        }

        foreach (var warehouse in shipped.GroupBy(line => line.WarehouseId))
        {
            await StockBalances.ShipReservedAsync(
                db, warehouse.Key, warehouse.Select(line => (line.ItemId, line.Quantity)), cancellationToken);
        }

        // A balance changed since it was read above throws DbUpdateConcurrencyException; the cross-module
        // transaction then repeats the whole unit of work (ADR-0008).
        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task ReverseAsync(StockShipmentReversal reversal, CancellationToken cancellationToken)
    {
        await transaction.JoinAsync(db, cancellationToken);

        db.LedgerEntries.AddRange(reversal.Lines.Select(line => new InventoryLedgerEntry(
            line.ItemId, reversal.WarehouseId, LedgerEntryType.ShipmentReversal, line.Quantity,
            ReversalDocumentType, reversal.DocumentNo, reversal.PostedAt, reversal.PostedBy)));

        if (reversal.IsReservedAgain)
        {
            var lineIds = reversal.Lines.Select(line => line.SalesOrderLineId).ToList();
            var reservations = await db.Reservations
                .Where(reservation => lineIds.Contains(reservation.SalesOrderLineId))
                .ToDictionaryAsync(reservation => reservation.SalesOrderLineId, cancellationToken);
            foreach (var line in reversal.Lines)
            {
                if (reservations.TryGetValue(line.SalesOrderLineId, out var reservation))
                {
                    reservation.TakeBack(line.Quantity);
                }
                else
                {
                    db.Reservations.Add(new Reservation(line.ItemId, reversal.WarehouseId, line.SalesOrderLineId, line.Quantity));
                }
            }
        }

        await StockBalances.TakeBackAsync(
            db, reversal.WarehouseId, reversal.Lines.Select(line => (line.ItemId, line.Quantity)), reversal.IsReservedAgain, cancellationToken);

        // A concurrent change of a balance repeats the whole unit of work, as in PostAsync.
        await db.SaveChangesAsync(cancellationToken);
    }
}
