using System.Security.Claims;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using MiniErp.Platform.Database;
using MiniErp.Platform.Http;
using MiniErp.Platform.Idempotency;
using MiniErp.Platform.Security;

namespace MiniErp.Invoicing.EInvoicing;

/// <summary>
/// What a credit memo did at SEF (BR-33), under <c>/api/invoicing/credit-memos/{id}/e-invoice</c>: the same actions as for an
/// invoice, and <c>/settle</c> for a credit note that did not succeed (BR-34).
/// </summary>
internal static class CreditMemoEInvoiceEndpoints
{
    public static RouteGroupBuilder MapCreditMemoEInvoiceEndpoints(this RouteGroupBuilder invoicing)
    {
        invoicing.MapGet("/credit-memos/{id:guid}/e-invoice", GetAsync)
            .RequireAuthorization(Permissions.InvoicesRead)
            .WithName("GetCreditMemoEInvoice")
            .WithSummary("How far a credit memo has come at SEF, with every attempt. 404 when SEF never had its invoice, so there is nothing to correct.");

        invoicing.MapPost("/credit-memos/{id:guid}/e-invoice/submit", SubmitAsync)
            .RequireAuthorization(Permissions.InvoicesWrite)
            .WithName("SubmitCreditMemoEInvoice")
            .WithSummary("Starts a submission that waits for the API key, was refused or got no answer. It is sent in the background.")
            .AcceptsIdempotencyKey();

        invoicing.MapPost("/credit-memos/{id:guid}/e-invoice/confirm-not-received", ConfirmNotReceivedAsync)
            .RequireAuthorization(Permissions.InvoicesWrite)
            .WithName("ConfirmCreditMemoEInvoiceNotReceived")
            .WithSummary("For an unanswered submission, after someone has looked at SEF and did not find it: sends it as a new one. If SEF does have it, it can get it twice.")
            .AcceptsIdempotencyKey();

        invoicing.MapPost("/credit-memos/{id:guid}/e-invoice/check-status", CheckAsync)
            .RequireAuthorization(Permissions.InvoicesWrite)
            .WithName("CheckCreditMemoEInvoiceStatus")
            .WithSummary("Asks SEF now whether the buyer has decided about a sent credit memo, instead of waiting for the next morning.")
            .AcceptsIdempotencyKey();

        invoicing.MapPost("/credit-memos/{id:guid}/e-invoice/settle", SettleAsync)
            .RequireAuthorization(Permissions.InvoicesWrite)
            .WithName("SettleCreditMemoEInvoice")
            .WithSummary("Confirms that a credit memo that the buyer rejected, that was cancelled at SEF, or that SEF refused or did not answer, is settled with the buyer. Its invoice can be credited, and the goods invoiced, again.")
            .AcceptsIdempotencyKey();

        return invoicing;
    }

    private static async Task<Results<Ok<EInvoiceResponse>, NotFound>> GetAsync(Guid id, InvoicingDbContext db, CancellationToken cancellationToken) =>
        await EInvoiceResponse.FindAsync(db, db.EInvoiceSubmissions.OfCreditMemo(id), cancellationToken) is { } response
            ? TypedResults.Ok(response)
            : TypedResults.NotFound();

    private static Task<Results<NoContent, NotFound, ProblemHttpResult>> SubmitAsync(
        Guid id, InvoicingDbContext db, EInvoiceStarter starter, ClaimsPrincipal user, CancellationToken cancellationToken) =>
        starter.StartAsync(db.EInvoiceSubmissions.OfCreditMemo(id), user.Identity?.Name ?? string.Empty, confirmedNotReceived: false, cancellationToken);

    private static Task<Results<NoContent, NotFound, ProblemHttpResult>> ConfirmNotReceivedAsync(
        Guid id, InvoicingDbContext db, EInvoiceStarter starter, ClaimsPrincipal user, CancellationToken cancellationToken) =>
        starter.StartAsync(db.EInvoiceSubmissions.OfCreditMemo(id), user.Identity?.Name ?? string.Empty, confirmedNotReceived: true, cancellationToken);

    private static Task<Results<Ok<EInvoiceSummaryResponse>, NotFound, ProblemHttpResult>> CheckAsync(
        Guid id, InvoicingDbContext db, EInvoiceStatusChecker checker, CancellationToken cancellationToken) =>
        checker.CheckAsync(db.EInvoiceSubmissions.OfCreditMemo(id), cancellationToken);

    private static async Task<Results<NoContent, NotFound, ProblemHttpResult>> SettleAsync(
        Guid id,
        InvoicingDbContext db,
        CrossModuleTransaction transaction,
        IdempotentResponse idempotentResponse,
        TimeProvider clock,
        ClaimsPrincipal user,
        CancellationToken cancellationToken)
    {
        var settled = TypedResults.NoContent();
        ProblemHttpResult? refusal = null;
        var outcome = await transaction.RunAsync(async () =>
        {
            refusal = null;
            await transaction.JoinAsync(db, cancellationToken);
            var submission = await db.EInvoiceSubmissions.OfCreditMemo(id).SingleOrDefaultAsync(cancellationToken);
            if (submission is null)
            {
                return false;
            }

            if (!submission.CanSettle)
            {
                refusal = NotRejected(submission);
                return false;
            }

            // Its answer may still come, and would be lost.
            if (submission.Status == EInvoiceStatus.Unanswered && submission.MayBeOnItsWay(clock.GetUtcNow()))
            {
                refusal = Conflict("invoicing.e_invoice_sent_just_now", "A request may still be on its way to SEF.", "Look at SEF again two minutes after the last attempt.");
                return false;
            }

            submission.Settle(user.Identity?.Name ?? string.Empty, clock.GetUtcNow());
            await db.SaveChangesAsync(cancellationToken);
            await idempotentResponse.StoreAsync(settled, cancellationToken);
            return true;
        }, cancellationToken);

        return outcome switch
        {
            CrossModuleOutcome.Committed => settled,
            CrossModuleOutcome.Refused when refusal is not null => refusal,
            CrossModuleOutcome.Refused => TypedResults.NotFound(),
            _ => ConcurrencyHeaders.ConcurrentUpdate(),
        };
    }

    private static ProblemHttpResult NotRejected(EInvoiceSubmission submission) =>
        Conflict(
            "invoicing.nothing_to_settle", "There is nothing to settle.",
            submission.SettledAt is not null
                ? "It is settled already."
                : $"The submission is a {submission.Kind} that is {submission.Status}. A person settles only a credit note that is Rejected, Cancelled, Refused or Unanswered; a cancellation is started again (BR-34).");

    private static ProblemHttpResult Conflict(string code, string title, string detail) =>
        TypedResults.Problem(
            statusCode: StatusCodes.Status409Conflict, title: title, detail: detail, extensions: new Dictionary<string, object?> { ["code"] = code });
}
