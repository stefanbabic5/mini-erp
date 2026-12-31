using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using MiniErp.Platform.Database;
using Npgsql;
using Shouldly;

namespace MiniErp.IntegrationTests.Sales;

/// <summary>
/// Migrations of Sales that change existing rows. Each test uses its own database next to the shared one,
/// migrated to the step before, filled, and migrated on.
/// </summary>
public class SalesMigrationTests(ApiFactory api)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Orders_cancelled_before_cancelling_closed_the_lines_get_them_closed_and_no_other_order_does()
    {
        await using var database = await CreateDatabaseAsync("cancelled_orders");
        await using var services = ApiFactory.CreateMigratorServices(database.ConnectionString);
        await using var scope = services.CreateAsyncScope();
        var migrator = GetSalesMigrator(scope.ServiceProvider);
        await ApiFactory.MigratePlatformAsync(scope.ServiceProvider, Ct);
        await migrator.MigrateAsync("CloseRemainder", cancellationToken: Ct);
        await ExecuteAsync(database, """
            INSERT INTO sales.customers (id, tenant_id, no, name, tax_id, registration_no, address, is_blocked, created_at, updated_at)
            SELECT gen_random_uuid(), gen_random_uuid(), 'CUST-1', name, '100002887', '07023014', 'Beograd', false, now(), now()
            FROM unnest(ARRAY['Customer of one tenant', 'Customer of another']) AS name;

            INSERT INTO sales.sales_orders (id, tenant_id, no, customer_id, customer_name, customer_tax_id, customer_address, warehouse_id, status, order_date, created_at, updated_at)
            SELECT gen_random_uuid(), c.tenant_id, status, c.id, c.name, c.tax_id, c.address, gen_random_uuid(), status, current_date, now(), now()
            FROM sales.customers c, unnest(ARRAY['Draft', 'Released', 'PartiallyShipped', 'Shipped', 'Cancelled']) AS status;

            INSERT INTO sales.sales_order_lines (id, tenant_id, order_id, line_no, item_id, sku, item_name, quantity, quantity_shipped, unit_price, vat_rate, vat_percent, net_amount, vat_amount, gross_amount)
            SELECT gen_random_uuid(), o.tenant_id, o.id, 1, gen_random_uuid(), 'BOLT', 'Bolt', 5,
                   CASE o.status WHEN 'PartiallyShipped' THEN 2 WHEN 'Shipped' THEN 5 ELSE 0 END, 1, 'Standard', 20, 5, 1, 6
            FROM sales.sales_orders o;
            """);

        await migrator.MigrateAsync(cancellationToken: Ct);

        (await ClosedByStatusAsync(database)).ShouldBe(
            [
                ("Cancelled", 5m), ("Cancelled", 5m), ("Draft", 0m), ("Draft", 0m), ("PartiallyShipped", 0m), ("PartiallyShipped", 0m),
                ("Released", 0m), ("Released", 0m), ("Shipped", 0m), ("Shipped", 0m),
            ]);
    }

    [Fact]
    public async Task BR10_orders_stored_before_the_rule_changed_get_their_vat_per_rate_in_every_tenant()
    {
        await using var database = await CreateDatabaseAsync("vat_of_stored_orders");
        await using var services = ApiFactory.CreateMigratorServices(database.ConnectionString);
        await using var scope = services.CreateAsyncScope();
        var migrator = GetSalesMigrator(scope.ServiceProvider);
        await ApiFactory.MigratePlatformAsync(scope.ServiceProvider, Ct);
        await migrator.MigrateAsync("CloseLinesOfCancelledOrders", cancellationToken: Ct);

        // Each of two tenants has: SO-1, whose VAT was summed line by line (0.03 + 0.03 + 0 + 0); SO-2 with one
        // line, the same by both rules; SO-3 without lines; SO-4 with 0.03 + 0.03, which a request is changing.
        await ExecuteAsync(database, """
            INSERT INTO sales.customers (id, tenant_id, no, name, tax_id, registration_no, address, is_blocked, created_at, updated_at)
            SELECT gen_random_uuid(), gen_random_uuid(), 'CUST-1', name, '100002887', '07023014', 'Beograd', false, now(), now()
            FROM unnest(ARRAY['Customer of one tenant', 'Customer of another']) AS name;

            INSERT INTO sales.sales_orders (id, tenant_id, no, customer_id, customer_name, customer_tax_id, customer_address, warehouse_id, status, order_date, net_amount, vat_amount, gross_amount, created_at, updated_at)
            SELECT gen_random_uuid(), c.tenant_id, o.no, c.id, c.name, c.tax_id, c.address, gen_random_uuid(), 'Draft', current_date, o.net, o.vat, o.net + o.vat, now(), now()
            FROM sales.customers c, (VALUES ('SO-1', 0.30, 0.06), ('SO-2', 10.03, 2.01), ('SO-3', 0, 0), ('SO-4', 0.26, 0.06)) AS o (no, net, vat);

            INSERT INTO sales.sales_order_lines (id, tenant_id, order_id, line_no, item_id, sku, item_name, quantity, quantity_shipped, quantity_closed, unit_price, vat_rate, vat_percent, net_amount, vat_amount, gross_amount)
            SELECT gen_random_uuid(), o.tenant_id, o.id, l.line_no, gen_random_uuid(), 'BOLT', 'Bolt', 1, 0, 0, l.net, l.rate, l.percent, l.net, l.vat, l.net + l.vat
            FROM sales.sales_orders o
            JOIN (VALUES
                ('SO-1', 1, 'Standard', 20, 0.13, 0.03), ('SO-1', 2, 'Standard', 20, 0.13, 0.03),
                ('SO-1', 3, 'Reduced', 10, 0.02, 0.00), ('SO-1', 4, 'Reduced', 10, 0.02, 0.00),
                ('SO-2', 1, 'Standard', 20, 10.03, 2.01),
                ('SO-4', 1, 'Standard', 20, 0.13, 0.03), ('SO-4', 2, 'Standard', 20, 0.13, 0.03)) AS l (no, line_no, rate, percent, net, vat) ON l.no = o.no;
            """);

        // The request changes the first line of every SO-4 to 5.13 and has not committed yet. The migration has to
        // wait for it before it reads the lines: 20% of 5.26 = 1.052 -> 1.05.
        await using (var request = await database.OpenConnectionAsync(Ct))
        await using (var transaction = await request.BeginTransactionAsync(Ct))
        {
            await using var change = new NpgsqlCommand("""
                UPDATE sales.sales_orders SET net_amount = 5.26, vat_amount = 1.05, gross_amount = 6.31 WHERE no = 'SO-4';
                UPDATE sales.sales_order_lines SET unit_price = 5.13, net_amount = 5.13, vat_amount = 1.03, gross_amount = 6.16
                WHERE line_no = 1 AND order_id IN (SELECT id FROM sales.sales_orders WHERE no = 'SO-4');
                """, request, transaction);
            await change.ExecuteNonQueryAsync(Ct);
            var migration = migrator.MigrateAsync(cancellationToken: Ct);
            await using var waiting = database.CreateCommand($"SELECT count(*) FROM pg_stat_activity WHERE {request.ProcessID} = ANY (pg_blocking_pids(pid))");
            while (!migration.IsCompleted && (long)(await waiting.ExecuteScalarAsync(Ct))! == 0)
            {
                await Task.Delay(20, Ct);
            }

            await transaction.CommitAsync(Ct);
            await migration;
        }

        // 20% of 0.26 = 0.052 -> 0.05; 10% of 0.04 = 0.004 -> 0.00. Both rates together would be 0.06.
        (await AmountsAsync(database)).ShouldBe(
            [
                ("SO-1", 0.30m, 0.05m, 0.35m), ("SO-1", 0.30m, 0.05m, 0.35m), ("SO-2", 10.03m, 2.01m, 12.04m), ("SO-2", 10.03m, 2.01m, 12.04m),
                ("SO-3", 0m, 0m, 0m), ("SO-3", 0m, 0m, 0m), ("SO-4", 5.26m, 1.05m, 6.31m), ("SO-4", 5.26m, 1.05m, 6.31m),
            ]);

        // Undone, the VAT is the sum of the lines again.
        await migrator.MigrateAsync("CloseLinesOfCancelledOrders", cancellationToken: Ct);
        (await AmountsAsync(database)).Take(2).ShouldBe([("SO-1", 0.30m, 0.06m, 0.36m), ("SO-1", 0.30m, 0.06m, 0.36m)]);
    }

    private static IMigrator GetSalesMigrator(IServiceProvider services)
    {
        var salesType = services.GetRequiredService<ModuleDbContextRegistry>().ContextTypes.Single(t => t.Name == "SalesDbContext");
        return ((DbContext)services.GetRequiredService(salesType)).GetInfrastructure().GetRequiredService<IMigrator>();
    }

    private static async Task<List<(string No, decimal Net, decimal Vat, decimal Gross)>> AmountsAsync(NpgsqlDataSource database)
    {
        await using var command = database.CreateCommand("SELECT no, net_amount, vat_amount, gross_amount FROM sales.sales_orders ORDER BY no");
        await using var reader = await command.ExecuteReaderAsync(Ct);
        var rows = new List<(string, decimal, decimal, decimal)>();
        while (await reader.ReadAsync(Ct))
        {
            rows.Add((reader.GetString(0), reader.GetDecimal(1), reader.GetDecimal(2), reader.GetDecimal(3)));
        }

        return rows;
    }

    private async Task<NpgsqlDataSource> CreateDatabaseAsync(string name)
    {
        await using var owner = NpgsqlDataSource.Create(api.OwnerConnectionString);
        await ExecuteAsync(owner, $"CREATE DATABASE {name}");
        // Not pooled, so nothing stays open when the test ends.
        return NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(api.OwnerConnectionString) { Database = name, Pooling = false, PersistSecurityInfo = true }.ConnectionString);
    }

    private static async Task ExecuteAsync(NpgsqlDataSource database, string sql)
    {
        await using var command = database.CreateCommand(sql);
        await command.ExecuteNonQueryAsync(Ct);
    }

    private static async Task<List<(string Status, decimal Closed)>> ClosedByStatusAsync(NpgsqlDataSource database)
    {
        await using var command = database.CreateCommand(
            "SELECT o.status, l.quantity_closed FROM sales.sales_orders o JOIN sales.sales_order_lines l ON l.order_id = o.id ORDER BY o.status");
        await using var reader = await command.ExecuteReaderAsync(Ct);
        var rows = new List<(string, decimal)>();
        while (await reader.ReadAsync(Ct))
        {
            rows.Add((reader.GetString(0), reader.GetDecimal(1)));
        }

        return rows;
    }
}
