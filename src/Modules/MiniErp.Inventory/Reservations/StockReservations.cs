using Microsoft.EntityFrameworkCore;
using MiniErp.Inventory.Contracts;
using MiniErp.Inventory.Ledger;
using MiniErp.Platform.Database;

namespace MiniErp.Inventory.Reservations;

/// <summary>Inventory's implementation of <see cref="IStockReservations"/>, on top of its own DbContext and tenant filter.</summary>
internal sealed class StockReservations(InventoryDbContext db, CrossModuleTransaction transaction) : IStockReservations
{
    public async Task<IReadOnlyList<StockReservationShortage>> ReserveAsync(
        Guid warehouseId, IReadOnlyCollection<StockReservationLine> lines, CancellationToken cancellationToken)
    {
        await transaction.JoinAsync(db, cancellationToken);

        var shortages = await StockBalances.ReserveAsync(
            db, warehouseId, lines.Select(line => (line.ItemId, line.Quantity)), cancellationToken);
        if (shortages.Count > 0)
        {
            return shortages
                .Select(shortage => new StockReservationShortage(shortage.ItemId, shortage.Available, shortage.Requested))
                .ToList();
        }

        db.Reservations.AddRange(lines.Select(
            line => new Reservation(line.ItemId, warehouseId, line.SalesOrderLineId, line.Quantity)));

        // A balance changed since it was read above throws DbUpdateConcurrencyException; the cross-module
        // transaction then repeats the whole unit of work (ADR-0008).
        await db.SaveChangesAsync(cancellationToken);
        return [];
    }

    public async Task RemoveAsync(IReadOnlyCollection<Guid> salesOrderLineIds, CancellationToken cancellationToken)
    {
        await transaction.JoinAsync(db, cancellationToken);

        var reservations = await db.Reservations
            .Where(reservation => salesOrderLineIds.Contains(reservation.SalesOrderLineId))
            .ToListAsync(cancellationToken);

        foreach (var warehouse in reservations.GroupBy(reservation => reservation.WarehouseId))
        {
            await StockBalances.UnreserveAsync(
                db, warehouse.Key, warehouse.Select(reservation => (reservation.ItemId, reservation.Quantity)), cancellationToken);
        }

        db.Reservations.RemoveRange(reservations);

        // A concurrent change of a balance repeats the whole unit of work, as in ReserveAsync.
        await db.SaveChangesAsync(cancellationToken);
    }
}
