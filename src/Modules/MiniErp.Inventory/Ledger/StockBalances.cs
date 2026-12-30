using Microsoft.EntityFrameworkCore;

namespace MiniErp.Inventory.Ledger;

/// <summary>An item whose stock in a warehouse is too low for what a document takes out (BR-03) or an order reserves (BR-02).</summary>
internal sealed record StockShortage(Guid ItemId, decimal Available, decimal Requested);

/// <summary>Updates the balance projection next to the ledger entries, in the caller's unit of work.</summary>
internal static class StockBalances
{
    /// <summary>
    /// Adds signed quantities (positive in, negative out) to the balances of one warehouse, creating a
    /// balance row the first time an item appears there. Lines of the same item are summed first.
    /// When an item would lose more than is available (<c>OnHand - Reserved</c>), nothing changes and
    /// the shortages are returned (BR-03). Rows are touched in item id order, so concurrent postings
    /// that share items cannot deadlock (ADR-0008).
    /// </summary>
    public static async Task<IReadOnlyList<StockShortage>> ApplyAsync(
        InventoryDbContext db,
        Guid warehouseId,
        IEnumerable<(Guid ItemId, decimal Quantity)> quantities,
        CancellationToken cancellationToken)
    {
        var totals = quantities
            .GroupBy(entry => entry.ItemId)
            .Select(group => (ItemId: group.Key, Quantity: group.Sum(entry => entry.Quantity)))
            .OrderBy(entry => entry.ItemId)
            .ToList();
        var itemIds = totals.Select(entry => entry.ItemId).ToList();

        var existing = await db.Balances
            .Where(balance => balance.WarehouseId == warehouseId && itemIds.Contains(balance.ItemId))
            .ToDictionaryAsync(balance => balance.ItemId, cancellationToken);

        var shortages = totals
            .Where(total => total.Quantity < 0)
            .Select(total => new StockShortage(
                total.ItemId,
                existing.TryGetValue(total.ItemId, out var balance) ? balance.Available : 0m,
                -total.Quantity))
            .Where(shortage => shortage.Requested > shortage.Available)
            .ToList();
        if (shortages.Count > 0)
        {
            return shortages;
        }

        foreach (var (itemId, quantity) in totals)
        {
            if (!existing.TryGetValue(itemId, out var balance))
            {
                balance = new InventoryBalance(itemId, warehouseId);
                db.Balances.Add(balance);
            }

            balance.Apply(quantity);
        }

        return [];
    }

    /// <summary>
    /// Reserves positive quantities in one warehouse (BR-02). Lines of the same item are summed first.
    /// When an item has less available than asked for, nothing changes and the shortages are returned.
    /// Concurrent changes and deadlocks: as in <see cref="ApplyAsync"/>.
    /// </summary>
    public static async Task<IReadOnlyList<StockShortage>> ReserveAsync(
        InventoryDbContext db,
        Guid warehouseId,
        IEnumerable<(Guid ItemId, decimal Quantity)> quantities,
        CancellationToken cancellationToken)
    {
        var totals = quantities
            .GroupBy(entry => entry.ItemId)
            .Select(group => (ItemId: group.Key, Quantity: group.Sum(entry => entry.Quantity)))
            .OrderBy(entry => entry.ItemId)
            .ToList();
        var itemIds = totals.Select(entry => entry.ItemId).ToList();

        var balances = await db.Balances
            .Where(balance => balance.WarehouseId == warehouseId && itemIds.Contains(balance.ItemId))
            .ToDictionaryAsync(balance => balance.ItemId, cancellationToken);

        // An item that was never received has no balance row, so nothing of it is available.
        var shortages = totals
            .Select(total => new StockShortage(
                total.ItemId,
                balances.TryGetValue(total.ItemId, out var balance) ? balance.Available : 0m,
                total.Quantity))
            .Where(shortage => shortage.Requested > shortage.Available)
            .ToList();
        if (shortages.Count > 0)
        {
            return shortages;
        }

        foreach (var (itemId, quantity) in totals)
        {
            balances[itemId].Reserve(quantity);
        }

        return [];
    }

    /// <summary>
    /// Makes reserved quantities in one warehouse available again: the opposite of <see cref="ReserveAsync"/>.
    /// </summary>
    public static Task UnreserveAsync(
        InventoryDbContext db,
        Guid warehouseId,
        IEnumerable<(Guid ItemId, decimal Quantity)> quantities,
        CancellationToken cancellationToken) =>
        ChangeReservedAsync(db, warehouseId, quantities, (balance, quantity) => balance.Unreserve(quantity), cancellationToken);

    /// <summary>Takes reserved quantities out of one warehouse: both what is on hand and what is reserved go down.</summary>
    public static Task ShipReservedAsync(
        InventoryDbContext db,
        Guid warehouseId,
        IEnumerable<(Guid ItemId, decimal Quantity)> quantities,
        CancellationToken cancellationToken) =>
        ChangeReservedAsync(db, warehouseId, quantities, (balance, quantity) => balance.ShipReserved(quantity), cancellationToken);

    /// <summary>Takes shipped quantities back into one warehouse, reserved again or available (BR-35).</summary>
    public static Task TakeBackAsync(
        InventoryDbContext db,
        Guid warehouseId,
        IEnumerable<(Guid ItemId, decimal Quantity)> quantities,
        bool areReserved,
        CancellationToken cancellationToken) =>
        ChangeReservedAsync(db, warehouseId, quantities, (balance, quantity) => balance.TakeBack(quantity, areReserved), cancellationToken);

    /// <summary>
    /// Lines of the same item are summed first. The quantities come from reservations, or were shipped from one, so every
    /// item has a balance row.
    /// </summary>
    private static async Task ChangeReservedAsync(
        InventoryDbContext db,
        Guid warehouseId,
        IEnumerable<(Guid ItemId, decimal Quantity)> quantities,
        Action<InventoryBalance, decimal> change,
        CancellationToken cancellationToken)
    {
        var totals = quantities
            .GroupBy(entry => entry.ItemId)
            .Select(group => (ItemId: group.Key, Quantity: group.Sum(entry => entry.Quantity)))
            .OrderBy(entry => entry.ItemId)
            .ToList();
        var itemIds = totals.Select(entry => entry.ItemId).ToList();

        var balances = await db.Balances
            .Where(balance => balance.WarehouseId == warehouseId && itemIds.Contains(balance.ItemId))
            .ToDictionaryAsync(balance => balance.ItemId, cancellationToken);

        foreach (var (itemId, quantity) in totals)
        {
            change(balances[itemId], quantity);
        }
    }
}
