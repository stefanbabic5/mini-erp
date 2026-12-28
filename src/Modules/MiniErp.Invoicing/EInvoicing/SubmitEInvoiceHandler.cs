using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using MiniErp.Platform.Outbox;

namespace MiniErp.Invoicing.EInvoicing;

/// <summary>The message in the outbox. The request id tells an old message from the current one.</summary>
internal sealed record SubmitEInvoice(Guid InvoiceId, Guid RequestId)
{
    public const string MessageType = "invoicing.submit-e-invoice";
}

/// <summary>No proper answer came, or nothing could be sent: the outbox has to try again (BR-24).</summary>
internal sealed class EInvoiceNotSentException(string invoiceNo, string message) : Exception($"E-invoice {invoiceNo}: {message}");

/// <summary>
/// Makes one attempt to send an invoice to SEF and records how it ended (BR-27, ADR-0021). It can run twice for one
/// message: SEF recognises the repeated request id, and a submission that is already sent is left alone.
/// </summary>
internal sealed class SubmitEInvoiceHandler(InvoicingDbContext db, EInvoicingKeyProtector protector, SefClient sef, TimeProvider clock) : IOutboxHandler
{
    public async Task HandleAsync(OutboxDelivery delivery, CancellationToken cancellationToken)
    {
        var message = JsonSerializer.Deserialize<SubmitEInvoice>(delivery.Payload, JsonSerializerOptions.Web)!;
        var submission = await db.EInvoiceSubmissions.SingleAsync(s => s.InvoiceId == message.InvoiceId, cancellationToken);
        if (submission.RequestId != message.RequestId || submission.Status is not (EInvoiceStatus.Pending or EInvoiceStatus.Unanswered))
        {
            return; // another message has finished it
        }

        var startedAt = clock.GetUtcNow();
        if (await FindApiKeyAsync(cancellationToken) is not { } apiKey)
        {
            const string Unreadable = "The saved API key cannot be read: the encryption keys are missing. If they are lost, an Admin has to enter it again.";
            if (delivery.IsLastAttempt)
            {
                submission.WaitForApiKey(clock.GetUtcNow());
                await SaveAttemptAsync(submission, EInvoiceAttemptOutcome.NotSent, null, null, Unreadable, startedAt);
                return;
            }

            // The folder with the encryption keys may only be missing for a moment.
            await SaveAttemptAsync(submission, EInvoiceAttemptOutcome.NotSent, null, null, Unreadable, startedAt);
            throw new EInvoiceNotSentException(submission.InvoiceNo, Unreadable);
        }

        var invoice = await db.Invoices.AsNoTracking()
            .Include(i => i.Lines).ThenInclude(line => line.Shipments)
            .Include(i => i.VatAmounts)
            .AsSplitQuery()
            .SingleAsync(i => i.Id == message.InvoiceId, cancellationToken);
        var ubl = EInvoiceDocument.Create(invoice, submission.BankAccountNo);

        // Committed on its own, on purpose: it has to be true before the request leaves.
        var isRepeated = submission.RequestMayHaveArrived;
        if (!isRepeated)
        {
            submission.RequestLeaves();
            await db.SaveChangesAsync(cancellationToken);
        }

        switch (await sef.SubmitAsync(apiKey, submission.RequestId, ubl, cancellationToken))
        {
            case SefAnswer.Sent sent:
                submission.Sent(sent.SalesInvoiceId, clock.GetUtcNow());
                await SaveAttemptAsync(submission, EInvoiceAttemptOutcome.Sent, sent.HttpStatus, null, null, startedAt);
                return;

            case SefAnswer.Refused refused:
                // Not an exception: the outbox would send the same request again and get the same answer.
                // After an earlier request it does not say that SEF has no invoice from that one.
                if (isRepeated)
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
                if (delivery.IsLastAttempt)
                {
                    submission.Unanswered(clock.GetUtcNow());
                }

                await SaveAttemptAsync(submission, EInvoiceAttemptOutcome.NoAnswer, none.HttpStatus, null, none.Message, startedAt);
                cancellationToken.ThrowIfCancellationRequested(); // the outbox tells a stopping API from a failed attempt
                throw new EInvoiceNotSentException(invoice.No, none.Message);
        }
    }

    private async Task<string?> FindApiKeyAsync(CancellationToken cancellationToken)
    {
        var key = await db.EInvoicingKeys.AsNoTracking().SingleOrDefaultAsync(cancellationToken);
        if (key is null)
        {
            return null;
        }

        try
        {
            return protector.Decrypt(key.Encrypted);
        }
        catch (CryptographicException)
        {
            return null; // encrypted with keys that this installation does not have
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
