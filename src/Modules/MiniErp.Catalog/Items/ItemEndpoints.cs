using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using MiniErp.Platform.Database;
using MiniErp.Platform.Http;
using MiniErp.Platform.Idempotency;
using MiniErp.Platform.Security;
using Npgsql;

namespace MiniErp.Catalog.Items;

/// <summary>
/// <c>/api/catalog/items</c>. Every query goes through the tenant filter, so another tenant's
/// item is simply not found (404, BR-13).
/// </summary>
internal static class ItemEndpoints
{
    private const int DefaultTake = 50;
    private const int MaxTake = 100;

    public static RouteGroupBuilder MapItemEndpoints(this RouteGroupBuilder catalog)
    {
        var items = catalog.MapGroup("/items");

        items.MapGet("/", ListAsync)
            .RequireAuthorization(Permissions.CatalogRead)
            .WithName("ListItems")
            .WithSummary("Items of the tenant, ordered by SKU; search matches SKU or name.");

        items.MapGet("/{id:guid}", GetAsync)
            .RequireAuthorization(Permissions.CatalogRead)
            .WithName("GetItem")
            .WithSummary("One item. The ETag header is needed to update it.");

        items.MapPost("/", CreateAsync)
            .RequireAuthorization(Permissions.CatalogWrite)
            .WithName("CreateItem")
            .AcceptsIdempotencyKey();

        items.MapPut("/{id:guid}", UpdateAsync)
            .RequireAuthorization(Permissions.CatalogWrite)
            .WithName("UpdateItem")
            .WithSummary("Changes name, price, VAT rate and unit of measure. Requires If-Match with the item's ETag.");

        items.MapPost("/{id:guid}/block", BlockAsync)
            .RequireAuthorization(Permissions.CatalogWrite)
            .WithName("BlockItem")
            .WithSummary("Blocks the item for new order lines and for releases of drafts (BR-11). Items are blocked rather than deleted (BR-12).")
            .AcceptsIdempotencyKey();

        items.MapPost("/{id:guid}/unblock", UnblockAsync)
            .RequireAuthorization(Permissions.CatalogWrite)
            .WithName("UnblockItem")
            .AcceptsIdempotencyKey();

        return catalog;
    }

    private static async Task<Ok<ItemPage>> ListAsync(
        CatalogDbContext db,
        string? search,
        int? skip,
        int? take,
        CancellationToken cancellationToken)
    {
        var offset = Math.Max(skip ?? 0, 0);
        var limit = Math.Clamp(take ?? DefaultTake, 1, MaxTake);

        var query = db.Items.AsNoTracking();
        if (!string.IsNullOrWhiteSpace(search))
        {
            var pattern = $"%{search.Trim()}%";
            query = query.Where(i => EF.Functions.ILike(i.Sku, pattern) || EF.Functions.ILike(i.Name, pattern));
        }

        var total = await query.CountAsync(cancellationToken);
        var page = await query
            .OrderBy(i => i.Sku)
            .Skip(offset)
            .Take(limit)
            .ToListAsync(cancellationToken);

        return TypedResults.Ok(new ItemPage(page.Select(ItemResponse.From).ToList(), offset, limit, total));
    }

    private static async Task<Results<Ok<ItemResponse>, NotFound>> GetAsync(
        Guid id,
        CatalogDbContext db,
        HttpResponse response,
        CancellationToken cancellationToken)
    {
        var item = await db.Items.AsNoTracking().SingleOrDefaultAsync(i => i.Id == id, cancellationToken);
        if (item is null)
        {
            return TypedResults.NotFound();
        }

        ConcurrencyHeaders.SetETag(response, item.Version);
        return TypedResults.Ok(ItemResponse.From(item));
    }

    private static async Task<Results<Created<ItemResponse>, ValidationProblem, ProblemHttpResult>> CreateAsync(
        CreateItemRequest request,
        CatalogDbContext db,
        CrossModuleTransaction transaction,
        IdempotentResponse idempotentResponse,
        HttpResponse response,
        CancellationToken cancellationToken)
    {
        request = request with { Sku = request.Sku?.Trim() };

        var errors = ItemValidation.Validate(request);
        if (errors.Count > 0)
        {
            return TypedResults.ValidationProblem(errors);
        }

        errors = await FindUnknownAsync(db, request.UnitOfMeasureId!.Value, request.VatExemptionReasonId, cancellationToken);
        if (errors.Count > 0)
        {
            return TypedResults.ValidationProblem(errors);
        }

        // Like a Code field in Business Central: "bolt-m8" is stored as "BOLT-M8", so SKUs that
        // differ only in case are the same SKU (and the unique index sees them as duplicates).
        var sku = request.Sku!.ToUpperInvariant();
        var item = new Item(sku, request.Name!.Trim(), request.UnitPrice!.Value, request.VatRate!.Value, request.VatExemptionReasonId, request.UnitOfMeasureId!.Value);
        Created<ItemResponse> created = null!;

        try
        {
            // One transaction for the item and the idempotency key (ADR-0015). It only inserts, so it
            // never meets a concurrent change and never runs twice.
            await transaction.RunAsync(async () =>
            {
                await transaction.JoinAsync(db, cancellationToken);
                db.Items.Add(item);
                await db.SaveChangesAsync(cancellationToken);

                ConcurrencyHeaders.SetETag(response, item.Version);
                created = TypedResults.Created($"/api/catalog/items/{item.Id}", ItemResponse.From(item));
                await idempotentResponse.StoreAsync(created, cancellationToken);
                return true;
            }, cancellationToken);
        }
        catch (DbUpdateException exception) when (exception.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            return TypedResults.Problem(
                statusCode: StatusCodes.Status409Conflict,
                title: "An item with this SKU already exists.",
                detail: $"SKU '{sku}' is already used in this tenant.",
                extensions: new Dictionary<string, object?> { ["code"] = "catalog.duplicate_sku" });
        }

        return created;
    }

    private static async Task<Results<Ok<ItemResponse>, NotFound, ValidationProblem, ProblemHttpResult>> UpdateAsync(
        Guid id,
        UpdateItemRequest request,
        CatalogDbContext db,
        HttpRequest httpRequest,
        HttpResponse response,
        CancellationToken cancellationToken)
    {
        var item = await db.Items.SingleOrDefaultAsync(i => i.Id == id, cancellationToken);
        if (item is null)
        {
            return TypedResults.NotFound();
        }

        if (!ConcurrencyHeaders.TryReadIfMatch(httpRequest, out var expectedVersion, out var preconditionProblem))
        {
            return preconditionProblem!;
        }

        if (item.Version != expectedVersion)
        {
            return ConcurrencyHeaders.PreconditionFailed();
        }

        var errors = ItemValidation.Validate(request);
        if (errors.Count > 0)
        {
            return TypedResults.ValidationProblem(errors);
        }

        errors = await FindUnknownAsync(db, request.UnitOfMeasureId!.Value, request.VatExemptionReasonId, cancellationToken);
        if (errors.Count > 0)
        {
            return TypedResults.ValidationProblem(errors);
        }

        if (!item.CanHaveUnit(request.UnitOfMeasureId!.Value))
        {
            return TypedResults.Problem(
                statusCode: StatusCodes.Status409Conflict,
                title: "The unit of measure is fixed.",
                detail: "The item has ledger entries, and their quantities are in its unit (BR-28). To count it in another unit, create a new item.",
                extensions: new Dictionary<string, object?> { ["code"] = "catalog.unit_of_measure_fixed" });
        }

        item.Update(request.Name!.Trim(), request.UnitPrice!.Value, request.VatRate!.Value, request.VatExemptionReasonId, request.UnitOfMeasureId!.Value);

        try
        {
            // EF Core adds "WHERE xmin = <version read above>" to the UPDATE, so a change that
            // happened after our read (even after the check above) makes this fail.
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            return ConcurrencyHeaders.PreconditionFailed();
        }

        ConcurrencyHeaders.SetETag(response, item.Version);
        return TypedResults.Ok(ItemResponse.From(item));
    }

    /// <summary>What the item refers to and the tenant does not have, keyed by field. Another tenant's rows are not found either (BR-13).</summary>
    private static async Task<Dictionary<string, string[]>> FindUnknownAsync(
        CatalogDbContext db, Guid unitOfMeasureId, Guid? vatExemptionReasonId, CancellationToken cancellationToken)
    {
        var errors = new Dictionary<string, string[]>();
        if (!await db.UnitsOfMeasure.AnyAsync(u => u.Id == unitOfMeasureId, cancellationToken))
        {
            errors["unitOfMeasureId"] = ["Unit of measure not found."];
        }

        if (vatExemptionReasonId is { } reasonId && !await db.VatExemptionReasons.AnyAsync(r => r.Id == reasonId, cancellationToken))
        {
            errors["vatExemptionReasonId"] = ["VAT exemption reason not found."];
        }

        return errors;
    }

    private static Task<Results<NoContent, NotFound, ProblemHttpResult>> BlockAsync(
        Guid id,
        CatalogDbContext db,
        CrossModuleTransaction transaction,
        IdempotentResponse idempotentResponse,
        CancellationToken cancellationToken) =>
        ChangeBlockingAsync(id, db, transaction, idempotentResponse, block: true, cancellationToken);

    private static Task<Results<NoContent, NotFound, ProblemHttpResult>> UnblockAsync(
        Guid id,
        CatalogDbContext db,
        CrossModuleTransaction transaction,
        IdempotentResponse idempotentResponse,
        CancellationToken cancellationToken) =>
        ChangeBlockingAsync(id, db, transaction, idempotentResponse, block: false, cancellationToken);

    private static async Task<Results<NoContent, NotFound, ProblemHttpResult>> ChangeBlockingAsync(
        Guid id,
        CatalogDbContext db,
        CrossModuleTransaction transaction,
        IdempotentResponse idempotentResponse,
        bool block,
        CancellationToken cancellationToken)
    {
        // Read inside, because the unit runs again from a fresh read after a concurrent change (ADR-0013).
        var outcome = await transaction.RunAsync(async () =>
        {
            await transaction.JoinAsync(db, cancellationToken);
            var item = await db.Items.SingleOrDefaultAsync(i => i.Id == id, cancellationToken);
            if (item is null)
            {
                return false;
            }

            if (block)
            {
                item.Block();
            }
            else
            {
                item.Unblock();
            }

            await db.SaveChangesAsync(cancellationToken);
            await idempotentResponse.StoreAsync(TypedResults.NoContent(), cancellationToken);
            return true;
        }, cancellationToken);

        return outcome switch
        {
            CrossModuleOutcome.Committed => TypedResults.NoContent(),
            CrossModuleOutcome.Refused => TypedResults.NotFound(),
            _ => ConcurrencyHeaders.ConcurrentUpdate(),
        };
    }
}
