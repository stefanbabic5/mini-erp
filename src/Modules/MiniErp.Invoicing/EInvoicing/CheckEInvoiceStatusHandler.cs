using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using MiniErp.Platform.Outbox;

namespace MiniErp.Invoicing.EInvoicing;

/// <summary>The message in the outbox: ask SEF about this invoice or credit note.</summary>
/// <param name="SubmissionId">Called <c>invoiceId</c> in the message, as when only invoices were sent: messages can wait for days.</param>
internal sealed record CheckEInvoiceStatus([property: JsonPropertyName("invoiceId")] Guid SubmissionId)
{
    public const string MessageType = "invoicing.check-e-invoice-status";
}

/// <summary>
/// Asks for the status of one invoice or credit note whose decision the daily reading can have missed (BR-30): its first answer was lost, so
/// the buyer can have decided before we knew that SEF has it, or it is from days that SEF no longer lists.
/// </summary>
internal sealed class CheckEInvoiceStatusHandler(
    InvoicingDbContext db, EInvoicingKeyReader keys, SefClient sef, SefCircuits circuits, TimeProvider clock) : IOutboxHandler
{
    public async Task HandleAsync(OutboxDelivery delivery, CancellationToken cancellationToken)
    {
        var message = JsonSerializer.Deserialize<CheckEInvoiceStatus>(delivery.Payload, JsonSerializerOptions.Web)!;
        var submission = await db.EInvoiceSubmissions.SingleAsync(s => s.Id == message.SubmissionId, cancellationToken);
        if (submission is not { CanChangeAtSef: true, SalesInvoiceId: { } salesInvoiceId })
        {
            return; // decided meanwhile
        }

        if (await keys.FindAsync(cancellationToken) is not { } apiKey)
        {
            throw await FailedAsync(submission, EInvoicingKeyReader.Unreadable);
        }

        switch (await circuits.Status.SendAsync(() => sef.ReadStatusAsync(apiKey, salesInvoiceId, cancellationToken), cancellationToken))
        {
            case SefAnswer.Status status:
                submission.Resume();
                submission.Decide(status.Value, status.Comment, clock.GetUtcNow());
                await db.SaveChangesAsync(cancellationToken);
                return;

            case SefAnswer.Refused refused:
                throw await FailedAsync(submission, refused.Message);

            case SefAnswer.Paused paused:
                submission.Pause(clock.GetUtcNow());
                await db.SaveChangesAsync(cancellationToken);
                throw new OutboxPostponedException(SefCircuit.NobodyIsAnswered, paused.RetryAfter);

            case SefAnswer.None when circuits.Status.IsOutage(waitingSince: null):
                submission.Pause(clock.GetUtcNow()); // repeated until SEF answers, and this is where a person sees it
                await db.SaveChangesAsync(cancellationToken);
                throw new OutboxPostponedException(SefCircuit.NobodyIsAnswered, SefCircuit.WaitAfterFailure(submission.PausedSince, clock.GetUtcNow()));

            case SefAnswer.None none:
                cancellationToken.ThrowIfCancellationRequested(); // the outbox tells a stopping API from a failed attempt
                throw await FailedAsync(submission, none.Message);
        }
    }

    /// <summary>This attempt counts, so the invoice does not wait for an outage to end: after the last one the message is failed.</summary>
    private async Task<EInvoiceNotCheckedException> FailedAsync(EInvoiceSubmission submission, string reason)
    {
        submission.Resume();
        await db.SaveChangesAsync(CancellationToken.None);
        return new EInvoiceNotCheckedException(submission.DocumentNo, reason);
    }
}

internal sealed class EInvoiceNotCheckedException(string documentNo, string message) : Exception($"The status of e-invoice {documentNo} was not read: {message}");
