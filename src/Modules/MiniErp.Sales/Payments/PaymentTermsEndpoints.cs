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

namespace MiniErp.Sales.Payments;

/// <summary>
/// <c>/api/sales/payment-terms</c>, built the same way as Catalog items (see CLAUDE.md, endpoint
/// conventions). Every query goes through the tenant filter, so another tenant's payment terms are
/// simply not found (404, BR-13).
/// </summary>
internal static class PaymentTermsEndpoints
{
    private const int DefaultTake = 50;
    private const int MaxTake = 100;

    public static RouteGroupBuilder MapPaymentTermsEndpoints(this RouteGroupBuilder sales)
    {
        var paymentTerms = sales.MapGroup("/payment-terms");

        paymentTerms.MapGet("/", ListAsync)
            .RequireAuthorization(Permissions.CustomersRead)
            .WithName("ListPaymentTerms")
            .WithSummary("Payment terms of the tenant, ordered by code; search matches code or name.");

        paymentTerms.MapGet("/{id:guid}", GetAsync)
            .RequireAuthorization(Permissions.CustomersRead)
            .WithName("GetPaymentTerms")
            .WithSummary("One set of payment terms. The ETag header is needed to update it.");

        paymentTerms.MapPost("/", CreateAsync)
            .RequireAuthorization(Permissions.PaymentTermsWrite)
            .WithName("CreatePaymentTerms")
            .AcceptsIdempotencyKey();

        paymentTerms.MapPut("/{id:guid}", UpdateAsync)
            .RequireAuthorization(Permissions.PaymentTermsWrite)
            .WithName("UpdatePaymentTerms")
            .WithSummary("Changes the name and the days. The code is fixed, and existing orders keep their copy. Requires If-Match with the ETag of the payment terms.");

        return sales;
    }

    private static async Task<Ok<PaymentTermsPage>> ListAsync(
        SalesDbContext db,
        string? search,
        int? skip,
        int? take,
        CancellationToken cancellationToken)
    {
        var offset = Math.Max(skip ?? 0, 0);
        var limit = Math.Clamp(take ?? DefaultTake, 1, MaxTake);

        var query = db.PaymentTerms.AsNoTracking();
        if (!string.IsNullOrWhiteSpace(search))
        {
            var pattern = $"%{search.Trim()}%";
            query = query.Where(t => EF.Functions.ILike(t.Code, pattern) || EF.Functions.ILike(t.Name, pattern));
        }

        var total = await query.CountAsync(cancellationToken);
        var page = await query
            .OrderBy(t => t.Code)
            .Skip(offset)
            .Take(limit)
            .ToListAsync(cancellationToken);

        return TypedResults.Ok(new PaymentTermsPage(page.Select(PaymentTermsResponse.From).ToList(), offset, limit, total));
    }

    private static async Task<Results<Ok<PaymentTermsResponse>, NotFound>> GetAsync(
        Guid id,
        SalesDbContext db,
        HttpResponse response,
        CancellationToken cancellationToken)
    {
        var terms = await db.PaymentTerms.AsNoTracking().SingleOrDefaultAsync(t => t.Id == id, cancellationToken);
        if (terms is null)
        {
            return TypedResults.NotFound();
        }

        ConcurrencyHeaders.SetETag(response, terms.Version);
        return TypedResults.Ok(PaymentTermsResponse.From(terms));
    }

    private static async Task<Results<Created<PaymentTermsResponse>, ValidationProblem, ProblemHttpResult>> CreateAsync(
        CreatePaymentTermsRequest request,
        SalesDbContext db,
        CrossModuleTransaction transaction,
        IdempotentResponse idempotentResponse,
        HttpResponse response,
        CancellationToken cancellationToken)
    {
        var errors = PaymentTermsValidation.Validate(request);
        if (errors.Count > 0)
        {
            return TypedResults.ValidationProblem(errors);
        }

        // Like a Code field in Business Central: "net30" is stored as "NET30", so codes that differ
        // only in case are the same code (and the unique index sees them as duplicates).
        var code = request.Code!.Trim().ToUpperInvariant();
        var terms = new PaymentTerms(code, request.Name!.Trim(), request.DueDays!.Value);
        Created<PaymentTermsResponse> created = null!;

        try
        {
            // One transaction for the terms and the idempotency key (ADR-0015). It only inserts, so it
            // never meets a concurrent change and never runs twice.
            await transaction.RunAsync(async () =>
            {
                await transaction.JoinAsync(db, cancellationToken);
                db.PaymentTerms.Add(terms);
                await db.SaveChangesAsync(cancellationToken);

                ConcurrencyHeaders.SetETag(response, terms.Version);
                created = TypedResults.Created($"/api/sales/payment-terms/{terms.Id}", PaymentTermsResponse.From(terms));
                await idempotentResponse.StoreAsync(created, cancellationToken);
                return true;
            }, cancellationToken);
        }
        catch (DbUpdateException exception) when (exception.InnerException is PostgresException
        {
            SqlState: PostgresErrorCodes.UniqueViolation,
            ConstraintName: "ix_payment_terms_tenant_id_code",
        })
        {
            return TypedResults.Problem(
                statusCode: StatusCodes.Status409Conflict,
                title: "Payment terms with this code already exist.",
                detail: $"Code '{code}' is already used in this tenant.",
                extensions: new Dictionary<string, object?> { ["code"] = "sales.duplicate_payment_terms_code" });
        }

        return created;
    }

    private static async Task<Results<Ok<PaymentTermsResponse>, NotFound, ValidationProblem, ProblemHttpResult>> UpdateAsync(
        Guid id,
        UpdatePaymentTermsRequest request,
        SalesDbContext db,
        HttpRequest httpRequest,
        HttpResponse response,
        CancellationToken cancellationToken)
    {
        var terms = await db.PaymentTerms.SingleOrDefaultAsync(t => t.Id == id, cancellationToken);
        if (terms is null)
        {
            return TypedResults.NotFound();
        }

        if (!ConcurrencyHeaders.TryReadIfMatch(httpRequest, out var expectedVersion, out var preconditionProblem))
        {
            return preconditionProblem!;
        }

        if (terms.Version != expectedVersion)
        {
            return ConcurrencyHeaders.PreconditionFailed();
        }

        var errors = PaymentTermsValidation.Validate(request);
        if (errors.Count > 0)
        {
            return TypedResults.ValidationProblem(errors);
        }

        terms.Update(request.Name!.Trim(), request.DueDays!.Value);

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

        ConcurrencyHeaders.SetETag(response, terms.Version);
        return TypedResults.Ok(PaymentTermsResponse.From(terms));
    }
}
