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

namespace MiniErp.Catalog.VatExemptions;

/// <summary>
/// <c>/api/catalog/vat-exemption-reasons</c>, built the same way as Catalog items (see CLAUDE.md, endpoint
/// conventions). Every query goes through the tenant filter, so another tenant's reason is
/// simply not found (404, BR-13).
/// </summary>
internal static class VatExemptionReasonEndpoints
{
    private const int DefaultTake = 50;
    private const int MaxTake = 100;

    public static RouteGroupBuilder MapVatExemptionReasonEndpoints(this RouteGroupBuilder catalog)
    {
        var reasons = catalog.MapGroup("/vat-exemption-reasons");

        reasons.MapGet("/", ListAsync)
            .RequireAuthorization(Permissions.CatalogRead)
            .WithName("ListVatExemptionReasons")
            .WithSummary("Reasons for a VAT exemption, ordered by code; search matches the code or the Serbian text.");

        reasons.MapGet("/{id:guid}", GetAsync)
            .RequireAuthorization(Permissions.CatalogRead)
            .WithName("GetVatExemptionReason")
            .WithSummary("One reason for a VAT exemption. The ETag header is needed to update it.");

        reasons.MapPost("/", CreateAsync)
            .RequireAuthorization(Permissions.VatExemptionReasonsWrite)
            .WithName("CreateVatExemptionReason")
            .AcceptsIdempotencyKey();

        reasons.MapPut("/{id:guid}", UpdateAsync)
            .RequireAuthorization(Permissions.VatExemptionReasonsWrite)
            .WithName("UpdateVatExemptionReason")
            .WithSummary("Changes the category and the texts. The code is fixed, and existing order lines keep their copy. Requires If-Match with the reason's ETag.");

        return catalog;
    }

    private static async Task<Ok<VatExemptionReasonPage>> ListAsync(
        CatalogDbContext db,
        string? search,
        int? skip,
        int? take,
        CancellationToken cancellationToken)
    {
        var offset = Math.Max(skip ?? 0, 0);
        var limit = Math.Clamp(take ?? DefaultTake, 1, MaxTake);

        var query = db.VatExemptionReasons.AsNoTracking();
        if (!string.IsNullOrWhiteSpace(search))
        {
            var pattern = $"%{search.Trim()}%";
            query = query.Where(r => EF.Functions.ILike(r.Code, pattern) || EF.Functions.ILike(r.TextSr, pattern));
        }

        var total = await query.CountAsync(cancellationToken);
        var page = await query
            .OrderBy(r => r.Code)
            .Skip(offset)
            .Take(limit)
            .ToListAsync(cancellationToken);

        return TypedResults.Ok(new VatExemptionReasonPage(page.Select(VatExemptionReasonResponse.From).ToList(), offset, limit, total));
    }

    private static async Task<Results<Ok<VatExemptionReasonResponse>, NotFound>> GetAsync(
        Guid id,
        CatalogDbContext db,
        HttpResponse response,
        CancellationToken cancellationToken)
    {
        var reason = await db.VatExemptionReasons.AsNoTracking().SingleOrDefaultAsync(r => r.Id == id, cancellationToken);
        if (reason is null)
        {
            return TypedResults.NotFound();
        }

        ConcurrencyHeaders.SetETag(response, reason.Version);
        return TypedResults.Ok(VatExemptionReasonResponse.From(reason));
    }

    private static async Task<Results<Created<VatExemptionReasonResponse>, ValidationProblem, ProblemHttpResult>> CreateAsync(
        CreateVatExemptionReasonRequest request,
        CatalogDbContext db,
        CrossModuleTransaction transaction,
        IdempotentResponse idempotentResponse,
        HttpResponse response,
        CancellationToken cancellationToken)
    {
        var errors = VatExemptionReasonValidation.Validate(request);
        if (errors.Count > 0)
        {
            return TypedResults.ValidationProblem(errors);
        }

        var code = request.Code!.Trim();
        var reason = new VatExemptionReason(code, request.Category!, request.TextSr!.Trim(), request.TextEn!.Trim());
        Created<VatExemptionReasonResponse> created = null!;

        try
        {
            // One transaction for the reason and the idempotency key (ADR-0015). It only inserts, so it
            // never meets a concurrent change and never runs twice.
            await transaction.RunAsync(async () =>
            {
                await transaction.JoinAsync(db, cancellationToken);
                db.VatExemptionReasons.Add(reason);
                await db.SaveChangesAsync(cancellationToken);

                ConcurrencyHeaders.SetETag(response, reason.Version);
                created = TypedResults.Created($"/api/catalog/vat-exemption-reasons/{reason.Id}", VatExemptionReasonResponse.From(reason));
                await idempotentResponse.StoreAsync(created, cancellationToken);
                return true;
            }, cancellationToken);
        }
        catch (DbUpdateException exception) when (exception.InnerException is PostgresException
        {
            SqlState: PostgresErrorCodes.UniqueViolation,
            ConstraintName: "ix_vat_exemption_reasons_tenant_id_code",
        })
        {
            return TypedResults.Problem(
                statusCode: StatusCodes.Status409Conflict,
                title: "A reason with this code already exists.",
                detail: $"Code '{code}' is already used in this tenant.",
                extensions: new Dictionary<string, object?> { ["code"] = "catalog.duplicate_vat_exemption_reason" });
        }

        return created;
    }

    private static async Task<Results<Ok<VatExemptionReasonResponse>, NotFound, ValidationProblem, ProblemHttpResult>> UpdateAsync(
        Guid id,
        UpdateVatExemptionReasonRequest request,
        CatalogDbContext db,
        HttpRequest httpRequest,
        HttpResponse response,
        CancellationToken cancellationToken)
    {
        var reason = await db.VatExemptionReasons.SingleOrDefaultAsync(r => r.Id == id, cancellationToken);
        if (reason is null)
        {
            return TypedResults.NotFound();
        }

        if (!ConcurrencyHeaders.TryReadIfMatch(httpRequest, out var expectedVersion, out var preconditionProblem))
        {
            return preconditionProblem!;
        }

        if (reason.Version != expectedVersion)
        {
            return ConcurrencyHeaders.PreconditionFailed();
        }

        var errors = VatExemptionReasonValidation.Validate(request);
        if (errors.Count > 0)
        {
            return TypedResults.ValidationProblem(errors);
        }

        reason.Update(request.Category!, request.TextSr!.Trim(), request.TextEn!.Trim());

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

        ConcurrencyHeaders.SetETag(response, reason.Version);
        return TypedResults.Ok(VatExemptionReasonResponse.From(reason));
    }
}
