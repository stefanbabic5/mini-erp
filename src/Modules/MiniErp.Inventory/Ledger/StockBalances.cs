using Microsoft.EntityFrameworkCore;

namespace MiniErp.Inventory.Ledger;

/// <summary>Updates the balance projection next to the ledger entries, in the caller's unit of work.</summary>
internal static class StockBalances
{
    /// <summary>
    /// Adds received quantities to the balances of one warehouse, creating a balance row the first
    /// time an item arrives there. Rows are touched in item id order, so concurrent postings that
    /// share items cannot deadlock (ADR-0008).
    /// </summary>
    public static async Task ReceiveAsync(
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

        foreach (var (itemId, quantity) in totals)
        {
            if (!existing.TryGetValue(itemId, out var balance))
            {
                balance = new InventoryBalance(itemId, warehouseId);
                db.Balances.Add(balance);
            }

            balance.Receive(quantity);
        }
    }
}
