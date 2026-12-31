using System.Data;
using System.Net;
using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using MiniErp.IntegrationTests.Invoicing;
using MiniErp.IntegrationTests.Sales;
using MiniErp.Platform;
using MiniErp.Platform.Database;
using MiniErp.Platform.Numbering;
using MiniErp.Platform.Security;
using Npgsql;
using Shouldly;

namespace MiniErp.IntegrationTests;

/// <summary>
/// The second guard of BR-13 (ADR-0031): PostgreSQL itself shows and changes only the rows of the tenant that the
/// connection works for. Every statement here has no tenant filter, on purpose.
/// </summary>
public class RowLevelSecurityTests(ApiFactory api)
{
    /// <summary>What PostgreSQL answers when nobody said for whom the connection works: on a new connection, and on a used one.</summary>
    private static readonly string[] NoTenant = [PostgresErrorCodes.UndefinedObject, PostgresErrorCodes.InvalidTextRepresentation];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task BR13_a_query_without_a_tenant_filter_returns_no_row_of_another_tenant()
    {
        var (own, other) = (await CreateCompanyWithInvoiceAsync(), await CreateCompanyWithInvoiceAsync());
        await using var connection = await api.OpenConnectionForAsync(own, Ct);
        await using var owner = NpgsqlDataSource.Create(api.OwnerConnectionString);
        await using var everything = await owner.OpenConnectionAsync(Ct);

        var filled = 0;
        foreach (var table in await ReadableTablesAsync(connection))
        {
            (await CountAsync(connection, $"SELECT count(*) FROM {table} WHERE tenant_id <> '{own}'")).ShouldBe(0, table);

            // The rows are there: the owner sees those of both.
            var rows = await CountAsync(everything, $"SELECT count(*) FROM {table} WHERE tenant_id = '{own}'");
            (await CountAsync(connection, $"SELECT count(*) FROM {table}")).ShouldBe(rows, table);
            filled += await CountAsync(everything, $"SELECT count(*) FROM {table} WHERE tenant_id = '{other}'") > 0 ? 1 : 0;
        }

        filled.ShouldBeGreaterThan(20); // or the test would prove little
    }

    [Fact]
    public async Task BR13_the_database_refuses_to_change_or_add_rows_of_another_tenant()
    {
        var (own, other) = (await CreateCompanyAsync(), await CreateCompanyAsync());
        await using var connection = await api.OpenConnectionForAsync(own, Ct);

        (await ExecuteAsync(connection, "UPDATE sales.customers SET name = 'Changed'")).ShouldBe(1);
        (await ExecuteAsync(connection, $"UPDATE sales.customers SET name = 'Changed' WHERE tenant_id = '{other}'")).ShouldBe(0);
        (await ExecuteAsync(connection, $"DELETE FROM sales.customers WHERE tenant_id = '{other}'")).ShouldBe(0);

        foreach (var sql in new[]
        {
            $"UPDATE sales.customers SET tenant_id = '{other}'",
            $"INSERT INTO platform.audit_settings (tenant_id, is_enabled, keep_months) VALUES ('{other}', false, 6)",
        })
        {
            var error = await Should.ThrowAsync<PostgresException>(() => ExecuteAsync(connection, sql));
            error.SqlState.ShouldBe(PostgresErrorCodes.InsufficientPrivilege, sql);
            error.MessageText.ShouldContain("row-level security", customMessage: sql);
        }
    }

    /// <summary>An error and not an empty result, which would look like a right one.</summary>
    [Fact]
    public async Task BR13_a_connection_that_works_for_no_tenant_gets_an_error_also_after_it_worked_for_one()
    {
        // One connection, so that the pool has to give the same one again.
        await using var pool = NpgsqlDataSource.Create($"{api.ApplicationConnectionString};Maximum Pool Size=1");
        await using (var unused = await pool.OpenConnectionAsync(Ct))
        {
            await ShouldGetNoRowsAsync(unused);
        }

        int process;
        var session = new DatabaseSession(pool, new HttpContextAccessor(), new MessageTenant { TenantId = Guid.NewGuid() });
        await using (var working = await session.OpenConnectionAsync(Ct))
        {
            process = working.ProcessID;
            (await CountAsync(working, "SELECT count(*) FROM sales.customers")).ShouldBe(0);
        }

        await using var again = await pool.OpenConnectionAsync(Ct);
        again.ProcessID.ShouldBe(process);
        await ShouldGetNoRowsAsync(again);
    }

    /// <summary>A new table fails this test until its migration protects it.</summary>
    [Fact]
    public async Task BR13_every_table_is_protected()
    {
        await using var owner = NpgsqlDataSource.Create(api.OwnerConnectionString);
        await using var command = owner.CreateCommand("""
            SELECT c.oid::regclass::text
            FROM pg_class c
            JOIN pg_namespace n ON n.oid = c.relnamespace
            WHERE c.relkind IN ('r', 'p', 'v', 'm', 'f')
              AND n.nspname NOT IN ('pg_catalog', 'information_schema') AND n.nspname NOT LIKE 'pg\_%'
              AND c.relname <> '__ef_migrations_history' -- the application may not read it
              AND NOT (c.relrowsecurity
                       AND (SELECT count(*) FROM pg_policy p WHERE p.polrelid = c.oid) = 1
                       AND EXISTS (SELECT FROM pg_policy p
                                   WHERE p.polrelid = c.oid AND p.polcmd = '*' AND p.polroles = '{0}' AND p.polwithcheck IS NULL
                                     AND pg_get_expr(p.polqual, p.polrelid) = '(tenant_id = (current_setting(''app.tenant_id''::text))::uuid)'))
            ORDER BY 1
            """);
        await using var reader = await command.ExecuteReaderAsync(Ct);
        var unprotected = new List<string>();
        while (await reader.ReadAsync(Ct))
        {
            unprotected.Add(reader.GetString(0));
        }

        unprotected.ShouldBeEmpty();
    }

    /// <summary>
    /// The functions that work for every tenant run with the rights of the owner, so each is a way past the protection.
    /// A new one needs a decision of its own (ADR-0031).
    /// </summary>
    [Fact]
    public async Task Only_the_known_functions_work_past_the_protection()
    {
        await using var owner = NpgsqlDataSource.Create(api.OwnerConnectionString);
        await using var command = owner.CreateCommand("""
            SELECT n.nspname || '.' || p.proname, has_function_privilege('mini_erp_app', p.oid, 'EXECUTE')
            FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace
            WHERE p.prosecdef AND n.nspname NOT IN ('pg_catalog', 'information_schema')
            ORDER BY 1
            """);
        await using var reader = await command.ExecuteReaderAsync(Ct);
        var functions = new List<(string Name, bool Callable)>();
        while (await reader.ReadAsync(Ct))
        {
            functions.Add((reader.GetString(0), reader.GetBoolean(1)));
        }

        functions.ShouldBe([
            ("platform.claim_outbox_message", true),
            ("platform.delete_old_audit_entries", true),
            ("platform.delete_old_outbox_messages", true),
            ("platform.record_change", false), // only as a trigger
        ]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_connection_that_could_not_be_told_its_user_is_closed_and_told_again(bool async)
    {
        var tenant = Guid.NewGuid();
        await using var scope = TenantScope.For(api, tenant);
        var request = scope.Get<IHttpContextAccessor>().HttpContext!;
        var user = request.User;
        request.User = new ClaimsPrincipal(new ClaimsIdentity([.. user.Claims, new Claim(MiniErpClaims.UserName, "PostgreSQL stores no \0")], "Test"));
        var db = scope.Get<PlatformDbContext>();
        db.NumberSeries.Add(new NumberSeries(NumberSeriesCodes.Customer, "A-", 5));

        await Should.ThrowAsync<Exception>(async () => _ = async ? await db.NumberSeries.CountAsync(Ct) : db.NumberSeries.Count());

        db.Database.GetDbConnection().State.ShouldBe(ConnectionState.Closed);
        request.User = user;
        await db.SaveChangesAsync(Ct);
        await using var connection = await api.OpenConnectionForAsync(tenant, Ct);
        (await CountAsync(connection, "SELECT count(*) FROM platform.audit_entries WHERE origin = 'Request'")).ShouldBe(1);
    }

    private async Task<Guid> CreateCompanyAsync() => (await new SalesOrderTestData(api).CreateCompanyAsync()).Tenant;

    /// <summary>A company with a document of almost every kind, so that most tables have rows of it.</summary>
    private async Task<Guid> CreateCompanyWithInvoiceAsync()
    {
        var invoices = new InvoiceTestData(api);
        var company = await invoices.CreateSellerAsync();
        var bolt = await invoices.CreateItemAsync(company, "BOLT", 1m, "Standard");
        var order = await new SalesOrderTestData(api).CreatePartiallyShippedOrderAsync(company, (bolt, 4m));
        using var admin = api.CreateClientFor(company.Tenant, "Admin");
        (await InvoiceTestData.InvoiceAsync(admin, order, null, (order.Lines[0].Id, 1m))).StatusCode.ShouldBe(HttpStatusCode.Created);
        return company.Tenant;
    }

    private static async Task ShouldGetNoRowsAsync(NpgsqlConnection connection)
    {
        // audit_settings: with an index on the tenant. outbox_messages: without one that starts with it.
        foreach (var table in new[] { "sales.customers", "platform.audit_settings", "platform.outbox_messages" })
        {
            (await Should.ThrowAsync<PostgresException>(() => CountAsync(connection, $"SELECT count(*) FROM {table}"))).SqlState.ShouldBeOneOf(NoTenant);
        }

        (await Should.ThrowAsync<PostgresException>(() => ExecuteAsync(
            connection, $"INSERT INTO platform.audit_settings (tenant_id, is_enabled, keep_months) VALUES ('{Guid.NewGuid()}', false, 6)")))
            .SqlState.ShouldBeOneOf(NoTenant);
    }

    private static async Task<List<string>> ReadableTablesAsync(NpgsqlConnection connection)
    {
        await using var command = new NpgsqlCommand("""
            SELECT schemaname || '.' || tablename FROM pg_tables
            WHERE schemaname NOT IN ('pg_catalog', 'information_schema')
              AND has_table_privilege(format('%I.%I', schemaname, tablename), 'SELECT')
            """, connection);
        await using var reader = await command.ExecuteReaderAsync(Ct);
        var tables = new List<string>();
        while (await reader.ReadAsync(Ct))
        {
            tables.Add(reader.GetString(0));
        }

        return tables;
    }

    private static async Task<long> CountAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        return (long)(await command.ExecuteScalarAsync(Ct))!;
    }

    private static async Task<int> ExecuteAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        return await command.ExecuteNonQueryAsync(Ct);
    }
}
