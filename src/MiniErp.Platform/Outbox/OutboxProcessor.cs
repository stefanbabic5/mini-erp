using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MiniErp.Platform.Security;

namespace MiniErp.Platform.Outbox;

/// <summary>
/// Takes messages of the outbox and runs their handlers (ADR-0005, ADR-0019). An attempt has three steps:
/// a short transaction leases the message, the handler works with no transaction open, and a second short
/// transaction saves how it ended.
/// <para>
/// This is the only class that reaches past the tenant filter (<c>IgnoreQueryFilters</c>): the dispatcher
/// serves every tenant and has no token. The handler, and everything saved after it, runs as the tenant of
/// the message.
/// </para>
/// </summary>
internal sealed class OutboxProcessor(
    IServiceScopeFactory scopes,
    IEnumerable<OutboxHandlerRegistration> handlers,
    TimeProvider clock,
    IOptions<OutboxOptions> options,
    ILogger<OutboxProcessor> logger)
{
    private static readonly ActivitySource Spans = new(Telemetry.Outbox);

    public static readonly TimeSpan FirstPause = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan KeepProcessed = TimeSpan.FromDays(30);

    // Throws at start-up when two handlers are registered for one type.
    private readonly Dictionary<string, OutboxHandlerRegistration> _handlers = handlers.ToDictionary(handler => handler.Type);
    private readonly OutboxOptions _options = options.Value;

    /// <summary>Longer than an attempt can take, so a message is taken again only after its dispatcher has died.</summary>
    private TimeSpan Lease => _options.HandlerTimeout * 2;

    /// <summary>Processes the message that is due the longest. False when none is due.</summary>
    public async Task<bool> ProcessNextAsync(CancellationToken cancellationToken)
    {
        var message = await ClaimAsync(cancellationToken);
        if (message is null)
        {
            return false;
        }

        using var span = StartSpan(message);

        // Like the entries of a request, which carry the tenant and the user of the token.
        using var logScope = logger.BeginScope(new Dictionary<string, object?> { ["TenantId"] = message.TenantId, ["OutboxMessageId"] = message.Id });

        // Not the scope of the handler: whatever it left unsaved in its DbContexts must not be saved with the end
        // of the attempt.
        await using var scope = CreateScopeFor(message);
        var db = scope.ServiceProvider.GetRequiredService<PlatformDbContext>();
        db.Attach(message); // with the row version of the claim, which SaveChanges compares

        if (message.Attempts > _options.MaxAttempts)
        {
            // The end of the last allowed attempt was never saved, or the limit was lowered.
            message.FailWithoutAttempt(clock.GetUtcNow());
            span?.SetStatus(ActivityStatusCode.Error, message.LastError);
            logger.LogError("Outbox message {MessageId} of type {Type} failed: it has no attempt left.", message.Id, message.Type);
        }
        else if (await RunHandlerAsync(message, cancellationToken) is { } error)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                message.GiveBack(clock.GetUtcNow()); // the API is stopping, whatever type of error that became in the handler
            }
            else if (error is OutboxPostponedException postponed)
            {
                message.Postpone(clock.GetUtcNow() + postponed.Delay, postponed.Message);
                logger.LogInformation("Outbox message {MessageId} of type {Type} waits: {Reason}", message.Id, message.Type, postponed.Message);
            }
            else
            {
                FailAttempt(message, error);
                span?.SetStatus(ActivityStatusCode.Error, message.LastError);
            }
        }
        else
        {
            message.Complete(clock.GetUtcNow());
        }

        try
        {
            // Not cancelled by a shutdown: how the attempt ended must be saved then too.
            await db.SaveChangesAsync(CancellationToken.None);
        }
        catch (DbUpdateConcurrencyException)
        {
            logger.LogWarning("Outbox message {MessageId} was taken again before its attempt {Attempt} ended.", message.Id, message.Attempts);
        }
        catch (Exception exception)
        {
            // For example PostgreSQL is down. The dispatcher logs it as well, but does not know the message.
            span?.SetStatus(ActivityStatusCode.Error, exception.Message);
            logger.LogError(exception, "The end of attempt {Attempt} of outbox message {MessageId} could not be saved.", message.Attempts, message.Id);
            throw;
        }

        return true;
    }

    /// <summary>
    /// Leases the message that is due the longest: counts the attempt and hides the message until the lease
    /// ends. SKIP LOCKED passes over a row that another dispatcher is claiming at this moment, so dispatchers
    /// neither wait for each other nor take the same message. A type without a handler here is left for an
    /// instance that has one (during a deployment, the newer version).
    /// </summary>
    internal async Task<OutboxMessage?> ClaimAsync(CancellationToken cancellationToken)
    {
        if (_handlers.Count == 0)
        {
            return null;
        }

        cancellationToken.ThrowIfCancellationRequested();
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PlatformDbContext>();
        var now = clock.GetUtcNow();
        var leasedUntil = now + Lease;
        var types = _handlers.Keys.ToArray();

        // Messages of every tenant, on purpose (ADR-0019).
        var claimed = await db.OutboxMessages
            .FromSql($"""
                UPDATE platform.outbox_messages
                SET attempts = attempts + 1, next_attempt_at = {leasedUntil}
                WHERE id = (
                    SELECT id
                    FROM platform.outbox_messages
                    WHERE processed_at IS NULL AND failed_at IS NULL AND next_attempt_at <= {now} AND type = ANY ({types})
                    ORDER BY next_attempt_at, id
                    LIMIT 1
                    FOR UPDATE SKIP LOCKED)
                RETURNING *, xmin
                """)
            .IgnoreQueryFilters()
            .AsNoTracking()
            .ToListAsync(CancellationToken.None); // cancelled halfway, it could count an attempt that nobody makes
        return claimed.SingleOrDefault();
    }

    /// <summary>Deletes messages of every tenant that were processed long ago. Failed ones stay.</summary>
    public async Task<int> DeleteOldAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var before = clock.GetUtcNow() - KeepProcessed;
        return await scope.ServiceProvider.GetRequiredService<PlatformDbContext>().OutboxMessages
            .IgnoreQueryFilters()
            .Where(message => message.ProcessedAt < before)
            .ExecuteDeleteAsync(cancellationToken);
    }

    /// <summary>One span for every attempt, in the trace of the work that left the message (ADR-0028). Null when nobody listens.</summary>
    private static Activity? StartSpan(OutboxMessage message)
    {
        ActivityContext.TryParse(message.TraceParent, traceState: null, isRemote: true, out var parent);
        var span = Spans.StartActivity($"process {message.Type}", ActivityKind.Consumer, parent);
        span?.SetTag("TenantId", message.TenantId.ToString());
        span?.SetTag("outbox.message_id", message.Id.ToString());
        span?.SetTag("outbox.message_type", message.Type);
        span?.SetTag("outbox.attempt", message.Attempts);
        return span;
    }

    /// <summary>A scope whose current tenant is the tenant of the message.</summary>
    private AsyncServiceScope CreateScopeFor(OutboxMessage message)
    {
        var scope = scopes.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<MessageTenant>().TenantId = message.TenantId;
        return scope;
    }

    /// <summary>The error of the attempt, or null when it succeeded.</summary>
    private async Task<Exception?> RunHandlerAsync(OutboxMessage message, CancellationToken cancellationToken)
    {
        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        attempt.CancelAfter(_options.HandlerTimeout);
        try
        {
            await using var scope = CreateScopeFor(message);
            var delivery = new OutboxDelivery(message.Id, message.Payload, IsLastAttempt(message));
            await _handlers[message.Type].Create(scope.ServiceProvider).HandleAsync(delivery, attempt.Token);
            return null;
        }
        catch (OperationCanceledException exception) when (attempt.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            return new TimeoutException($"The attempt did not finish within {_options.HandlerTimeout.TotalSeconds:0.#} seconds.", exception);
        }
        catch (Exception exception)
        {
            return exception; // whatever went wrong, the message must not be lost
        }
    }

    private bool IsLastAttempt(OutboxMessage message) => message.Attempts >= _options.MaxAttempts;

    private void FailAttempt(OutboxMessage message, Exception error)
    {
        var now = clock.GetUtcNow();
        if (IsLastAttempt(message))
        {
            message.Fail(error.Message, now);
            logger.LogError(error, "Outbox message {MessageId} of type {Type} failed after {Attempts} attempts.", message.Id, message.Type, message.Attempts);
            return;
        }

        // Twice as long after every attempt, and up to a fifth more at random: messages that failed together
        // (the other system was down) do not all come back at the same moment.
        var pause = FirstPause * Math.Pow(2, message.Attempts - 1) * (1 + Random.Shared.NextDouble() * 0.2);
        message.RetryAt(now + pause, error.Message);
        logger.LogWarning(error, "Attempt {Attempt} of outbox message {MessageId} of type {Type} failed.", message.Attempts, message.Id, message.Type);
    }
}
