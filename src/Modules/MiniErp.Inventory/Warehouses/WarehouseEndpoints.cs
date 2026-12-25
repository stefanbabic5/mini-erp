using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using MiniErp.Platform.Http;
using MiniErp.Platform.Security;
using Npgsql;

namespace MiniErp.Inventory.Warehouses;

/// <summary>
/// <c>/api/inventory/warehouses</c>, built the same way as Catalog items (see CLAUDE.md, endpoint
/// conventions). Every query goes through the tenant filter, so another tenant's warehouse is
/// simply not found (404, BR-13).
/// </summary>
internal static class WarehouseEndpoints
{
    private const int DefaultTake = 50;
    private const int MaxTake = 100;

    public static RouteGroupBuilder MapWarehouseEndpoints(this RouteGroupBuilder inventory)
    {
        var warehouses = inventory.MapGroup("/warehouses");

        warehouses.MapGet("/", ListAsync)
            .RequireAuthorization(Permissions.WarehousesRead)
            .WithName("ListWarehouses")
            .WithSummary("Warehouses of the tenant, ordered by code; search matches code or name.");

        warehouses.MapGet("/{id:guid}", GetAsync)
            .RequireAuthorization(Permissions.WarehousesRead)
            .WithName("GetWarehouse")
            .WithSummary("One warehouse. The ETag header is needed to update it.");

        warehouses.MapPost("/", CreateAsync)
            .RequireAuthorization(Permissions.WarehousesWrite)
            .WithName("CreateWarehouse");

        warehouses.MapPut("/{id:guid}", UpdateAsync)
            .RequireAuthorization(Permissions.WarehousesWrite)
            .WithName("UpdateWarehouse")
            .WithSummary("Changes the name. The code is fixed. Requires If-Match with the warehouse's ETag.");

        // Like items and customers, blocking is not version-checked: the last call wins.
        warehouses.MapPost("/{id:guid}/block", BlockAsync)
            .RequireAuthorization(Permissions.WarehousesWrite)
            .WithName("BlockWarehouse")
            .WithSummary("Blocks the warehouse for new business: stock receipts, new sales orders and releases of drafts (BR-17).");

        warehouses.MapPost("/{id:guid}/unblock", UnblockAsync)
            .RequireAuthorization(Permissions.WarehousesWrite)
            .WithName("UnblockWarehouse");

        return inventory;
    }

    private static async Task<Ok<WarehousePage>> ListAsync(
        InventoryDbContext db,
        string? search,
        int? skip,
        int? take,
        CancellationToken cancellationToken)
    {
        var offset = Math.Max(skip ?? 0, 0);
        var limit = Math.Clamp(take ?? DefaultTake, 1, MaxTake);

        var query = db.Warehouses.AsNoTracking();
        if (!string.IsNullOrWhiteSpace(search))
        {
            var pattern = $"%{search.Trim()}%";
            query = query.Where(w => EF.Functions.ILike(w.Code, pattern) || EF.Functions.ILike(w.Name, pattern));
        }

        var total = await query.CountAsync(cancellationToken);
        var page = await query
            .OrderBy(w => w.Code)
            .Skip(offset)
            .Take(limit)
            .ToListAsync(cancellationToken);

        return TypedResults.Ok(new WarehousePage(page.Select(WarehouseResponse.From).ToList(), offset, limit, total));
    }

    private static async Task<Results<Ok<WarehouseResponse>, NotFound>> GetAsync(
        Guid id,
        InventoryDbContext db,
        HttpResponse response,
        CancellationToken cancellationToken)
    {
        var warehouse = await db.Warehouses.AsNoTracking().SingleOrDefaultAsync(w => w.Id == id, cancellationToken);
        if (warehouse is null)
        {
            return TypedResults.NotFound();
        }

        ConcurrencyHeaders.SetETag(response, warehouse.Version);
        return TypedResults.Ok(WarehouseResponse.From(warehouse));
    }

    private static async Task<Results<Created<WarehouseResponse>, ValidationProblem, ProblemHttpResult>> CreateAsync(
        CreateWarehouseRequest request,
        InventoryDbContext db,
        HttpResponse response,
        CancellationToken cancellationToken)
    {
        request = request with { Code = request.Code?.Trim() };

        var errors = WarehouseValidation.Validate(request);
        if (errors.Count > 0)
        {
            return TypedResults.ValidationProblem(errors);
        }

        // Like a Code field in Business Central: "main" is stored as "MAIN", so codes that differ
        // only in case are the same code (and the unique index sees them as duplicates).
        var code = request.Code!.ToUpperInvariant();
        var warehouse = new Warehouse(code, request.Name!.Trim());
        db.Warehouses.Add(warehouse);

        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException exception) when (exception.InnerException is PostgresException
        {
            SqlState: PostgresErrorCodes.UniqueViolation,
            ConstraintName: "ix_warehouses_tenant_id_code",
        })
        {
            return TypedResults.Problem(
                statusCode: StatusCodes.Status409Conflict,
                title: "A warehouse with this code already exists.",
                detail: $"Code '{code}' is already used in this tenant.",
                extensions: new Dictionary<string, object?> { ["code"] = "inventory.duplicate_warehouse_code" });
        }

        ConcurrencyHeaders.SetETag(response, warehouse.Version);
        return TypedResults.Created($"/api/inventory/warehouses/{warehouse.Id}", WarehouseResponse.From(warehouse));
    }

    private static async Task<Results<Ok<WarehouseResponse>, NotFound, ValidationProblem, ProblemHttpResult>> UpdateAsync(
        Guid id,
        UpdateWarehouseRequest request,
        InventoryDbContext db,
        HttpRequest httpRequest,
        HttpResponse response,
        CancellationToken cancellationToken)
    {
        var warehouse = await db.Warehouses.SingleOrDefaultAsync(w => w.Id == id, cancellationToken);
        if (warehouse is null)
        {
            return TypedResults.NotFound();
        }

        if (!ConcurrencyHeaders.TryReadIfMatch(httpRequest, out var expectedVersion, out var preconditionProblem))
        {
            return preconditionProblem!;
        }

        if (warehouse.Version != expectedVersion)
        {
            return ConcurrencyHeaders.PreconditionFailed();
        }

        var errors = WarehouseValidation.Validate(request);
        if (errors.Count > 0)
        {
            return TypedResults.ValidationProblem(errors);
        }

        warehouse.Rename(request.Name!.Trim());

        try
        {
            // EF Core adds "WHERE xmin = <version read above>" to the UPDATE, so a change made after
            // our read (even after the check above) makes this fail.
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            return ConcurrencyHeaders.PreconditionFailed();
        }

        ConcurrencyHeaders.SetETag(response, warehouse.Version);
        return TypedResults.Ok(WarehouseResponse.From(warehouse));
    }

    private static Task<Results<NoContent, NotFound>> BlockAsync(Guid id, InventoryDbContext db, CancellationToken cancellationToken) =>
        ChangeBlockingAsync(id, db, block: true, cancellationToken);

    private static Task<Results<NoContent, NotFound>> UnblockAsync(Guid id, InventoryDbContext db, CancellationToken cancellationToken) =>
        ChangeBlockingAsync(id, db, block: false, cancellationToken);

    private static async Task<Results<NoContent, NotFound>> ChangeBlockingAsync(
        Guid id,
        InventoryDbContext db,
        bool block,
        CancellationToken cancellationToken)
    {
        var warehouse = await db.Warehouses.SingleOrDefaultAsync(w => w.Id == id, cancellationToken);
        if (warehouse is null)
        {
            return TypedResults.NotFound();
        }

        if (block)
        {
            warehouse.Block();
        }
        else
        {
            warehouse.Unblock();
        }

        await db.SaveChangesAsync(cancellationToken);
        return TypedResults.NoContent();
    }
}
