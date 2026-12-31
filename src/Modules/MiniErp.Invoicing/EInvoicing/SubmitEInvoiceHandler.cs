using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using MiniErp.Platform.Database;
using MiniErp.Platform.Outbox;

namespace MiniErp.Invoicing.EInvoicing;

/// <summary>The message in the outbox. The request id tells an old message from the current one.</summary>
/// <param name="SubmissionId">Called <c>invoiceId</c> in the message, as when only invoices were sent: messages can wait for days.</param>
internal sealed record SubmitEInvoice([property: JsonPropertyName("invoiceId")] Guid SubmissionId, Guid RequestId)
{
    public const string MessageType = "invoicing.submit-e-invoice";
}

/// <summary>No proper answer came, or nothing could be sent: the outbox has to try again (BR-24).</summary>
internal sealed class EInvoiceNotSentException(string documentNo, string message) : Exception($"E-invoice {documentNo}: {message}");

/// <summary>
/// Makes one attempt to send an invoice or a credit note to SEF, or to cancel an invoice there, and records how it ended
/// (BR-27, BR-33, ADR-0021, ADR-0026). It can run twice for one message: SEF recognises the repeated request id, or says that the
/// invoice is cancelled, and a submission that is already sent is left alone.
/// </summary>
internal sealed class SubmitEInvoiceHandler(
    InvoicingDbContext db, EInvoicingKeyReader keys, SefClient sef, SefCircuits circuits, CrossModuleTransaction transaction, IOutbox outbox, TimeProvider clock,
    EInvoicingMetrics metrics) : IOutboxHandler
{
    public async Task HandleAsync(OutboxDelivery delivery, CancellationToken cancellationToken)
    {
        var message = JsonSerializer.Deserialize<SubmitEInvoice>(delivery.Payload, JsonSerializerOptions.Web)!;
        var submission = await db.EInvoiceSubmissions.SingleAsync(s => s.Id == message.SubmissionId, cancellationToken);
        if (submission.RequestId != message.RequestId || submission.SettledAt is not null || submission.Status is not (EInvoiceStatus.Pending or EInvoiceStatus.Unanswered))
        {
            return; // another message has finished it, or a person has settled it
        }

        var startedAt = clock.GetUtcNow();
        if (await keys.FindAsync(cancellationToken) is not { } apiKey)
        {
            if (delivery.IsLastAttempt)
            {
                submission.WaitForApiKey(clock.GetUtcNow());
                await SaveAttemptAsync(submission, EInvoiceAttemptOutcome.NotSent, null, null, EInvoicingKeyReader.Unreadable, startedAt);
                return;
            }

            // The folder with the encryption keys may only be missing for a moment.
            await SaveAttemptAsync(submission, EInvoiceAttemptOutcome.NotSent, null, null, EInvoicingKeyReader.Unreadable, startedAt);
            throw new EInvoiceNotSentException(submission.DocumentNo, EInvoicingKeyReader.Unreadable);
        }

        // Everything that can fail here is read before the request leaves.
        var (circuit, request) = submission.Kind == EInvoiceKind.Cancellation
            ? (circuits.Cancellations, await PrepareCancellationAsync(submission, apiKey, cancellationToken))
            : (circuits.Submissions, await PrepareDocumentAsync(submission, apiKey, cancellationToken));

        var isRepeated = submission.RequestMayHaveArrived;
        var answer = await circuit.SendAsync(async () =>
        {
            // Committed on its own, on purpose: it has to be true before the request leaves.
            // The row changes every time, also twice in one moment: of two messages that send the invoice at once, the
            // one that ends first then cannot save as if there were no other.
            submission.RequestLeaves(clock.GetUtcNow());
            db.Entry(submission).Property(s => s.LastRequestAt).IsModified = true;
            await db.SaveChangesAsync(cancellationToken);
            return await request();
        }, cancellationToken);

        // Refused, also because it is cancelled already: by a request whose answer was lost, or by a person at SEF.
        var isStateKnown = false;
        if (submission.Kind == EInvoiceKind.Cancellation && answer is SefAnswer.Refused refusal)
        {
            circuit = circuits.Status;
            (answer, isStateKnown) = await FindOutWhetherCancelledAsync(refusal, submission, apiKey, cancellationToken);
        }

        switch (answer)
        {
            case SefAnswer.Paused paused:
                submission.Pause(clock.GetUtcNow());
                await db.SaveChangesAsync(cancellationToken);
                throw new OutboxPostponedException(SefCircuit.NobodyIsAnswered, paused.RetryAfter);

            case SefAnswer.Sent sent:
                if (isRepeated)
                {
                    await SaveSentAfterLostAnswerAsync(message, sent, startedAt);
                    return;
                }

                submission.Sent(sent.SalesInvoiceId, clock.GetUtcNow());
                await SaveAttemptAsync(submission, EInvoiceAttemptOutcome.Sent, sent.HttpStatus, null, null, startedAt);
                metrics.Submitted(submission);
                return;

            case SefAnswer.Cancelled cancelled:
                await SaveCancelledAsync(message, cancelled, startedAt);
                return;

            case SefAnswer.Refused refused:
                // Not an exception: the outbox would send the same request again and get the same answer.
                // After an earlier request it does not say that SEF has no invoice from that one.
                if (isRepeated && !isStateKnown)
                {
                    submission.Unanswered(clock.GetUtcNow());
                }
                else
                {
                    submission.Refused(clock.GetUtcNow());
                }

                await SaveAttemptAsync(submission, EInvoiceAttemptOutcome.Refused, refused.HttpStatus, refused.Code, refused.Message, startedAt);
                return;

            case SefAnswer.None none:
                if (none.NeverLeft && !isRepeated)
                {
                    submission.FirstRequestNeverLeft();
                }

                // An outage, not a problem of this invoice: also its last attempt is not lost (BR-29).
                if (circuit.IsOutage(submission.PausedSince))
                {
                    submission.Pause(clock.GetUtcNow());
                    await SaveAttemptAsync(submission, EInvoiceAttemptOutcome.NoAnswer, none.HttpStatus, null, none.Message, startedAt);

                    throw new OutboxPostponedException(SefCircuit.NobodyIsAnswered, SefCircuit.WaitAfterFailure(submission.PausedSince, clock.GetUtcNow()));
                }

                submission.Resume();
                if (delivery.IsLastAttempt)
                {
                    submission.Unanswered(clock.GetUtcNow());
                }

                await SaveAttemptAsync(submission, EInvoiceAttemptOutcome.NoAnswer, none.HttpStatus, null, none.Message, startedAt);
                cancellationToken.ThrowIfCancellationRequested(); // the outbox tells a stopping API from a failed attempt
                throw new EInvoiceNotSentException(submission.DocumentNo, none.Message);
        }
    }

    private async Task<Func<Task<SefAnswer>>> PrepareDocumentAsync(EInvoiceSubmission submission, string apiKey, CancellationToken cancellationToken)
    {
        byte[] ubl;
        if (submission.Kind == EInvoiceKind.CreditNote)
        {
            var memo = await db.CreditMemos.AsNoTracking()
                .Include(m => m.Lines)
                .Include(m => m.VatAmounts)
                .AsSplitQuery()
                .SingleAsync(m => m.Id == submission.CreditMemoId, cancellationToken);
            ubl = EInvoiceDocument.Create(memo, submission.BankAccountNo);
        }
        else
        {
            var invoice = await db.Invoices.AsNoTracking()
                .Include(i => i.Lines).ThenInclude(line => line.Shipments)
                .Include(i => i.VatAmounts)
                .AsSplitQuery()
                .SingleAsync(i => i.Id == submission.InvoiceId, cancellationToken);
            ubl = EInvoiceDocument.Create(invoice, submission.BankAccountNo);
        }

        return () => sef.SubmitAsync(apiKey, submission.RequestId, ubl, cancellationToken);
    }

    private async Task<Func<Task<SefAnswer>>> PrepareCancellationAsync(EInvoiceSubmission submission, string apiKey, CancellationToken cancellationToken)
    {
        var salesInvoiceId = await FindSalesInvoiceIdAsync(submission, cancellationToken);
        var memo = await db.CreditMemos.AsNoTracking()
            .Where(m => m.Id == submission.CreditMemoId)
            .Select(m => new { m.No, m.Reason })
            .SingleAsync(cancellationToken);
        return () => sef.CancelAsync(apiKey, salesInvoiceId, memo.No, memo.Reason, cancellationToken);
    }

    /// <summary>A cancellation exists only for an invoice that SEF has.</summary>
    private async Task<long> FindSalesInvoiceIdAsync(EInvoiceSubmission submission, CancellationToken cancellationToken) =>
        (await db.EInvoiceSubmissions.AsNoTracking().Where(s => s.Id == submission.InvoiceId).Select(s => s.SalesInvoiceId).SingleAsync(cancellationToken))!.Value;

    /// <summary>What SEF says about the invoice counts, not why it refused. The state is known when it says so.</summary>
    private async Task<(SefAnswer Answer, bool IsStateKnown)> FindOutWhetherCancelledAsync(
        SefAnswer.Refused refused, EInvoiceSubmission submission, string apiKey, CancellationToken cancellationToken)
    {
        var salesInvoiceId = await FindSalesInvoiceIdAsync(submission, CancellationToken.None); // the refusal must not be lost
        return await circuits.Status.SendAsync(() => sef.ReadStatusAsync(apiKey, salesInvoiceId, cancellationToken), cancellationToken) switch
        {
            SefAnswer.Status status when SefClient.IsCancelled(status.Value) => (new SefAnswer.Cancelled(refused.HttpStatus), true),
            SefAnswer.Status => (refused, true),
            SefAnswer.Refused => (refused, false),
            // Also when the status is not asked for during an outage: the refusal is recorded, and the attempt repeated.
            _ => (new SefAnswer.None(refused.HttpStatus, $"{refused.Message} Whether the invoice is cancelled, SEF did not say."), false),
        };
    }

    /// <summary>
    /// SEF may have it since the first request, and the buyer may have decided on a day whose changes are read already. So
    /// its status is asked for, by a message that exists exactly when the invoice is saved as sent.
    /// </summary>
    private async Task SaveSentAfterLostAnswerAsync(SubmitEInvoice message, SefAnswer.Sent sent, DateTimeOffset startedAt)
    {
        EInvoiceSubmission submission = null!;
        var outcome = await transaction.RunAsync(async () =>
        {
            await transaction.JoinAsync(db, CancellationToken.None);
            submission = await db.EInvoiceSubmissions.SingleAsync(s => s.Id == message.SubmissionId, CancellationToken.None);
            if (submission.RequestId != message.RequestId || submission.Status is not (EInvoiceStatus.Pending or EInvoiceStatus.Unanswered))
            {
                return false; // another message has finished it
            }

            submission.Sent(sent.SalesInvoiceId, clock.GetUtcNow());
            await SaveAttemptAsync(submission, EInvoiceAttemptOutcome.Sent, sent.HttpStatus, null, null, startedAt);
            await outbox.AddAsync(CheckEInvoiceStatus.MessageType, new CheckEInvoiceStatus(message.SubmissionId), CancellationToken.None);
            return true;
        }, CancellationToken.None);
        if (outcome == CrossModuleOutcome.Conflict)
        {
            throw new InvalidOperationException("The submission was being changed at the same time."); // the repeated request gets the same answer
        }

        if (outcome == CrossModuleOutcome.Committed)
        {
            metrics.Submitted(submission);
        }
    }

    /// <summary>
    /// The cancellation and the invoice end together. In a transaction that is repeated when the invoice's row changes at the
    /// same moment, e.g. because the buyer's decision is read: after the last attempt nobody would find out again.
    /// </summary>
    private async Task SaveCancelledAsync(SubmitEInvoice message, SefAnswer.Cancelled cancelled, DateTimeOffset startedAt)
    {
        EInvoiceSubmission submission = null!;
        var outcome = await transaction.RunAsync(async () =>
        {
            await transaction.JoinAsync(db, CancellationToken.None);
            submission = await db.EInvoiceSubmissions.SingleAsync(s => s.Id == message.SubmissionId, CancellationToken.None);
            if (submission.RequestId != message.RequestId || submission.Status is not (EInvoiceStatus.Pending or EInvoiceStatus.Unanswered))
            {
                return false; // another message has finished it
            }

            var ofInvoice = await db.EInvoiceSubmissions.SingleAsync(s => s.Id == submission.InvoiceId, CancellationToken.None);
            ofInvoice.Cancelled(clock.GetUtcNow());
            submission.Cancelled(clock.GetUtcNow());
            await SaveAttemptAsync(submission, EInvoiceAttemptOutcome.Sent, cancelled.HttpStatus, null, null, startedAt);
            return true;
        }, CancellationToken.None);
        if (outcome == CrossModuleOutcome.Conflict)
        {
            throw new InvalidOperationException("The submissions were being changed at the same time."); // the repeat finds out again
        }

        if (outcome == CrossModuleOutcome.Committed)
        {
            metrics.Submitted(submission);
        }
    }

    // The attempt and the new status in one SaveChanges. Not cancelled: what SEF answered must not be lost.
    private async Task SaveAttemptAsync(
        EInvoiceSubmission submission, EInvoiceAttemptOutcome outcome, int? httpStatus, string? errorCode, string? error, DateTimeOffset startedAt)
    {
        db.EInvoiceAttempts.Add(new EInvoiceAttempt(submission, outcome, httpStatus, errorCode, error, startedAt, clock.GetUtcNow()));
        await db.SaveChangesAsync(CancellationToken.None);
    }
}
