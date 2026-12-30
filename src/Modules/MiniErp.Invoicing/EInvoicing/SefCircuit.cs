using System.Net;
using Microsoft.Extensions.Logging;

namespace MiniErp.Invoicing.EInvoicing;

/// <summary>
/// One circuit for each request that SEF offers, because one of them can fail while the others work: every company reads
/// the changes at the same hour, and that must not stop the invoices (ADR-0024).
/// </summary>
internal sealed class SefCircuits(TimeProvider clock, ILogger<SefCircuit> logger)
{
    public SefCircuit Submissions { get; } = new("the submission of invoices", clock, logger);

    public SefCircuit Cancellations { get; } = new("the cancellation of an invoice", clock, logger);

    public SefCircuit Changes { get; } = new("the changes of a day", clock, logger);

    public SefCircuit Status { get; } = new("the status of an invoice", clock, logger);
}

/// <summary>
/// A circuit breaker: stops the requests to SEF while it does not answer, for every tenant, because there is one SEF
/// (BR-29, ADR-0023). After a minute one request is let through; when it gets an answer, the others follow. One set of objects
/// for the whole API, in memory: after a restart the outage is found out again.
/// </summary>
/// <param name="request">Which request of SEF it guards, for the log.</param>
internal sealed class SefCircuit(string request, TimeProvider clock, ILogger<SefCircuit> logger)
{
    /// <summary>Why a message was postponed.</summary>
    public const string NobodyIsAnswered = "SEF does not answer at the moment. This is done when it does.";

    public static readonly TimeSpan BreakDuration = TimeSpan.FromMinutes(1);

    /// <summary>In a row, however far apart: the attempts of a single invoice are minutes apart after the first few.</summary>
    private const int FailuresToOpen = 3;

    private readonly Lock _lock = new(); // requests of several people and of the dispatcher at once
    private int _failuresInARow;
    private DateTimeOffset _nextRequestAt;
    private DateTimeOffset? _lastAnswerAt;

    /// <summary>
    /// Says whether a request that got no answer failed because of an outage, not because of its invoice. That is so while
    /// the circuit is open, and for an invoice that was waiting already until SEF has answered somebody since: after a
    /// restart the circuit has forgotten the outage, the invoice has not.
    /// </summary>
    public bool IsOutage(DateTimeOffset? waitingSince)
    {
        lock (_lock)
        {
            return _failuresInARow >= FailuresToOpen || (waitingSince is not null && !(_lastAnswerAt > waitingSince));
        }
    }

    /// <summary>
    /// How long an invoice whose request failed in an outage waits: as long as it has waited already, from 2 to 10 minutes.
    /// The others wait at most a minute, so they get their turn: SEF may fail only at a few invoices, and if those kept
    /// taking the one request a minute, no other would ever leave.
    /// </summary>
    public static TimeSpan WaitAfterFailure(DateTimeOffset? waitingSince, DateTimeOffset now)
    {
        var waited = now - (waitingSince ?? now);
        return TimeSpan.FromTicks(Math.Clamp(waited.Ticks, (BreakDuration * 2).Ticks, (BreakDuration * 10).Ticks));
    }

    /// <summary>
    /// Runs <paramref name="send"/>, or answers <see cref="SefAnswer.Paused"/> without running it. What has to happen only
    /// when a request really leaves belongs into <paramref name="send"/>. When it throws, or gets no answer because
    /// <paramref name="cancellationToken"/> cut it off, nothing is known about SEF, and nothing changes.
    /// </summary>
    public async Task<SefAnswer> SendAsync(Func<Task<SefAnswer>> send, CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            if (_failuresInARow >= FailuresToOpen)
            {
                var now = clock.GetUtcNow();
                if (now < _nextRequestAt)
                {
                    return new SefAnswer.Paused(_nextRequestAt - now);
                }

                _nextRequestAt = now + BreakDuration; // this is the one request; the others wait for how it ends
            }
        }

        var answer = await send();
        if (answer is SefAnswer.None && cancellationToken.IsCancellationRequested)
        {
            return answer;
        }

        // "Too many requests" may be meant for one company only, and it is an answer: SEF works.
        if (answer is SefAnswer.None { HttpStatus: not (int)HttpStatusCode.TooManyRequests })
        {
            GotNoAnswer();
        }
        else
        {
            GotAnswer();
        }

        return answer;
    }

    private void GotNoAnswer()
    {
        lock (_lock)
        {
            _failuresInARow++;
            _nextRequestAt = clock.GetUtcNow() + BreakDuration;
            if (_failuresInARow == FailuresToOpen)
            {
                logger.LogWarning("SEF does not answer to {Request}. From now on one request a minute finds out whether it is back.", request);
            }
        }
    }

    private void GotAnswer()
    {
        lock (_lock)
        {
            if (_failuresInARow >= FailuresToOpen)
            {
                logger.LogInformation("SEF answers again to {Request}.", request);
            }

            _failuresInARow = 0;
            _lastAnswerAt = clock.GetUtcNow();
        }
    }
}
