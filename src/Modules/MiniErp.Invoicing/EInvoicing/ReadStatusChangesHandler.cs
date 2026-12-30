using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using MiniErp.Platform.Database;
using MiniErp.Platform.Outbox;
using MiniErp.Platform.Time;

namespace MiniErp.Invoicing.EInvoicing;

/// <summary>The message in the outbox: read what changed at SEF on this day.</summary>
internal sealed record ReadStatusChanges(DateOnly Day)
{
    public const string MessageType = "invoicing.read-status-changes";
}

internal sealed class StatusChangesNotReadException(DateOnly day, string message) : Exception($"The changes of {day:yyyy-MM-dd} were not read: {message}");

/// <summary>
/// Reads one day of changes for one company, and leaves the message for the next day (BR-30, ADR-0024). So there is always
/// one message per company, and missed days follow each other at once. A day that cannot be read is tried again the day after.
/// </summary>
internal sealed class ReadStatusChangesHandler(
    InvoicingDbContext db, EInvoicingKeyReader keys, SefClient sef, SefCircuits circuits, CrossModuleTransaction transaction, IOutbox outbox, TimeProvider clock,
    ILogger<ReadStatusChangesHandler> logger) : IOutboxHandler
{
    public async Task HandleAsync(OutboxDelivery delivery, CancellationToken cancellationToken)
    {
        var message = JsonSerializer.Deserialize<ReadStatusChanges>(delivery.Payload, JsonSerializerOptions.Web)!;
        try
        {
            await ReadAsync(message, cancellationToken);
        }
        catch (Exception exception) when (delivery.IsLastAttempt && exception is not OutboxPostponedException)
        {
            // Whatever went wrong, also when the API is stopping: a failed message would leave no next one.
            logger.LogError(exception, "The changes of {Day} were not read. They are read tomorrow.", message.Day);
            await TryAgainTomorrowAsync(
                message, exception is StatusChangesNotReadException ? exception.Message : "An error in this system, not at SEF. The log of the API says which.");
        }
    }

    private async Task ReadAsync(ReadStatusChanges message, CancellationToken cancellationToken)
    {
        if (!await db.EInvoiceStatusReadings.AnyAsync(reading => reading.NextDay == message.Day, cancellationToken))
        {
            return; // another delivery has read it
        }

        var now = clock.GetUtcNow();
        var today = BusinessCalendar.DateOf(now);
        if (message.Day >= today)
        {
            throw new OutboxPostponedException("The day is not over yet.", EInvoiceStatusReading.DueAt(message.Day) - now);
        }

        if (await keys.FindAsync(cancellationToken) is not { } apiKey)
        {
            await TryAgainTomorrowAsync(message, EInvoicingKeyReader.Unreadable);
            return;
        }

        var oldest = today.AddDays(-EInvoiceStatusReading.MaxDaysBack);
        var day = message.Day < oldest ? oldest : message.Day;
        switch (await circuits.Changes.SendAsync(() => sef.ReadChangesAsync(apiKey, day, cancellationToken), cancellationToken))
        {
            case SefAnswer.Changes changes:
                await SaveAsync(message, day, changes.List, cancellationToken);
                return;

            case SefAnswer.Refused refused:
                await TryAgainTomorrowAsync(message, refused.Message);
                return;

            case SefAnswer.Paused paused:
                await SaveReasonAsync(reading => reading.Error is null, SefCircuit.NobodyIsAnswered, cancellationToken);
                throw new OutboxPostponedException(SefCircuit.NobodyIsAnswered, paused.RetryAfter);

            case SefAnswer.None none:
                // SEF may fail only at this request, so the reason has to be seen while it is repeated.
                await SaveReasonAsync(_ => true, none.Message, cancellationToken);
                if (circuits.Changes.IsOutage(waitingSince: null))
                {
                    throw new OutboxPostponedException(
                        SefCircuit.NobodyIsAnswered, SefCircuit.WaitAfterFailure(EInvoiceStatusReading.DueAt(message.Day), clock.GetUtcNow()));
                }

                throw new StatusChangesNotReadException(day, none.Message);
        }
    }

    private async Task SaveReasonAsync(Func<EInvoiceStatusReading, bool> condition, string reason, CancellationToken cancellationToken)
    {
        var reading = await db.EInvoiceStatusReadings.SingleAsync(cancellationToken);
        if (condition(reading))
        {
            reading.Failed(reason);
            await db.SaveChangesAsync(cancellationToken);
        }
    }

    private Task SaveAsync(ReadStatusChanges message, DateOnly day, IReadOnlyList<SefStatusChange> changes, CancellationToken cancellationToken) =>
        FinishAsync(message, async reading =>
        {
            var byDocument = changes.ToLookup(change => (long?)change.SalesInvoiceId);
            var ids = byDocument.Select(document => document.Key).ToList();
            var submissions = await db.EInvoiceSubmissions
                .CanChangeAtSef()
                .Where(s => ids.Contains(s.SalesInvoiceId))
                .OrderBy(s => s.Id)
                .ToListAsync(cancellationToken);
            foreach (var submission in submissions)
            {
                // In the order of SEF: a credit note can be accepted and cancelled on one day.
                foreach (var change in byDocument[submission.SalesInvoiceId])
                {
                    submission.Decide(change.Status, change.Comment, clock.GetUtcNow());
                }
            }

            if (day != message.Day)
            {
                await AskAboutOlderAsync(day, cancellationToken);
            }

            reading.HasRead(day, clock.GetUtcNow());
            return (new ReadStatusChanges(reading.NextDay), EInvoiceStatusReading.DueAt(reading.NextDay));
        }, cancellationToken);

    /// <summary>The days before <paramref name="firstDay"/> were never read, and SEF no longer lists them: a message for each submission that can still change.</summary>
    private async Task AskAboutOlderAsync(DateOnly firstDay, CancellationToken cancellationToken)
    {
        var before = BusinessCalendar.At(firstDay, TimeOnly.MinValue);
        var open = await db.EInvoiceSubmissions
            .CanChangeAtSef()
            .Where(s => s.UpdatedAt < before)
            .OrderBy(s => s.Id)
            .Select(s => s.Id)
            .ToListAsync(cancellationToken);
        foreach (var submissionId in open)
        {
            await outbox.AddAsync(CheckEInvoiceStatus.MessageType, new CheckEInvoiceStatus(submissionId), cancellationToken);
        }
    }

    // Not cancelled: without the next message nothing would be read any more.
    private Task TryAgainTomorrowAsync(ReadStatusChanges message, string error) =>
        FinishAsync(message, reading =>
        {
            reading.Failed(error);
            return Task.FromResult((message, EInvoiceStatusReading.DueAt(BusinessCalendar.Today(clock))));
        }, CancellationToken.None);

    /// <summary>What was read, how far, and the next message in one transaction.</summary>
    private async Task FinishAsync(
        ReadStatusChanges message, Func<EInvoiceStatusReading, Task<(ReadStatusChanges Next, DateTimeOffset DueAt)>> change, CancellationToken cancellationToken)
    {
        var outcome = await transaction.RunAsync(async () =>
        {
            await transaction.JoinAsync(db, cancellationToken);
            var reading = await db.EInvoiceStatusReadings.SingleAsync(cancellationToken);
            if (reading.NextDay != message.Day)
            {
                return false; // another delivery was faster, and left the next message
            }

            var (next, dueAt) = await change(reading);
            await db.SaveChangesAsync(cancellationToken);
            await outbox.AddAsync(ReadStatusChanges.MessageType, next, dueAt, cancellationToken);
            return true;
        }, cancellationToken);
        if (outcome == CrossModuleOutcome.Conflict)
        {
            throw new StatusChangesNotReadException(message.Day, "The invoices were being changed at the same time.");
        }
    }
}
