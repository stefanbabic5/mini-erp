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

namespace MiniErp.Inventory.Receipts;

/// <summary>
/// <c>/api/inventory/receipts</c>: posting a stock receipt writes the posted receipt, one
/// ledger entry per line and the balances in one transaction (ADR-0004).
/// </summary>
internal static class ReceiptEndpoints
{
    public static RouteGroupBuilder MapReceiptEndpoints(this RouteGroupBuilder inventory)
    {
        var receipts = inventory.MapGroup("/receipts");

        receipts.MapGet("/{id:guid}", GetAsync)
            .RequireAuthorization(Permissions.StockRead)
            .WithName("GetReceipt")
            .WithSummary("One posted receipt with its lines.");

        receipts.MapPost("/", PostAsync)
            .RequireAuthorization(Permissions.StockWrite)
            .WithName("PostReceipt")
            .WithSummary("Posts a stock receipt: the stock of every line goes up, all or nothing.")
            .AcceptsIdempotencyKey();

        return inventory;
    }

    private static async Task<Results<Ok<ReceiptResponse>, NotFound>> GetAsync(
        Guid id,
        InventoryDbContext db,
        CancellationToken cancellationToken)
    {
        var receipt = await db.Receipts.AsNoTracking()
            .Include(r => r.Lines)
            .SingleOrDefaultAsync(r => r.Id == id, cancellationToken);

        return receipt is null ? TypedResults.NotFound() : TypedResults.Ok(ReceiptResponse.From(receipt));
    }

    private static async Task<Results<Created<ReceiptResponse>, ValidationProblem, ProblemHttpResult>> PostAsync(
        PostReceiptRequest request,
        InventoryDbContext db,
        ICatalogItems catalogItems,
        INumberSeriesService numberSeries,
        CrossModuleTransaction transaction,
        IdempotentResponse idempotentResponse,
        ClaimsPrincipal user,
        CancellationToken cancellationToken)
    {
        var errors = ReceiptValidation.ValidateShape(request);
        if (errors.Count > 0)
        {
            return TypedResults.ValidationProblem(errors);
        }

        var warehouseId = request.WarehouseId!.Value;
        var lines = request.Lines!;

        // Catalog is asked through its contract only (ADR-0011): one call for all lines.
        var items = await catalogItems.FindAsync(lines.Select(line => line.ItemId!.Value).Distinct().ToList(), cancellationToken);

        errors = await ReceiptValidation.ValidateReferencesAsync(request, db, items, cancellationToken);
        if (errors.Count > 0)
        {
            return TypedResults.ValidationProblem(errors);
        }

        // A blocked warehouse takes no new business (BR-17). Blocking is not a stock invariant, so a block
        // that lands between this read and the posting below does not undo the receipt.
        if (await db.Warehouses.AnyAsync(w => w.Id == warehouseId && w.IsBlocked, cancellationToken))
        {
            return StockProblems.WarehouseBlocked();
        }

        // Taken in its own short transaction: if posting fails below, the number is skipped,
        // which receipt numbers allow (ADR-0009).
        var no = await numberSeries.NextAsync(NumberSeriesCodes.StockReceipt, cancellationToken);
        var postedAt = DateTimeOffset.UtcNow;
        var postedBy = user.Identity?.Name ?? string.Empty;

        PostedReceipt receipt = null!;
        Created<ReceiptResponse> created = null!;

        // The whole unit of work (receipt, ledger entries, balances) is built again on every attempt,
        // because a retry starts from a fresh read of the balances (ADR-0008).
        CrossModuleOutcome outcome;
        try
        {
            outcome = await StockWriteRetry.SaveAsync(transaction, db, async () =>
            {
                // Before the balances, in the order in which a release locks them too.
                await catalogItems.FixUnitsOfMeasureAsync(items.Keys.ToList(), cancellationToken);

                receipt = new PostedReceipt(no, warehouseId, postedAt, postedBy);
                foreach (var line in lines)
                {
                    var item = items[line.ItemId!.Value];
                    receipt.AddLine(item.Id, item.Sku, item.Name, line.Quantity!.Value);
                    db.LedgerEntries.Add(new InventoryLedgerEntry(
                        item.Id, warehouseId, LedgerEntryType.Receipt, line.Quantity.Value, PostedReceipt.DocumentType, no, postedAt, postedBy));
                }

                db.Receipts.Add(receipt);

                // Every quantity is positive, so a receipt never meets a shortage.
                await StockBalances.ApplyAsync(db, warehouseId, lines.Select(line => (line.ItemId!.Value, line.Quantity!.Value)), cancellationToken);
                return true;
            },
            async () =>
            {
                created = TypedResults.Created($"/api/inventory/receipts/{receipt.Id}", ReceiptResponse.From(receipt));
                await idempotentResponse.StoreAsync(created, cancellationToken);
            }, cancellationToken);
        }
        catch (DbUpdateException exception) when (exception.InnerException is PostgresException { SqlState: PostgresErrorCodes.NumericValueOutOfRange })
        {
            // The new balance would not fit numeric(18,3). The transaction was rolled back.
            return StockProblems.QuantityOutOfRange();
        }

        if (outcome == CrossModuleOutcome.Conflict)
        {
            return StockProblems.ConcurrentUpdate();
        }

        return created;
    }
}
