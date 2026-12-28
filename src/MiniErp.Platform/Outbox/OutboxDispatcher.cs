using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace MiniErp.Platform.Outbox;

/// <summary>
/// Runs inside the API for as long as it does and empties the outbox, one message after another (ADR-0005).
/// Several instances of the API may run one each. BC equivalent: the Job Queue.
/// </summary>
internal sealed class OutboxDispatcher(
    OutboxProcessor processor, TimeProvider clock, IOptions<OutboxOptions> options, ILogger<OutboxDispatcher> logger) : BackgroundService
{
    private static readonly TimeSpan CleanUpInterval = TimeSpan.FromHours(1);

    private DateTimeOffset _nextCleanUp = clock.GetUtcNow();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                do
                {
                    // Before every message, so that an outbox that is never empty is cleaned up too.
                    await CleanUpWhenDueAsync(stoppingToken);
                }
                while (await processor.ProcessNextAsync(stoppingToken));
            }
            catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
            {
                // For example PostgreSQL is down. An exception that leaves this method would stop the whole API.
                logger.LogError(exception, "The outbox dispatcher could not work and will try again.");
            }

            await Task.Delay(options.Value.PollInterval, stoppingToken);
        }
    }

    /// <summary>A clean-up that fails is tried again after the polling interval and does not hold up the messages.</summary>
    private async Task CleanUpWhenDueAsync(CancellationToken stoppingToken)
    {
        if (clock.GetUtcNow() < _nextCleanUp)
        {
            return;
        }

        try
        {
            await processor.DeleteOldAsync(stoppingToken);
            _nextCleanUp = clock.GetUtcNow() + CleanUpInterval;
        }
        catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
        {
            _nextCleanUp = clock.GetUtcNow() + options.Value.PollInterval;
            logger.LogError(exception, "Old outbox messages could not be deleted.");
        }
    }
}
