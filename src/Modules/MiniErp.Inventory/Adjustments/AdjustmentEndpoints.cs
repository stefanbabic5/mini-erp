using System.Security.Claims;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using MiniErp.Catalog.Contracts;
using MiniErp.Inventory.Ledger;
using MiniErp.Platform.Database;
using MiniErp.Platform.Idempotency;
using MiniErp.Platform.Numbering;
using MiniErp.Platform.Security;
using Npgsql;

namespace MiniErp.Inventory.Adjustments;

/// <summary>
/// <c>/api/inventory/adjustments</c>: posting a stock adjustment writes the posted
/// adjustment, one ledger entry per line and the balances in one transaction (ADR-0004).
/// </summary>
internal static class AdjustmentEndpoints
{
    public static RouteGroupBuilder MapAdjustmentEndpoints(this RouteGroupBuilder inventory)
    {
        var adjustments = inventory.MapGroup("/adjustments");

        adjustments.MapGet("/{id:guid}", GetAsync)
            .RequireAuthorization(Permissions.StockRead)
            .WithName("GetAdjustment")
            .WithSummary("One posted adjustment with its lines.");

        adjustments.MapPost("/", PostAsync)
            .RequireAuthorization(Permissions.StockWrite)
            .WithName("PostAdjustment")
            .WithSummary("Posts a stock adjustment: each line moves the stock of an item up or down, all or nothing.")
            .AcceptsIdempotencyKey();

        return inventory;
    }

    private static async Task<Results<Ok<AdjustmentResponse>, NotFound>> GetAsync(
        Guid id,
        InventoryDbContext db,
        CancellationToken cancellationToken)
    {
        var adjustment = await db.Adjustments.AsNoTracking()
            .Include(a => a.Lines)
            .SingleOrDefaultAsync(a => a.Id == id, cancellationToken);

        return adjustment is null ? TypedResults.NotFound() : TypedResults.Ok(AdjustmentResponse.From(adjustment));
    }

    private static async Task<Results<Created<AdjustmentResponse>, ValidationProblem, ProblemHttpResult>> PostAsync(
        PostAdjustmentRequest request,
        InventoryDbContext db,
        ICatalogItems catalogItems,
        INumberSeriesService numberSeries,
        CrossModuleTransaction transaction,
        IdempotentResponse idempotentResponse,
        ClaimsPrincipal user,
        CancellationToken cancellationToken)
    {
        var errors = AdjustmentValidation.ValidateShape(request);
        if (errors.Count > 0)
        {
            return TypedResults.ValidationProblem(errors);
        }

        var warehouseId = request.WarehouseId!.Value;
        var reason = request.Reason!.Trim();
        var lines = request.Lines!;

        // Catalog is asked through its contract only (ADR-0011): one call for all lines.
        var items = await catalogItems.FindAsync(lines.Select(line => line.ItemId!.Value).Distinct().ToList(), cancellationToken);

        errors = await AdjustmentValidation.ValidateReferencesAsync(request, db, items, cancellationToken);
        if (errors.Count > 0)
        {
            return TypedResults.ValidationProblem(errors);
        }

        // Taken in its own short transaction: if posting fails below, the number is skipped,
        // which adjustment numbers allow (ADR-0009).
        var no = await numberSeries.NextAsync(NumberSeriesCodes.StockAdjustment, cancellationToken);
        var postedAt = DateTimeOffset.UtcNow;
        var postedBy = user.Identity?.Name ?? string.Empty;

        PostedAdjustment adjustment = null!;
        Created<AdjustmentResponse> created = null!;
        IReadOnlyList<StockShortage> shortages = [];

        // The whole unit of work (balances, adjustment, ledger entries) is built again on every attempt,
        // because a retry starts from a fresh read of the balances (ADR-0008). Whether there is enough
        // stock is decided on that fresh read, so two adjustments racing for the last units cannot
        // both pass (BR-03).
        CrossModuleOutcome outcome;
        try
        {
            outcome = await StockWriteRetry.SaveAsync(transaction, db, async () =>
            {
                // Before the balances, in the order in which a release locks them too.
                await catalogItems.FixUnitsOfMeasureAsync(items.Keys.ToList(), cancellationToken);

                shortages = await StockBalances.ApplyAsync(
                    db,
                    warehouseId,
                    lines.Select(line => (line.ItemId!.Value, PostedAdjustmentLine.Signed(line.EntryType!.Value, line.Quantity!.Value))),
                    cancellationToken);
                if (shortages.Count > 0)
                {
                    return false;
                }

                adjustment = new PostedAdjustment(no, warehouseId, reason, postedAt, postedBy);
                foreach (var line in lines)
                {
                    var item = items[line.ItemId!.Value];
                    var posted = adjustment.AddLine(item.Id, item.Sku, item.Name, line.EntryType!.Value, line.Quantity!.Value);
                    db.LedgerEntries.Add(new InventoryLedgerEntry(
                        item.Id, warehouseId, posted.LedgerEntryType, posted.SignedQuantity, PostedAdjustment.DocumentType, no, postedAt, postedBy));
                }

                db.Adjustments.Add(adjustment);
                return true;
            },
            async () =>
            {
                created = TypedResults.Created($"/api/inventory/adjustments/{adjustment.Id}", AdjustmentResponse.From(adjustment));
                await idempotentResponse.StoreAsync(created, cancellationToken);
            }, cancellationToken);
        }
        catch (DbUpdateException exception) when (exception.InnerException is PostgresException
        {
            SqlState: PostgresErrorCodes.CheckViolation,
            ConstraintName: InventoryBalance.OnHandNotNegativeConstraint,
        })
        {
            // The database's own guard refused a negative balance that the check above let
            // through. The transaction was rolled back. Which items fell short is not known here.
            return StockProblems.InsufficientStock([]);
        }
        catch (DbUpdateException exception) when (exception.InnerException is PostgresException { SqlState: PostgresErrorCodes.NumericValueOutOfRange })
        {
            // The new balance would not fit numeric(18,3). The transaction was rolled back.
            return StockProblems.QuantityOutOfRange();
        }

        if (outcome == CrossModuleOutcome.Refused)
        {
            return StockProblems.InsufficientStock(shortages);
        }

        if (outcome == CrossModuleOutcome.Conflict)
        {
            return StockProblems.ConcurrentUpdate();
        }

        return created;
    }
}
