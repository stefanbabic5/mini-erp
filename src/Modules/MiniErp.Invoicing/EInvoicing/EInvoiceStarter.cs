using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using MiniErp.Platform.Companies;
using MiniErp.Platform.Database;
using MiniErp.Platform.Http;
using MiniErp.Platform.Idempotency;
using MiniErp.Platform.Outbox;

namespace MiniErp.Invoicing.EInvoicing;

/// <summary>Starts a submission that waits, of an invoice or of a credit memo (BR-27, BR-33): the message in the outbox makes the attempts.</summary>
internal sealed class EInvoiceStarter(
    InvoicingDbContext db, IOutbox outbox, IOwnCompany ownCompany, CrossModuleTransaction transaction, IdempotentResponse idempotentResponse, TimeProvider clock)
{
    /// <param name="ofDocument">Which submission: <see cref="EInvoiceQueries"/>.</param>
    /// <param name="confirmedNotReceived">A person has looked at SEF and did not find it, so it is sent as a new one.</param>
    public async Task<Results<NoContent, NotFound, ProblemHttpResult>> StartAsync(
        IQueryable<EInvoiceSubmission> ofDocument, string userName, bool confirmedNotReceived, CancellationToken cancellationToken)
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
            var submission = await ofDocument.SingleOrDefaultAsync(cancellationToken);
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
                    $"It is {submission.Status}. Only one that waits for the API key, was refused or got no answer, and that nobody has settled, can be started (BR-27).");
                return false;
            }

            if (!await db.EInvoicingKeys.AnyAsync(cancellationToken))
            {
                refusal = Conflict(
                    "invoicing.e_invoicing_key_missing", "There is no API key of SEF.", "An Admin enters it with PUT /api/invoicing/e-invoicing-key.");
                return false;
            }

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
            await outbox.AddAsync(SubmitEInvoice.MessageType, new SubmitEInvoice(submission.Id, submission.RequestId), cancellationToken);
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
