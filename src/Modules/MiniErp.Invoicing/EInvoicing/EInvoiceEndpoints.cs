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
    Guid InvoiceId, string InvoiceNo, EInvoiceStatus Status, long? SalesInvoiceId, string RequestedBy, DateTimeOffset UpdatedAt,
    DateTimeOffset? PausedSince, string? DecisionComment, IReadOnlyList<EInvoiceAttemptResponse> Attempts);

/// <param name="PausedSince">Since when it waits because SEF answers nobody (BR-29). It is sent, or asked about when it is sent already, by itself afterwards.</param>
/// <param name="DecisionComment">What the buyer wrote when they accepted or rejected it (BR-30).</param>
internal sealed record EInvoiceSummaryResponse(
    Guid InvoiceId, string InvoiceNo, EInvoiceStatus Status, long? SalesInvoiceId, string RequestedBy, DateTimeOffset UpdatedAt,
    DateTimeOffset? PausedSince, string? DecisionComment)
{
    public static EInvoiceSummaryResponse From(EInvoiceSubmission s) =>
        new(s.InvoiceId, s.InvoiceNo, s.Status, s.SalesInvoiceId, s.RequestedBy, s.UpdatedAt, s.PausedSince, s.DecisionComment);
}

/// <param name="Next">Pass it as <c>after</c> to get the next page; null on the last page.</param>
internal sealed record EInvoicePage(IReadOnlyList<EInvoiceSummaryResponse> EInvoices, Guid? Next);

/// <summary>
/// The submission of a posted invoice to SEF (BR-27): <c>/api/invoicing/e-invoices</c> lists them,
/// <c>/api/invoicing/invoices/{id}/e-invoice</c> shows one with its attempts, <c>/submit</c> starts one that waits, and
/// <c>/confirm-not-received</c> sends an unanswered one as new. What the buyer decided: <see cref="EInvoiceStatusEndpoints"/>.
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

        invoicing.MapPost("/invoices/{id:guid}/e-invoice/confirm-not-received", ConfirmNotReceivedAsync)
            .RequireAuthorization(Permissions.InvoicesWrite)
            .WithName("ConfirmEInvoiceNotReceived")
            .WithSummary("For an unanswered submission, after someone has looked at SEF and did not find the invoice: sends it as a new one. If SEF does have it, it can get it twice.")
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
            .Select(EInvoiceSummaryResponse.From)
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
            submission.InvoiceId, submission.InvoiceNo, submission.Status, submission.SalesInvoiceId, submission.RequestedBy, submission.UpdatedAt, submission.PausedSince, submission.DecisionComment, attempts));
    }

    private static Task<Results<NoContent, NotFound, ProblemHttpResult>> SubmitAsync(
        Guid id,
        InvoicingDbContext db,
        IOutbox outbox,
        IOwnCompany ownCompany,
        CrossModuleTransaction transaction,
        IdempotentResponse idempotentResponse,
        TimeProvider clock,
        ClaimsPrincipal user,
        CancellationToken cancellationToken) =>
        StartAsync(id, db, outbox, ownCompany, transaction, idempotentResponse, clock, user, confirmedNotReceived: false, cancellationToken);

    private static Task<Results<NoContent, NotFound, ProblemHttpResult>> ConfirmNotReceivedAsync(
        Guid id,
        InvoicingDbContext db,
        IOutbox outbox,
        IOwnCompany ownCompany,
        CrossModuleTransaction transaction,
        IdempotentResponse idempotentResponse,
        TimeProvider clock,
        ClaimsPrincipal user,
        CancellationToken cancellationToken) =>
        StartAsync(id, db, outbox, ownCompany, transaction, idempotentResponse, clock, user, confirmedNotReceived: true, cancellationToken);

    private static async Task<Results<NoContent, NotFound, ProblemHttpResult>> StartAsync(
        Guid id,
        InvoicingDbContext db,
        IOutbox outbox,
        IOwnCompany ownCompany,
        CrossModuleTransaction transaction,
        IdempotentResponse idempotentResponse,
        TimeProvider clock,
        ClaimsPrincipal user,
        bool confirmedNotReceived,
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

            if (confirmedNotReceived && submission.Status != EInvoiceStatus.Unanswered)
            {
                refusal = Conflict(
                    "invoicing.e_invoice_not_unanswered", "The submission is not unanswered.",
                    $"It is {submission.Status}. Only for one that got no answer can a person confirm that SEF does not have it (BR-27).");
                return false;
            }

            if (confirmedNotReceived && submission.MayBeOnItsWay(clock.GetUtcNow()))
            {
                refusal = Conflict(
                    "invoicing.e_invoice_sent_just_now", "A request may still be on its way to SEF.", "Look at SEF again two minutes after the last attempt.");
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

            var userName = user.Identity?.Name ?? string.Empty;
            var now = clock.GetUtcNow();
            if (confirmedNotReceived)
            {
                db.EInvoiceAttempts.Add(EInvoiceAttempt.ConfirmedNotReceived(submission, userName, now));
                submission.StartAsNew(userName, bankAccount?.AccountNo, now);
            }
            else
            {
                submission.Start(userName, bankAccount?.AccountNo, now);
            }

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
