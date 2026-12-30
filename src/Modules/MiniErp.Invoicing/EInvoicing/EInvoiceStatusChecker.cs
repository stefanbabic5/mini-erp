using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using MiniErp.Platform.Database;
using MiniErp.Platform.Http;
using MiniErp.Platform.Idempotency;

namespace MiniErp.Invoicing.EInvoicing;

/// <summary>Asks SEF now what the buyer decided about an invoice or a credit memo (BR-30).</summary>
internal sealed class EInvoiceStatusChecker(
    InvoicingDbContext db, EInvoicingKeyReader keys, SefClient sef, SefCircuits circuits, CrossModuleTransaction transaction, IdempotentResponse idempotentResponse, TimeProvider clock)
{
    /// <param name="ofDocument">Which submission: <see cref="EInvoiceQueries"/>.</param>
    public async Task<Results<Ok<EInvoiceSummaryResponse>, NotFound, ProblemHttpResult>> CheckAsync(
        IQueryable<EInvoiceSubmission> ofDocument, CancellationToken cancellationToken)
    {
        var found = await ofDocument.AsNoTracking().SingleOrDefaultAsync(cancellationToken);
        if (found is null)
        {
            return TypedResults.NotFound();
        }

        if (found.Status is not (EInvoiceStatus.Sent or EInvoiceStatus.Accepted or EInvoiceStatus.Rejected or EInvoiceStatus.Cancelled))
        {
            return Problem(
                StatusCodes.Status409Conflict, "invoicing.e_invoice_not_sent", "SEF does not have the document, as far as we know.",
                $"The submission is {found.Status}. Only about a sent one can the buyer have decided (BR-30).");
        }

        // SEF is asked with no transaction open: the answer can take as long as EInvoicing:Timeout.
        SefAnswer.Status? status = null;
        if (found.CanChangeAtSef)
        {
            if (await keys.FindAsync(cancellationToken) is not { } apiKey)
            {
                return Problem(StatusCodes.Status409Conflict, "invoicing.e_invoicing_key_missing", "There is no usable API key of SEF.", EInvoicingKeyReader.Unreadable);
            }

            var answer = await circuits.Status.SendAsync(() => sef.ReadStatusAsync(apiKey, found.SalesInvoiceId!.Value, cancellationToken), cancellationToken);
            switch (answer)
            {
                case SefAnswer.Status given:
                    status = given;
                    break;
                case SefAnswer.Refused refused:
                    return Problem(StatusCodes.Status502BadGateway, "invoicing.sef_refused", "SEF refused to give the status.", refused.Message);
                default:
                    return Problem(
                        StatusCodes.Status503ServiceUnavailable, "invoicing.sef_does_not_answer", "SEF does not answer at the moment.",
                        "Try again later. The decision is also read by itself, the morning after it was made.");
            }
        }

        Ok<EInvoiceSummaryResponse>? result = null;
        var outcome = await transaction.RunAsync(async () =>
        {
            await transaction.JoinAsync(db, cancellationToken);
            var submission = await ofDocument.SingleAsync(cancellationToken);
            if (status is not null)
            {
                submission.Resume();
                submission.Decide(status.Value, status.Comment, clock.GetUtcNow());
                await db.SaveChangesAsync(cancellationToken);
            }

            result = TypedResults.Ok(EInvoiceSummaryResponse.From(submission));
            await idempotentResponse.StoreAsync(result, cancellationToken);
            return true;
        }, cancellationToken);

        return outcome == CrossModuleOutcome.Committed ? result! : ConcurrencyHeaders.ConcurrentUpdate();
    }

    private static ProblemHttpResult Problem(int statusCode, string code, string title, string detail) =>
        TypedResults.Problem(statusCode: statusCode, title: title, detail: detail, extensions: new Dictionary<string, object?> { ["code"] = code });
}
