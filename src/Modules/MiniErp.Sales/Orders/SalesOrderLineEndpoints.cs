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

        // An item entered before items had a reason. A new line has to be complete; an invoice completes only lines from before BR-23.
        if (item.VatPercent == 0 && item.VatExemption is null)
        {
            return SalesOrderProblems.Conflict(
                "sales.vat_exemption_reason_missing", "The item has no reason for its VAT exemption.",
                "Give the item a VAT exemption reason first; an invoice has to name it (BR-23).");
        }

        if (item.VatExemption is { Category: null })
        {
            return SalesOrderProblems.Conflict(
                "sales.vat_category_missing", "The item's VAT exemption reason has no VAT category.",
                $"Finance enters the category of reason {item.VatExemption.Code} first; an e-invoice has to name it (BR-23).");
        }

        // An item entered before items had a unit.
        if (item.UnitOfMeasure is null)
        {
            return SalesOrderProblems.Conflict(
                "sales.unit_of_measure_missing", "The item has no unit of measure.", "Give the item a unit of measure first; an invoice has to name it (BR-25).");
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

        var outcome = await ChangeOrderAsync(id, draft.Version, db, transaction, async order =>
        {
            amountTooLarge = !order.TryAddLine(item, request.Quantity!.Value, request.UnitPrice ?? item.UnitPrice);
            if (amountTooLarge)
            {
                return false;
            }

            await db.SaveChangesAsync(cancellationToken);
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
        CrossModuleTransaction transaction,
        HttpRequest httpRequest,
        HttpResponse response,
        CancellationToken cancellationToken)
    {
        var draft = await db.SalesOrders.AsNoTracking().Include(o => o.Lines).SingleOrDefaultAsync(o => o.Id == id, cancellationToken);
        if (draft is null || draft.Lines.All(line => line.Id != lineId))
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

        Ok<SalesOrderResponse> ok = null!;
        var amountTooLarge = false;

        var outcome = await ChangeOrderAsync(id, draft.Version, db, transaction, async order =>
        {
            var line = order.Lines.Single(l => l.Id == lineId);
            amountTooLarge = !order.TryChangeLine(line, request.Quantity!.Value, request.UnitPrice!.Value);
            if (amountTooLarge)
            {
                return false;
            }

            await db.SaveChangesAsync(cancellationToken);
            ConcurrencyHeaders.SetETag(response, order.Version);
            ok = TypedResults.Ok(SalesOrderResponse.From(order));
            return true;
        }, cancellationToken);

        if (amountTooLarge)
        {
            return AmountTooLarge();
        }

        return outcome == CrossModuleOutcome.Committed ? ok : ConcurrencyHeaders.PreconditionFailed();
    }

    private static async Task<Results<Ok<SalesOrderResponse>, NotFound, ProblemHttpResult>> RemoveAsync(
        Guid id,
        Guid lineId,
        SalesDbContext db,
        CrossModuleTransaction transaction,
        HttpRequest httpRequest,
        HttpResponse response,
        CancellationToken cancellationToken)
    {
        var draft = await db.SalesOrders.AsNoTracking().Include(o => o.Lines).SingleOrDefaultAsync(o => o.Id == id, cancellationToken);
        if (draft is null || draft.Lines.All(line => line.Id != lineId))
        {
            return TypedResults.NotFound();
        }

        if (SalesOrderProblems.CheckDraft(httpRequest, draft) is { } problem)
        {
            return problem;
        }

        // Its goods all came back, or the order would not be a draft (BR-35), but the posted shipment still names the line.
        // A draft cannot be shipped, so this stays true as long as the order has the version that is compared below.
        if (await db.Shipments.AnyAsync(shipment => shipment.Lines.Any(line => line.SalesOrderLineId == lineId), cancellationToken))
        {
            return SalesOrderProblems.Conflict(
                "sales.order_line_was_shipped", "The line was shipped before.",
                "A posted shipment names it, so it stays, also after its goods came back (BR-06). Change its quantity, or cancel the order.");
        }

        Ok<SalesOrderResponse> ok = null!;

        var outcome = await ChangeOrderAsync(id, draft.Version, db, transaction, async order =>
        {
            order.RemoveLine(order.Lines.Single(l => l.Id == lineId));
            await db.SaveChangesAsync(cancellationToken);
            ConcurrencyHeaders.SetETag(response, order.Version);
            ok = TypedResults.Ok(SalesOrderResponse.From(order));
            return true;
        }, cancellationToken);

        return outcome == CrossModuleOutcome.Committed ? ok : ConcurrencyHeaders.PreconditionFailed();
    }

    /// <summary>
    /// Runs a change of the order's lines in one transaction, on a fresh read of the version the caller has
    /// checked: the lines and the status are part of that version, so the caller's checks still hold. The
    /// order's row is saved before the lines, as in every operation on an order: two of them meet there, and
    /// the second finds a new version. Not committed means that someone changed the order, or that
    /// <paramref name="change"/> returned false.
    /// </summary>
    private static Task<CrossModuleOutcome> ChangeOrderAsync(
        Guid id,
        uint expectedVersion,
        SalesDbContext db,
        CrossModuleTransaction transaction,
        Func<SalesOrder, Task<bool>> change,
        CancellationToken cancellationToken) =>
        transaction.RunAsync(async () =>
        {
            await transaction.JoinAsync(db, cancellationToken);
            var order = await db.SalesOrders.Include(o => o.Lines).SingleAsync(o => o.Id == id, cancellationToken);
            if (order.Version != expectedVersion)
            {
                return false;
            }

            order.Touch();
            await db.SaveChangesAsync(cancellationToken);
            return await change(order);
        }, cancellationToken);

    private static ValidationProblem AmountTooLarge() =>
        TypedResults.ValidationProblem(new Dictionary<string, string[]>
        {
            ["quantity"] = ["The amount of the line or of the whole order is too large."],
        });
}
