using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using MiniErp.Catalog.Contracts;
using MiniErp.Platform.Database;
using MiniErp.Platform.Http;
using MiniErp.Platform.Idempotency;
using MiniErp.Platform.Security;
using Npgsql;

namespace MiniErp.Sales.Orders;

/// <summary>
/// <c>/api/sales/orders/{id}/lines</c>: the lines of a draft order, changed one at a time. Each change
/// answers with the whole order and its new ETag, because the totals change with the line.
/// </summary>
internal static class SalesOrderLineEndpoints
{
    public static RouteGroupBuilder MapSalesOrderLineEndpoints(this RouteGroupBuilder sales)
    {
        var lines = sales.MapGroup("/orders/{id:guid}/lines");

        lines.MapPost("/", AddAsync)
            .RequireAuthorization(Permissions.OrdersWrite)
            .WithName("AddSalesOrderLine")
            .WithSummary("Adds a line to a draft order. Without a unit price it gets the item's price. Requires If-Match with the order's ETag.")
            .AcceptsIdempotencyKey();

        lines.MapPut("/{lineId:guid}", UpdateAsync)
            .RequireAuthorization(Permissions.OrdersWrite)
            .WithName("UpdateSalesOrderLine")
            .WithSummary("Changes the quantity and unit price of a line. For another item, remove the line and add a new one. Requires If-Match with the order's ETag.");

        lines.MapDelete("/{lineId:guid}", RemoveAsync)
            .RequireAuthorization(Permissions.OrdersWrite)
            .WithName("RemoveSalesOrderLine")
            .WithSummary("Removes a line from a draft order. Requires If-Match with the order's ETag.");

        return sales;
    }

    private static async Task<Results<Created<SalesOrderResponse>, NotFound, ValidationProblem, ProblemHttpResult>> AddAsync(
        Guid id,
        AddSalesOrderLineRequest request,
        SalesDbContext db,
        ICatalogItems catalogItems,
        CrossModuleTransaction transaction,
        IdempotentResponse idempotentResponse,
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

        var errors = SalesOrderLineValidation.Validate(request);
        if (errors.Count > 0)
        {
            return TypedResults.ValidationProblem(errors);
        }

        // Asked through Catalog's contract (ADR-0011). An unknown id and another tenant's id give the
        // same error (BR-13).
        var items = await catalogItems.FindAsync([request.ItemId!.Value], cancellationToken);
        if (!items.TryGetValue(request.ItemId.Value, out var item))
        {
            return TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["itemId"] = ["Item not found."] });
        }

        if (item.IsBlocked)
        {
            return SalesOrderProblems.Conflict("catalog.item_blocked", "The item is blocked.", "A blocked item cannot be added to an order (BR-11).");
        }

        if (draft.Lines.Any(line => line.ItemId == item.Id))
        {
            return SalesOrderProblems.Conflict("sales.item_already_on_order", "The item is already on the order.", "An item is on an order at most once (BR-18). Change the quantity of its line instead.");
        }

        if (draft.Lines.Count >= SalesOrder.MaxLines)
        {
            return SalesOrderProblems.Conflict("sales.too_many_lines", "The order is full.", $"An order has at most {SalesOrder.MaxLines} lines.");
        }

        Created<SalesOrderResponse> created = null!;
        var amountTooLarge = false;

        // One transaction for the line and the idempotency key (ADR-0015), from a fresh read: the checks above
        // still hold, because any change of the order's lines or status also changes its version.
        var outcome = await transaction.RunAsync(async () =>
        {
            amountTooLarge = false;
            await transaction.JoinAsync(db, cancellationToken);

            var order = await db.SalesOrders.Include(o => o.Lines).SingleAsync(o => o.Id == id, cancellationToken);
            if (order.Version != draft.Version)
            {
                return false;
            }

            amountTooLarge = !order.TryAddLine(item, request.Quantity!.Value, request.UnitPrice ?? item.UnitPrice);
            if (amountTooLarge || !await TrySaveAsync(db, cancellationToken))
            {
                return false;
            }

            ConcurrencyHeaders.SetETag(response, order.Version);
            created = TypedResults.Created($"/api/sales/orders/{order.Id}", SalesOrderResponse.From(order));
            await idempotentResponse.StoreAsync(created, cancellationToken);
            return true;
        }, cancellationToken);

        if (amountTooLarge)
        {
            return AmountTooLarge();
        }

        return outcome == CrossModuleOutcome.Committed ? created : ConcurrencyHeaders.PreconditionFailed();
    }

    private static async Task<Results<Ok<SalesOrderResponse>, NotFound, ValidationProblem, ProblemHttpResult>> UpdateAsync(
        Guid id,
        Guid lineId,
        UpdateSalesOrderLineRequest request,
        SalesDbContext db,
        HttpRequest httpRequest,
        HttpResponse response,
        CancellationToken cancellationToken)
    {
        var order = await db.SalesOrders.Include(o => o.Lines).SingleOrDefaultAsync(o => o.Id == id, cancellationToken);
        var line = order?.Lines.SingleOrDefault(l => l.Id == lineId);
        if (order is null || line is null)
        {
            return TypedResults.NotFound();
        }

        if (SalesOrderProblems.CheckDraft(httpRequest, order) is { } problem)
        {
            return problem;
        }

        var errors = SalesOrderLineValidation.Validate(request);
        if (errors.Count > 0)
        {
            return TypedResults.ValidationProblem(errors);
        }

        if (!order.TryChangeLine(line, request.Quantity!.Value, request.UnitPrice!.Value))
        {
            return AmountTooLarge();
        }

        if (!await TrySaveAsync(db, cancellationToken))
        {
            return ConcurrencyHeaders.PreconditionFailed();
        }

        ConcurrencyHeaders.SetETag(response, order.Version);
        return TypedResults.Ok(SalesOrderResponse.From(order));
    }

    private static async Task<Results<Ok<SalesOrderResponse>, NotFound, ProblemHttpResult>> RemoveAsync(
        Guid id,
        Guid lineId,
        SalesDbContext db,
        HttpRequest httpRequest,
        HttpResponse response,
        CancellationToken cancellationToken)
    {
        var order = await db.SalesOrders.Include(o => o.Lines).SingleOrDefaultAsync(o => o.Id == id, cancellationToken);
        var line = order?.Lines.SingleOrDefault(l => l.Id == lineId);
        if (order is null || line is null)
        {
            return TypedResults.NotFound();
        }

        if (SalesOrderProblems.CheckDraft(httpRequest, order) is { } problem)
        {
            return problem;
        }

        order.RemoveLine(line);

        if (!await TrySaveAsync(db, cancellationToken))
        {
            return ConcurrencyHeaders.PreconditionFailed();
        }

        ConcurrencyHeaders.SetETag(response, order.Version);
        return TypedResults.Ok(SalesOrderResponse.From(order));
    }

    /// <summary>
    /// Saves the line and the order's totals in one transaction. False when another request changed the
    /// order after our read. That shows in one of two ways: the order's row has a new version, or our new
    /// line has the number or the item of a line the other request added (a unique index refuses it). The
    /// handler has already checked both against the lines it read, so only a concurrent change can do that.
    /// </summary>
    private static async Task<bool> TrySaveAsync(SalesDbContext db, CancellationToken cancellationToken)
    {
        try
        {
            await db.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (DbUpdateConcurrencyException)
        {
            return false;
        }
        catch (DbUpdateException exception)
            when (exception.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            return false;
        }
    }

    private static ValidationProblem AmountTooLarge() =>
        TypedResults.ValidationProblem(new Dictionary<string, string[]>
        {
            ["quantity"] = ["The amount of the line or of the whole order is too large."],
        });
}
