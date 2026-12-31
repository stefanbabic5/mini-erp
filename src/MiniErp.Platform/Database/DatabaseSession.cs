using System.Data.Common;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore.Diagnostics;
using MiniErp.Platform.Security;
using Npgsql;

namespace MiniErp.Platform.Database;

/// <summary>
/// Tells PostgreSQL for whom a connection works: the tenant, whose rows are the only ones it then shows and changes
/// (row-level security, ADR-0031), and the user, whom the triggers of the audit trail record (ADR-0030).
/// Every connection to the tables has to pass here: EF Core calls it as an interceptor, code that opens a connection
/// itself calls <see cref="OpenConnectionAsync"/>. Any other connection gets an error from every table.
/// Npgsql resets the settings when a connection goes back to the pool.
/// </summary>
internal sealed class DatabaseSession(NpgsqlDataSource dataSource, IHttpContextAccessor httpContextAccessor, MessageTenant messageTenant)
    : DbConnectionInterceptor
{
    public const string IdentifySql =
        "SELECT set_config('app.origin', $1, false), set_config('app.user_id', $2, false), set_config('app.user_name', $3, false), " +
        "set_config('app.tenant_id', $4, false)";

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
        try
        {
            using var command = IdentifyCommand((NpgsqlConnection)connection);
            command?.ExecuteNonQuery();
        }
        catch
        {
            connection.Close(); // EF Core would leave it open and use it next time without telling it anything
            throw;
        }
    }

    public override async Task ConnectionOpenedAsync(DbConnection connection, ConnectionEndEventData eventData, CancellationToken cancellationToken = default)
    {
        try
        {
            await IdentifyAsync((NpgsqlConnection)connection, cancellationToken);
        }
        catch
        {
            await connection.CloseAsync(); // see above
            throw;
        }
    }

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
        // The same rule as in CurrentTenantContext: a request never works for the tenant of a message.
        var request = httpContextAccessor.HttpContext;
        var tenant = request is null ? messageTenant.TenantId : request.User.FindTenantId();
        if (request is null && tenant is null)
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
                new() { Value = tenant?.ToString() ?? string.Empty }, // empty: PostgreSQL refuses to read or write any row
            },
        };
    }
}
