using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace MiniErp.Platform.Auditing;

/// <summary>
/// Deletes the entries of every tenant that are older than its settings say (BR-37), at the start and once an hour. The
/// function in the database decides what is old; the application has no right to delete entries itself (ADR-0030).
/// </summary>
internal sealed class AuditCleanUp(NpgsqlDataSource dataSource, TimeProvider clock, ILogger<AuditCleanUp> logger) : BackgroundService
{
    private const int PartSize = 100_000;

    private static readonly TimeSpan Interval = TimeSpan.FromHours(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await DeleteOldAsync(PartSize, stoppingToken);
            }
            catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
            {
                // For example PostgreSQL is down. An exception that leaves this method would stop the whole API.
                logger.LogError(exception, "Old audit entries could not be deleted. The next attempt is in an hour.");
            }

            await Task.Delay(Interval, clock, stoppingToken);
        }
    }

    /// <summary>
    /// Every part is a transaction of its own. When an Admin shortens the time, millions of entries can be due at once,
    /// and one statement for all of them would run into its timeout, be rolled back and start again an hour later.
    /// </summary>
    public async Task DeleteOldAsync(int partSize, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand("SELECT platform.delete_old_audit_entries($1)");
        command.CommandTimeout = 300; // seconds; a part takes a few
        command.Parameters.AddWithValue(partSize);

        while ((long)(await command.ExecuteScalarAsync(cancellationToken))! > 0)
        {
        }
    }
}

public static class AuditRegistration
{
    /// <summary>Starts the clean-up with the API.</summary>
    public static IServiceCollection AddAuditCleanUp(this IServiceCollection services) => services.AddHostedService<AuditCleanUp>();
}
