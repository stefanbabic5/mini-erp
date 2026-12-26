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
        var salesType = scope.ServiceProvider.GetRequiredService<ModuleDbContextRegistry>().ContextTypes.Single(t => t.Name == "SalesDbContext");
        var sales = (DbContext)scope.ServiceProvider.GetRequiredService(salesType);
        var migrator = sales.GetInfrastructure().GetRequiredService<IMigrator>();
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
