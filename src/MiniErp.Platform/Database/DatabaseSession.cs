using System.Data.Common;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore.Diagnostics;
using MiniErp.Platform.Security;
using Npgsql;

namespace MiniErp.Platform.Database;

/// <summary>
/// Tells PostgreSQL for whom a connection works, so that the triggers of the audit trail can record it (ADR-0030).
/// Every connection that writes has to pass here: EF Core calls it as an interceptor, code that opens a connection
/// itself calls <see cref="OpenConnectionAsync"/>. A change on any other connection is recorded as one past the
/// application. Npgsql resets the settings when a connection goes back to the pool.
/// </summary>
internal sealed class DatabaseSession(NpgsqlDataSource dataSource, IHttpContextAccessor httpContextAccessor, MessageTenant messageTenant)
    : DbConnectionInterceptor
{
    public const string IdentifySql =
        "SELECT set_config('app.origin', $1, false), set_config('app.user_id', $2, false), set_config('app.user_name', $3, false)";

    public async Task<NpgsqlConnection> OpenConnectionAsync(CancellationToken cancellationToken)
    {
        var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        try
        {
            await IdentifyAsync(connection, cancellationToken);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    public override void ConnectionOpened(DbConnection connection, ConnectionEndEventData eventData)
    {
        using var command = IdentifyCommand((NpgsqlConnection)connection);
        command?.ExecuteNonQuery();
    }

    public override Task ConnectionOpenedAsync(DbConnection connection, ConnectionEndEventData eventData, CancellationToken cancellationToken = default) =>
        IdentifyAsync((NpgsqlConnection)connection, cancellationToken);

    private async Task IdentifyAsync(NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        await using var command = IdentifyCommand(connection);
        if (command is not null)
        {
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
    }

    /// <summary>Null outside of a request and a message: the migrator, and the dispatcher that looks for messages.</summary>
    private NpgsqlCommand? IdentifyCommand(NpgsqlConnection connection)
    {
        var request = httpContextAccessor.HttpContext;
        if (request is null && messageTenant.TenantId is null)
        {
            return null;
        }

        return new NpgsqlCommand(IdentifySql, connection)
        {
            Parameters =
            {
                new() { Value = request is null ? "Background" : "Request" },
                new() { Value = request?.User.FindFirst(MiniErpClaims.Subject)?.Value ?? string.Empty },
                new() { Value = request?.User.FindFirst(MiniErpClaims.UserName)?.Value ?? string.Empty },
            },
        };
    }
}
