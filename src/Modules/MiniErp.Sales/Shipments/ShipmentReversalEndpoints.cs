using System.Security.Claims;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using MiniErp.Inventory.Contracts;
using MiniErp.Invoicing.Contracts;
using MiniErp.Platform.Database;
using MiniErp.Platform.Http;
using MiniErp.Platform.Idempotency;
using MiniErp.Platform.Numbering;
using MiniErp.Platform.Security;
using MiniErp.Sales.Orders;
using Npgsql;

namespace MiniErp.Sales.Shipments;

/// <summary>
/// <c>POST /api/sales/shipments/{id}/reversals</c> records that goods of a posted shipment came back (BR-35, ADR-0027) and
/// <c>GET /api/sales/shipment-reversals/{id}</c> reads one. It changes the order and the stock and asks Invoicing what is
/// invoiced, so it runs in one transaction across the three (ADR-0013).
/// </summary>
internal static class ShipmentReversalEndpoints
{
    public static RouteGroupBuilder MapShipmentReversalEndpoints(this RouteGroupBuilder sales)
    {
        sales.MapPost("/shipments/{id:guid}/reversals", PostAsync)
            .RequireAuthorization(Permissions.ShipmentsWrite)
            .WithName("PostShipmentReversal")
            .WithSummary("Takes the listed quantities of a posted shipment back into the warehouse. What is invoiced needs a credit memo first. Requires If-Match with the order's ETag.")
            .AcceptsIdempotencyKey();

        sales.MapGet("/shipment-reversals/{id:guid}", GetAsync)
            .RequireAuthorization(Permissions.OrdersRead)
            .WithName("GetShipmentReversal")
            .WithSummary("One posted shipment reversal with its lines.");

        return sales;
    }

    private static async Task<Results<Ok<ShipmentReversalResponse>, NotFound>> GetAsync(
        Guid id,
        SalesDbContext db,
        CancellationToken cancellationToken)
    {
        var reversal = await db.ShipmentReversals.AsNoTracking().Include(r => r.Lines).SingleOrDefaultAsync(r => r.Id == id, cancellationToken);
        return reversal is null ? TypedResults.NotFound() : TypedResults.Ok(ShipmentReversalResponse.From(reversal));
    }

    private static async Task<Results<Created<ShipmentReversalResponse>, NotFound, ValidationProblem, ProblemHttpResult>> PostAsync(
        Guid id,
        PostShipmentReversalRequest request,
        SalesDbContext db,
        CrossModuleTransaction transaction,
        IdempotentResponse idempotentResponse,
        IStockShipments stock,
        IInvoicedShipments invoices,
        INumberSeriesService numberSeries,
        ClaimsPrincipal user,
        HttpRequest httpRequest,
        CancellationToken cancellationToken)
    {
        // A posted shipment never changes (BR-06), so this read stays valid in the transaction.
        var shipment = await db.Shipments.AsNoTracking().Include(s => s.Lines).SingleOrDefaultAsync(s => s.Id == id, cancellationToken);
        if (shipment is null)
        {
            return TypedResults.NotFound();
        }

        var current = await db.SalesOrders.AsNoTracking().SingleAsync(o => o.Id == shipment.SalesOrderId, cancellationToken);
        if (SalesOrderProblems.CheckVersion(httpRequest, current) is { } problem)
        {
            return problem;
        }

        var errors = ShipmentReversalValidation.Validate(request, shipment);
        if (errors.Count > 0)
        {
            return TypedResults.ValidationProblem(errors);
        }

        var quantities = request.Lines!.ToDictionary(line => line!.ShipmentLineNo!.Value, line => line!.Quantity!.Value);
        var reversedLines = shipment.Lines.Where(line => quantities.ContainsKey(line.LineNo)).OrderBy(line => line.LineNo).ToList();

        // Taken in its own short transaction: a refusal below skips the number, which this series allows (ADR-0009).
        var no = await numberSeries.NextAsync(NumberSeriesCodes.ShipmentReversal, cancellationToken);
        var postedAt = DateTimeOffset.UtcNow;
        var postedBy = user.Identity?.Name ?? string.Empty;

        Created<ShipmentReversalResponse> created = null!;
        ProblemHttpResult? refusal = null;

        // Runs again from a fresh read when another transaction changed the same rows (ADR-0008).
        CrossModuleOutcome outcome;
        try
        {
            outcome = await transaction.RunAsync(async () =>
            {
                refusal = null;
                await transaction.JoinAsync(db, cancellationToken);

                var order = await db.SalesOrders.Include(o => o.Lines).SingleAsync(o => o.Id == shipment.SalesOrderId, cancellationToken);
                if (order.Version != current.Version)
                {
                    return false;
                }

                // The order's row first, as in every operation on an order (ADR-0016). From here on no shipment, reversal,
                // invoice or credit memo of the order can be posted, so what is read below stays true.
                order.Touch();
                await db.SaveChangesAsync(cancellationToken);

                var alreadyReversed = await ReversedQuantities.OfShipmentAsync(db, id, cancellationToken);
                var left = reversedLines.ToDictionary(line => line.LineNo, line => line.Quantity - alreadyReversed.GetValueOrDefault(line.Id));
                if (reversedLines.Any(line => quantities[line.LineNo] > left[line.LineNo]))
                {
                    refusal = Exceeds(
                        "sales.reversal_exceeds_shipment", "More than the shipment still has.",
                        "The reversals of a shipment together take back at most what it took out (BR-35).", reversedLines, left, quantities);
                    return false;
                }

                var invoiced = await invoices.QuantitiesAsync(id, cancellationToken);
                var reversible = reversedLines.ToDictionary(line => line.LineNo, line => left[line.LineNo] - invoiced.GetValueOrDefault(line.SalesOrderLineId));
                if (reversedLines.Any(line => quantities[line.LineNo] > reversible[line.LineNo]))
                {
                    refusal = Exceeds(
                        "sales.shipment_is_invoiced", "The goods are invoiced.",
                        "What an invoice charges comes back only after a credit memo (BR-05, BR-35). A credit memo names the shipments it is about.",
                        reversedLines, reversible, quantities);
                    return false;
                }

                // Nobody blocked is asked for (BR-11, BR-17): the goods are back, and the ledger has to say so.
                var isReservedAgain = !order.IsRemainderClosed;
                order.Reverse(reversedLines.ToDictionary(line => line.SalesOrderLineId, line => quantities[line.LineNo]));
                var reversal = new PostedShipmentReversal(no, shipment, quantities, request.Reason!.Trim(), postedAt, postedBy);
                db.ShipmentReversals.Add(reversal);
                await db.SaveChangesAsync(cancellationToken);

                await stock.ReverseAsync(
                    new StockShipmentReversal(
                        no, shipment.WarehouseId, postedAt, postedBy, isReservedAgain,
                        reversal.Lines.Select(line => new StockShipmentReversalLine(line.SalesOrderLineId, line.ItemId, line.Quantity)).ToList()),
                    cancellationToken);

                created = TypedResults.Created($"/api/sales/shipment-reversals/{reversal.Id}", ShipmentReversalResponse.From(reversal));
                await idempotentResponse.StoreAsync(created, cancellationToken);
                return true;
            }, cancellationToken);
        }
        catch (DbUpdateException exception) when (exception.InnerException is PostgresException { SqlState: PostgresErrorCodes.NumericValueOutOfRange })
        {
            // The new balance would not fit numeric(18,3). The transaction was rolled back.
            return SalesOrderProblems.StockOutOfRange();
        }

        if (outcome == CrossModuleOutcome.Conflict)
        {
            return SalesOrderProblems.ConcurrentStockUpdate();
        }

        if (outcome == CrossModuleOutcome.Refused)
        {
            // Otherwise someone changed the order after our first read.
            return refusal ?? ConcurrencyHeaders.PreconditionFailed();
        }

        return created;
    }

    /// <summary>The whole reversal is refused, with the lines that ask for too much and what can come back of them.</summary>
    private static ProblemHttpResult Exceeds(
        string code, string title, string detail, IReadOnlyList<PostedShipmentLine> lines, Dictionary<int, decimal> reversible, Dictionary<int, decimal> requested) =>
        TypedResults.Problem(
            statusCode: StatusCodes.Status409Conflict,
            title: title,
            detail: $"{detail} Nothing was taken back.",
            extensions: new Dictionary<string, object?>
            {
                ["code"] = code,
                ["lines"] = lines
                    .Where(line => requested[line.LineNo] > reversible[line.LineNo])
                    .Select(line => new { shipmentLineNo = line.LineNo, itemId = line.ItemId, reversible = reversible[line.LineNo], requested = requested[line.LineNo] })
                    .ToList(),
            });
}
