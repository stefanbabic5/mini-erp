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

namespace MiniErp.Catalog.Units;

/// <summary>
/// <c>/api/catalog/units-of-measure</c>, built the same way as Catalog items (see CLAUDE.md, endpoint
/// conventions). Every query goes through the tenant filter, so another tenant's unit is
/// simply not found (404, BR-13).
/// </summary>
internal static class UnitOfMeasureEndpoints
{
    private const int DefaultTake = 50;
    private const int MaxTake = 100;

    public static RouteGroupBuilder MapUnitOfMeasureEndpoints(this RouteGroupBuilder catalog)
    {
        var units = catalog.MapGroup("/units-of-measure");

        units.MapGet("/", ListAsync)
            .RequireAuthorization(Permissions.CatalogRead)
            .WithName("ListUnitsOfMeasure")
            .WithSummary("Units of measure, ordered by code; search matches either code.");

        units.MapGet("/{id:guid}", GetAsync)
            .RequireAuthorization(Permissions.CatalogRead)
            .WithName("GetUnitOfMeasure")
            .WithSummary("One unit of measure. The ETag header is needed to update it.");

        units.MapPost("/", CreateAsync)
            .RequireAuthorization(Permissions.CatalogWrite)
            .WithName("CreateUnitOfMeasure")
            .AcceptsIdempotencyKey();

        units.MapPut("/{id:guid}", UpdateAsync)
            .RequireAuthorization(Permissions.CatalogWrite)
            .WithName("UpdateUnitOfMeasure")
            .WithSummary("Changes the official code. The code is fixed, and existing order lines keep their copy. Requires If-Match with the unit's ETag.");

        return catalog;
    }

    private static async Task<Ok<UnitOfMeasurePage>> ListAsync(
        CatalogDbContext db,
        string? search,
        int? skip,
        int? take,
        CancellationToken cancellationToken)
    {
        var offset = Math.Max(skip ?? 0, 0);
        var limit = Math.Clamp(take ?? DefaultTake, 1, MaxTake);

        var query = db.UnitsOfMeasure.AsNoTracking();
        if (!string.IsNullOrWhiteSpace(search))
        {
            var pattern = $"%{search.Trim()}%";
            query = query.Where(u => EF.Functions.ILike(u.Code, pattern) || EF.Functions.ILike(u.OfficialCode, pattern));
        }

        var total = await query.CountAsync(cancellationToken);
        var page = await query
            .OrderBy(u => u.Code)
            .Skip(offset)
            .Take(limit)
            .ToListAsync(cancellationToken);

        return TypedResults.Ok(new UnitOfMeasurePage(page.Select(UnitOfMeasureResponse.From).ToList(), offset, limit, total));
    }

    private static async Task<Results<Ok<UnitOfMeasureResponse>, NotFound>> GetAsync(
        Guid id,
        CatalogDbContext db,
        HttpResponse response,
        CancellationToken cancellationToken)
    {
        var unit = await db.UnitsOfMeasure.AsNoTracking().SingleOrDefaultAsync(u => u.Id == id, cancellationToken);
        if (unit is null)
        {
            return TypedResults.NotFound();
        }

        ConcurrencyHeaders.SetETag(response, unit.Version);
        return TypedResults.Ok(UnitOfMeasureResponse.From(unit));
    }

    private static async Task<Results<Created<UnitOfMeasureResponse>, ValidationProblem, ProblemHttpResult>> CreateAsync(
        CreateUnitOfMeasureRequest request,
        CatalogDbContext db,
        CrossModuleTransaction transaction,
        IdempotentResponse idempotentResponse,
        HttpResponse response,
        CancellationToken cancellationToken)
    {
        var errors = UnitOfMeasureValidation.Validate(request);
        if (errors.Count > 0)
        {
            return TypedResults.ValidationProblem(errors);
        }

        var code = request.Code!.Trim();
        var unit = new UnitOfMeasure(code, request.OfficialCode!.Trim());
        Created<UnitOfMeasureResponse> created = null!;

        try
        {
            // One transaction for the unit and the idempotency key (ADR-0015). It only inserts, so it
            // never meets a concurrent change and never runs twice.
            await transaction.RunAsync(async () =>
            {
                await transaction.JoinAsync(db, cancellationToken);
                db.UnitsOfMeasure.Add(unit);
                await db.SaveChangesAsync(cancellationToken);

                ConcurrencyHeaders.SetETag(response, unit.Version);
                created = TypedResults.Created($"/api/catalog/units-of-measure/{unit.Id}", UnitOfMeasureResponse.From(unit));
                await idempotentResponse.StoreAsync(created, cancellationToken);
                return true;
            }, cancellationToken);
        }
        catch (DbUpdateException exception) when (exception.InnerException is PostgresException
        {
            SqlState: PostgresErrorCodes.UniqueViolation,
            ConstraintName: "ix_units_of_measure_tenant_id_code",
        })
        {
            return TypedResults.Problem(
                statusCode: StatusCodes.Status409Conflict,
                title: "A unit of measure with this code already exists.",
                detail: $"Code '{code}' is already used in this tenant.",
                extensions: new Dictionary<string, object?> { ["code"] = "catalog.duplicate_unit_of_measure" });
        }

        return created;
    }

    private static async Task<Results<Ok<UnitOfMeasureResponse>, NotFound, ValidationProblem, ProblemHttpResult>> UpdateAsync(
        Guid id,
        UpdateUnitOfMeasureRequest request,
        CatalogDbContext db,
        HttpRequest httpRequest,
        HttpResponse response,
        CancellationToken cancellationToken)
    {
        var unit = await db.UnitsOfMeasure.SingleOrDefaultAsync(u => u.Id == id, cancellationToken);
        if (unit is null)
        {
            return TypedResults.NotFound();
        }

        if (!ConcurrencyHeaders.TryReadIfMatch(httpRequest, out var expectedVersion, out var preconditionProblem))
        {
            return preconditionProblem!;
        }

        if (unit.Version != expectedVersion)
        {
            return ConcurrencyHeaders.PreconditionFailed();
        }

        var errors = UnitOfMeasureValidation.Validate(request);
        if (errors.Count > 0)
        {
            return TypedResults.ValidationProblem(errors);
        }

        unit.Update(request.OfficialCode!.Trim());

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

        ConcurrencyHeaders.SetETag(response, unit.Version);
        return TypedResults.Ok(UnitOfMeasureResponse.From(unit));
    }
}
