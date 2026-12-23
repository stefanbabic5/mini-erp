using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using MiniErp.Platform.Security;

namespace MiniErp.Inventory.Ledger;

internal sealed record BalanceResponse(Guid ItemId, Guid WarehouseId, decimal OnHand, decimal Reserved, decimal Available)
{
    public static BalanceResponse From(InventoryBalance balance) =>
        new(balance.ItemId, balance.WarehouseId, balance.OnHand, balance.Reserved, balance.Available);
}

internal sealed record BalancePage(IReadOnlyList<BalanceResponse> Balances, int Skip, int Take, int Total);

/// <summary><c>/api/inventory/balances</c>: stock levels per item and warehouse (everyone in a tenant may read them).</summary>
internal static class BalanceEndpoints
{
    private const int DefaultTake = 50;
    private const int MaxTake = 100;

    public static RouteGroupBuilder MapBalanceEndpoints(this RouteGroupBuilder inventory)
    {
        inventory.MapGet("/balances", ListAsync)
            .RequireAuthorization(Permissions.StockRead)
            .WithName("ListBalances")
            .WithSummary("Stock per item and warehouse; filter by warehouseId and itemId.");

        return inventory;
    }

    private static async Task<Ok<BalancePage>> ListAsync(
        InventoryDbContext db,
        Guid? warehouseId,
        Guid? itemId,
        int? skip,
        int? take,
        CancellationToken cancellationToken)
    {
        var offset = Math.Max(skip ?? 0, 0);
        var limit = Math.Clamp(take ?? DefaultTake, 1, MaxTake);

        var query = db.Balances.AsNoTracking();
        if (warehouseId is not null)
        {
            query = query.Where(balance => balance.WarehouseId == warehouseId);
        }

        if (itemId is not null)
        {
            query = query.Where(balance => balance.ItemId == itemId);
        }

        var total = await query.CountAsync(cancellationToken);
        var page = await query
            .OrderBy(balance => balance.WarehouseId)
            .ThenBy(balance => balance.ItemId)
            .Skip(offset)
            .Take(limit)
            .ToListAsync(cancellationToken);

        return TypedResults.Ok(new BalancePage(page.Select(BalanceResponse.From).ToList(), offset, limit, total));
    }
}
