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
}
