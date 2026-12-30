using System.Security.Claims;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using MiniErp.Inventory.Contracts;
using MiniErp.Platform.Database;
using MiniErp.Platform.Http;
using MiniErp.Platform.Idempotency;
using MiniErp.Platform.Numbering;
using MiniErp.Platform.Security;
using MiniErp.Sales.Customers;
using MiniErp.Sales.Orders;

namespace MiniErp.Sales.Shipments;

/// <summary>
/// <c>POST /api/sales/orders/{id}/shipments</c> posts a shipment of a released order and
/// <c>GET /api/sales/shipments/{id}</c> reads one. Posting changes the order and the stock, so it runs in
/// one transaction across Sales and Inventory (ADR-0013).
/// </summary>
internal static class ShipmentEndpoints
{
    public static RouteGroupBuilder MapShipmentEndpoints(this RouteGroupBuilder sales)
    {
        sales.MapPost("/orders/{id:guid}/shipments", PostAsync)
            .RequireAuthorization(Permissions.ShipmentsWrite)
            .WithName("PostShipment")
            .WithSummary("Ships the listed quantities of a released order; what is left stays reserved. Requires If-Match with the order's ETag.")
            .AcceptsIdempotencyKey();

        sales.MapGet("/shipments/{id:guid}", GetAsync)
            .RequireAuthorization(Permissions.OrdersRead)
            .WithName("GetShipment")
            .WithSummary("One posted shipment with its lines and how much of each came back.");

        return sales;
    }

    private static async Task<Results<Ok<ShipmentResponse>, NotFound>> GetAsync(
        Guid id,
        SalesDbContext db,
        CancellationToken cancellationToken)
    {
        var shipment = await db.Shipments.AsNoTracking().Include(s => s.Lines).SingleOrDefaultAsync(s => s.Id == id, cancellationToken);
        return shipment is null
            ? TypedResults.NotFound()
            : TypedResults.Ok(ShipmentResponse.From(shipment, await ReversedQuantities.OfShipmentAsync(db, id, cancellationToken)));
    }

    private static async Task<Results<Created<ShipmentResponse>, NotFound, ValidationProblem, ProblemHttpResult>> PostAsync(
        Guid id,
        PostShipmentRequest request,
        SalesDbContext db,
        CrossModuleTransaction transaction,
        IdempotentResponse idempotentResponse,
        IStockShipments stock,
        INumberSeriesService numberSeries,
        ITenantContext tenant,
        ClaimsPrincipal user,
        HttpRequest httpRequest,
        CancellationToken cancellationToken)
    {
        var current = await db.SalesOrders.AsNoTracking().Include(o => o.Lines).SingleOrDefaultAsync(o => o.Id == id, cancellationToken);
        if (current is null)
        {
            return TypedResults.NotFound();
        }

        if (SalesOrderProblems.CheckVersion(httpRequest, current) is { } problem)
        {
            return problem;
        }

        if (current.Status is not (SalesOrderStatus.Released or SalesOrderStatus.PartiallyShipped))
        {
            return SalesOrderProblems.Conflict(
                "sales.order_cannot_be_shipped",
                "The order cannot be shipped.",
                $"The order is {current.Status}; only a released or partially shipped order can be shipped.");
        }

        var errors = ShipmentValidation.Validate(request, current);
        if (errors.Count > 0)
        {
            return TypedResults.ValidationProblem(errors);
        }

        var quantities = request.Lines!.ToDictionary(line => line!.SalesOrderLineId!.Value, line => line!.Quantity!.Value);

        // Checked on the first read only: any change of the order's lines also changes its version, which is
        // compared again in the transaction.
        var exceeding = current.Lines
            .Where(line => quantities.TryGetValue(line.Id, out var quantity) && quantity > line.QuantityOutstanding)
            .OrderBy(line => line.LineNo)
            .ToList();
        if (exceeding.Count > 0)
        {
            return ExceedsOutstanding(exceeding, quantities);
        }

        // Taken in its own short transaction: if posting fails below, the number is skipped, which shipment
        // numbers allow (ADR-0009).
        var no = await numberSeries.NextAsync(NumberSeriesCodes.Shipment, cancellationToken);
        var postedAt = DateTimeOffset.UtcNow;
        var postedBy = user.Identity?.Name ?? string.Empty;

        Created<ShipmentResponse> created = null!;
        var customerBlocked = false;

        // Runs again from a fresh read when another transaction changed the same rows (ADR-0008).
        var outcome = await transaction.RunAsync(async () =>
        {
            customerBlocked = false;
            await transaction.JoinAsync(db, cancellationToken);

            var order = await db.SalesOrders.Include(o => o.Lines).SingleAsync(o => o.Id == id, cancellationToken);
            if (order.Version != current.Version)
            {
                return false;
            }

            // Locked until the transaction ends, so the customer cannot be blocked before the commit (ADR-0014).
            // A blocked item or warehouse does not stop what was already released (BR-11, BR-17).
            customerBlocked = (await CustomerLock.ReadAndLockAsync(db, tenant, order.CustomerId, cancellationToken)).IsBlocked;
            if (customerBlocked)
            {
                return false;
            }

            // The order's row is saved before its lines and the stock, so two operations on one order meet there:
            // the second waits, and then finds a new version.
            order.Touch();
            await db.SaveChangesAsync(cancellationToken);

            var shipment = order.Ship(quantities, no, postedAt, postedBy);
            db.Shipments.Add(shipment);
            await db.SaveChangesAsync(cancellationToken);

            await stock.PostAsync(
                new StockShipment(
                    no, postedAt, postedBy,
                    shipment.Lines.Select(line => new StockShipmentLine(line.SalesOrderLineId, line.Quantity)).ToList()),
                cancellationToken);

            created = TypedResults.Created($"/api/sales/shipments/{shipment.Id}", ShipmentResponse.From(shipment, new Dictionary<Guid, decimal>()));
            await idempotentResponse.StoreAsync(created, cancellationToken);
            return true;
        }, cancellationToken);

        if (outcome == CrossModuleOutcome.Conflict)
        {
            return SalesOrderProblems.ConcurrentStockUpdate();
        }

        if (outcome == CrossModuleOutcome.Refused)
        {
            // Otherwise someone changed the order after our first read.
            return customerBlocked
                ? SalesOrderProblems.Conflict("sales.customer_blocked", "The customer is blocked.", "Orders of a blocked customer cannot be shipped (BR-11).")
                : ConcurrencyHeaders.PreconditionFailed();
        }

        return created;
    }

    /// <summary>A line ships more than is still reserved for it (BR-04). The whole shipment is refused.</summary>
    private static ProblemHttpResult ExceedsOutstanding(IReadOnlyList<SalesOrderLine> lines, Dictionary<Guid, decimal> quantities) =>
        TypedResults.Problem(
            statusCode: StatusCodes.Status409Conflict,
            title: "More than is left to ship.",
            detail: "A line ships at most its outstanding quantity (BR-04). Nothing was shipped.",
            extensions: new Dictionary<string, object?>
            {
                ["code"] = "sales.quantity_exceeds_outstanding",
                ["lines"] = lines
                    .Select(line => new { salesOrderLineId = line.Id, itemId = line.ItemId, outstanding = line.QuantityOutstanding, requested = quantities[line.Id] })
                    .ToList(),
            });
}
