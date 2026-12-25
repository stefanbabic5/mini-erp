using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using MiniErp.Catalog.Contracts;
using MiniErp.Inventory.Contracts;
using MiniErp.Platform.Database;
using MiniErp.Platform.Http;
using MiniErp.Platform.Security;

namespace MiniErp.Sales.Orders;

/// <summary>
/// <c>/api/sales/orders/{id}/release</c>, <c>/reopen</c> and <c>/cancel</c>: the actions that move an order through its life (specification
/// §5). They change stock too, so they run in one transaction across Sales and Inventory (ADR-0013).
/// </summary>
internal static class SalesOrderActionEndpoints
{
    public static RouteGroupBuilder MapSalesOrderActionEndpoints(this RouteGroupBuilder sales)
    {
        var order = sales.MapGroup("/orders/{id:guid}");

        order.MapPost("/release", ReleaseAsync)
            .RequireAuthorization(Permissions.OrdersWrite)
            .WithName("ReleaseSalesOrder")
            .WithSummary("Releases a draft order and reserves the quantity of every line, all or nothing. Requires If-Match with the order's ETag.");

        order.MapPost("/reopen", ReopenAsync)
            .RequireAuthorization(Permissions.OrdersWrite)
            .WithName("ReopenSalesOrder")
            .WithSummary("Turns a released order back into a draft and removes its reservations. Requires If-Match with the order's ETag.");

        order.MapPost("/cancel", CancelAsync)
            .RequireAuthorization(Permissions.OrdersWrite)
            .WithName("CancelSalesOrder")
            .WithSummary("Cancels a draft or released order for good and removes its reservations. Requires If-Match with the order's ETag.");

        return sales;
    }

    private static async Task<Results<Ok<SalesOrderResponse>, NotFound, ProblemHttpResult>> ReleaseAsync(
        Guid id,
        SalesDbContext db,
        CrossModuleTransaction transaction,
        IStockReservations reservations,
        IInventoryWarehouses warehouses,
        ICatalogItems catalogItems,
        ITenantContext tenant,
        HttpRequest httpRequest,
        HttpResponse response,
        CancellationToken cancellationToken)
    {
        var draft = await db.SalesOrders.AsNoTracking().Include(o => o.Lines).SingleOrDefaultAsync(o => o.Id == id, cancellationToken);
        if (draft is null)
        {
            return TypedResults.NotFound();
        }

        if (SalesOrderProblems.CheckDraft(httpRequest, draft) is { } problem)
        {
            return problem;
        }

        if (draft.Lines.Count == 0)
        {
            return SalesOrderProblems.Conflict("sales.order_has_no_lines", "The order has no lines.", "Only an order with lines can be released.");
        }

        SalesOrder order = null!;
        ProblemHttpResult? blocker = null;
        IReadOnlyList<StockReservationShortage> shortages = [];

        // Runs again from a fresh read when another transaction changed the same rows (ADR-0008).
        var outcome = await transaction.RunAsync(async () =>
        {
            shortages = [];
            blocker = null;
            await transaction.JoinAsync(db, cancellationToken);

            order = await db.SalesOrders.Include(o => o.Lines).SingleAsync(o => o.Id == id, cancellationToken);
            if (order.Version != draft.Version)
            {
                return false;
            }

            blocker = await LockAndFindBlockerAsync(order, db, tenant, warehouses, catalogItems, cancellationToken);
            if (blocker is not null)
            {
                return false;
            }

            // The order is saved before the stock, so two releases of one order meet at the order's row:
            // the second waits there, and then finds a new version.
            order.Release();
            await db.SaveChangesAsync(cancellationToken);

            shortages = await reservations.ReserveAsync(
                order.WarehouseId,
                order.Lines.Select(line => new StockReservationLine(line.Id, line.ItemId, line.Quantity)).ToList(),
                cancellationToken);
            return shortages.Count == 0;
        }, cancellationToken);

        if (outcome == CrossModuleOutcome.Conflict)
        {
            return SalesOrderProblems.ConcurrentStockUpdate();
        }

        if (outcome == CrossModuleOutcome.Refused)
        {
            if (blocker is not null)
            {
                return blocker;
            }

            // Without a blocker or shortages the only reason to refuse is that someone changed the order after our first read.
            return shortages.Count > 0 ? SalesOrderProblems.InsufficientStock(shortages) : ConcurrencyHeaders.PreconditionFailed();
        }

        ConcurrencyHeaders.SetETag(response, order.Version);
        return TypedResults.Ok(SalesOrderResponse.From(order));
    }

    private static Task<Results<Ok<SalesOrderResponse>, NotFound, ProblemHttpResult>> ReopenAsync(
        Guid id,
        SalesDbContext db,
        CrossModuleTransaction transaction,
        IStockReservations reservations,
        HttpRequest httpRequest,
        HttpResponse response,
        CancellationToken cancellationToken) =>
        GiveStockBackAsync(
            id,
            order => order.Status == SalesOrderStatus.Released
                ? null
                : SalesOrderProblems.Conflict("sales.order_not_released", "The order is not released.", $"The order is {order.Status}; only a released order can be reopened."),
            order => order.Reopen(),
            db, transaction, reservations, httpRequest, response, cancellationToken);

    private static Task<Results<Ok<SalesOrderResponse>, NotFound, ProblemHttpResult>> CancelAsync(
        Guid id,
        SalesDbContext db,
        CrossModuleTransaction transaction,
        IStockReservations reservations,
        HttpRequest httpRequest,
        HttpResponse response,
        CancellationToken cancellationToken) =>
        GiveStockBackAsync(
            id,
            order => order.Status is SalesOrderStatus.Draft or SalesOrderStatus.Released
                ? null
                : SalesOrderProblems.Conflict("sales.order_cannot_be_cancelled", "The order cannot be cancelled.", $"The order is {order.Status}; only a draft or a released order can be cancelled."),
            order => order.Cancel(),
            db, transaction, reservations, httpRequest, response, cancellationToken);

    /// <summary>
    /// What reopen and cancel share: change the status and remove the order's reservations, in one
    /// transaction (ADR-0013). Nothing blocked stops them, because they take back business, not add it
    /// (BR-11, BR-17). A draft has no reservations, so cancelling one changes only the order.
    /// </summary>
    private static async Task<Results<Ok<SalesOrderResponse>, NotFound, ProblemHttpResult>> GiveStockBackAsync(
        Guid id,
        Func<SalesOrder, ProblemHttpResult?> checkStatus,
        Action<SalesOrder> changeStatus,
        SalesDbContext db,
        CrossModuleTransaction transaction,
        IStockReservations reservations,
        HttpRequest httpRequest,
        HttpResponse response,
        CancellationToken cancellationToken)
    {
        var current = await db.SalesOrders.AsNoTracking().SingleOrDefaultAsync(o => o.Id == id, cancellationToken);
        if (current is null)
        {
            return TypedResults.NotFound();
        }

        if ((SalesOrderProblems.CheckVersion(httpRequest, current) ?? checkStatus(current)) is { } problem)
        {
            return problem;
        }

        SalesOrder order = null!;

        // The same steps as in a release: the order's row first, then the stock, all from a fresh read.
        var outcome = await transaction.RunAsync(async () =>
        {
            await transaction.JoinAsync(db, cancellationToken);

            order = await db.SalesOrders.Include(o => o.Lines).SingleAsync(o => o.Id == id, cancellationToken);
            if (order.Version != current.Version)
            {
                return false;
            }

            changeStatus(order);
            await db.SaveChangesAsync(cancellationToken);
            await reservations.RemoveAsync(order.Lines.Select(line => line.Id).ToList(), cancellationToken);
            return true;
        }, cancellationToken);

        if (outcome == CrossModuleOutcome.Conflict)
        {
            return SalesOrderProblems.ConcurrentStockUpdate();
        }

        if (outcome == CrossModuleOutcome.Refused)
        {
            // Someone changed the order after our first read.
            return ConcurrencyHeaders.PreconditionFailed();
        }

        ConcurrencyHeaders.SetETag(response, order.Version);
        return TypedResults.Ok(SalesOrderResponse.From(order));
    }

    /// <summary>
    /// The first customer, warehouse or item that was blocked after it got on the draft (BR-11, BR-17), as a
    /// problem, or null. All of them stay locked until the transaction ends, so none can be blocked between
    /// this check and the commit (ADR-0014).
    /// </summary>
    private static async Task<ProblemHttpResult?> LockAndFindBlockerAsync(
        SalesOrder order,
        SalesDbContext db,
        ITenantContext tenant,
        IInventoryWarehouses warehouses,
        ICatalogItems catalogItems,
        CancellationToken cancellationToken)
    {
        // Raw SQL, because EF Core cannot express a row lock; it names the tenant itself (ADR-0003).
        var customer = await db.Customers
            .FromSql($"SELECT *, xmin FROM sales.customers WHERE tenant_id = {tenant.TenantId} AND id = {order.CustomerId} FOR SHARE")
            .AsNoTracking()
            .SingleAsync(cancellationToken);
        if (customer.IsBlocked)
        {
            return SalesOrderProblems.Conflict("sales.customer_blocked", "The customer is blocked.", "Orders of a blocked customer cannot be released (BR-11).");
        }

        var warehouse = await warehouses.FindAndLockAsync(order.WarehouseId, cancellationToken);
        if (warehouse is not { IsBlocked: false })
        {
            return SalesOrderProblems.Conflict("inventory.warehouse_blocked", "The warehouse is blocked.", "Orders from a blocked warehouse cannot be released (BR-17).");
        }

        var items = await catalogItems.FindAndLockAsync(order.Lines.Select(line => line.ItemId).ToList(), cancellationToken);
        var blockedSkus = order.Lines
            .Where(line => items.TryGetValue(line.ItemId, out var item) && item.IsBlocked)
            .Select(line => line.Sku)
            .ToList();
        return blockedSkus.Count == 0
            ? null
            : SalesOrderProblems.Conflict(
                "catalog.item_blocked",
                "An item on the order is blocked.",
                $"An order with a blocked item cannot be released (BR-11): {string.Join(", ", blockedSkus)}.");
    }
}
