using System.Security.Claims;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using MiniErp.Platform.Companies;
using MiniErp.Platform.Database;
using MiniErp.Platform.Http;
using MiniErp.Platform.Idempotency;
using MiniErp.Platform.Outbox;
using MiniErp.Platform.Security;

namespace MiniErp.Invoicing.EInvoicing;

internal sealed record EInvoiceAttemptResponse(
    Guid RequestId, string RequestedBy, EInvoiceAttemptOutcome Outcome, int? HttpStatus, string? ErrorCode, string? Error, DateTimeOffset StartedAt, DateTimeOffset EndedAt);

internal sealed record EInvoiceResponse(
    Guid InvoiceId, string InvoiceNo, EInvoiceStatus Status, long? SalesInvoiceId, string RequestedBy, DateTimeOffset UpdatedAt, IReadOnlyList<EInvoiceAttemptResponse> Attempts);

internal sealed record EInvoiceSummaryResponse(
    Guid InvoiceId, string InvoiceNo, EInvoiceStatus Status, long? SalesInvoiceId, string RequestedBy, DateTimeOffset UpdatedAt);

/// <param name="Next">Pass it as <c>after</c> to get the next page; null on the last page.</param>
internal sealed record EInvoicePage(IReadOnlyList<EInvoiceSummaryResponse> EInvoices, Guid? Next);

/// <summary>
/// The submission of a posted invoice to SEF (BR-27): <c>/api/invoicing/e-invoices</c> lists them,
/// <c>/api/invoicing/invoices/{id}/e-invoice</c> shows one with its attempts, and <c>/submit</c> starts one that waits.
/// </summary>
internal static class EInvoiceEndpoints
{
    private const int DefaultLimit = 50;
    private const int MaxLimit = 100;

    public static RouteGroupBuilder MapEInvoiceEndpoints(this RouteGroupBuilder invoicing)
    {
        invoicing.MapGet("/e-invoices", ListAsync)
            .RequireAuthorization(Permissions.InvoicesRead)
            .WithName("ListEInvoices")
            .WithSummary("Submissions of invoices to SEF, the newest invoice first, also only those with one status. Pass the previous page's 'next' as 'after' for the next page.");

        invoicing.MapGet("/invoices/{id:guid}/e-invoice", GetAsync)
            .RequireAuthorization(Permissions.InvoicesRead)
            .WithName("GetEInvoice")
            .WithSummary("How far the submission of an invoice has come, with every attempt. 404 for an invoice from before e-invoicing.");

        invoicing.MapPost("/invoices/{id:guid}/e-invoice/submit", SubmitAsync)
            .RequireAuthorization(Permissions.InvoicesWrite)
            .WithName("SubmitEInvoice")
            .WithSummary("Starts a submission that waits for the API key, was refused or got no answer. It is sent in the background.")
            .AcceptsIdempotencyKey();

        return invoicing;
    }

    private static async Task<Ok<EInvoicePage>> ListAsync(
        InvoicingDbContext db, EInvoiceStatus? status, Guid? after, int? limit, CancellationToken cancellationToken)
    {
        var size = Math.Clamp(limit ?? DefaultLimit, 1, MaxLimit);

        var query = db.EInvoiceSubmissions.AsNoTracking();
        if (status is not null)
        {
            query = query.Where(submission => submission.Status == status);
        }

        if (after is { } cursor)
        {
            query = query.Where(submission => submission.InvoiceId.CompareTo(cursor) < 0); // UUIDv7: ordered by creation time
        }

        // One more than the page size tells whether another page follows.
        var rows = await query.OrderByDescending(submission => submission.InvoiceId).Take(size + 1).ToListAsync(cancellationToken);

        var page = rows.Take(size)
            .Select(s => new EInvoiceSummaryResponse(s.InvoiceId, s.InvoiceNo, s.Status, s.SalesInvoiceId, s.RequestedBy, s.UpdatedAt))
            .ToList();
        return TypedResults.Ok(new EInvoicePage(page, rows.Count > size ? page[^1].InvoiceId : null));
    }

    private static async Task<Results<Ok<EInvoiceResponse>, NotFound>> GetAsync(Guid id, InvoicingDbContext db, CancellationToken cancellationToken)
    {
        var submission = await db.EInvoiceSubmissions.AsNoTracking().SingleOrDefaultAsync(s => s.InvoiceId == id, cancellationToken);
        if (submission is null)
        {
            return TypedResults.NotFound();
        }

        var attempts = await db.EInvoiceAttempts.AsNoTracking()
            .Where(attempt => attempt.InvoiceId == id)
            .OrderBy(attempt => attempt.Id)
            .Select(a => new EInvoiceAttemptResponse(a.RequestId, a.RequestedBy, a.Outcome, a.HttpStatus, a.ErrorCode, a.Error, a.StartedAt, a.EndedAt))
            .ToListAsync(cancellationToken);
        return TypedResults.Ok(new EInvoiceResponse(
            submission.InvoiceId, submission.InvoiceNo, submission.Status, submission.SalesInvoiceId, submission.RequestedBy, submission.UpdatedAt, attempts));
    }

    private static async Task<Results<NoContent, NotFound, ProblemHttpResult>> SubmitAsync(
        Guid id,
        InvoicingDbContext db,
        IOutbox outbox,
        IOwnCompany ownCompany,
        CrossModuleTransaction transaction,
        IdempotentResponse idempotentResponse,
        TimeProvider clock,
        ClaimsPrincipal user,
        CancellationToken cancellationToken)
    {
        var started = TypedResults.NoContent();
        ProblemHttpResult? refusal = null;

        // Before the transaction: inside it this read would need a second connection.
        var bankAccount = await ownCompany.FindMainBankAccountAsync(cancellationToken);

        // Two requests at once: the second meets a changed row, reads it again and is refused.
        var outcome = await transaction.RunAsync(async () =>
        {
            refusal = null;
            await transaction.JoinAsync(db, cancellationToken);
            var submission = await db.EInvoiceSubmissions.SingleOrDefaultAsync(s => s.InvoiceId == id, cancellationToken);
            if (submission is null)
            {
                return false;
            }

            if (!submission.CanStart)
            {
                refusal = Conflict(
                    "invoicing.e_invoice_not_waiting", "The submission is not waiting to be started.",
                    $"It is {submission.Status}. Only one that waits for the API key, was refused or got no answer can be started (BR-27).");
                return false;
            }

            if (!await db.EInvoicingKeys.AnyAsync(cancellationToken))
            {
                refusal = Conflict(
                    "invoicing.e_invoicing_key_missing", "There is no API key of SEF.", "An Admin enters it with PUT /api/invoicing/e-invoicing-key.");
                return false;
            }

            submission.Start(user.Identity?.Name ?? string.Empty, bankAccount?.AccountNo, clock.GetUtcNow());
            await db.SaveChangesAsync(cancellationToken);
            await outbox.AddAsync(SubmitEInvoice.MessageType, new SubmitEInvoice(submission.InvoiceId, submission.RequestId), cancellationToken);
            await idempotentResponse.StoreAsync(started, cancellationToken);
            return true;
        }, cancellationToken);

        return outcome switch
        {
            CrossModuleOutcome.Committed => started,
            CrossModuleOutcome.Refused when refusal is not null => refusal,
            CrossModuleOutcome.Refused => TypedResults.NotFound(),
            _ => ConcurrencyHeaders.ConcurrentUpdate(),
        };
    }

    private static ProblemHttpResult Conflict(string code, string title, string detail) =>
        TypedResults.Problem(
            statusCode: StatusCodes.Status409Conflict, title: title, detail: detail, extensions: new Dictionary<string, object?> { ["code"] = code });
}
