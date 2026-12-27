using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using MiniErp.Platform.Database;
using Npgsql;
using Shouldly;

namespace MiniErp.IntegrationTests.Invoicing;

/// <summary>
/// Migrations of Invoicing that change existing rows, in a database of their own next to the shared one (see
/// <c>SalesMigrationTests</c>).
/// </summary>
public class InvoicingMigrationTests(ApiFactory api)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task BR20_invoices_posted_before_payment_terms_existed_are_due_on_their_posting_date_in_every_tenant()
    {
        await using var owner = NpgsqlDataSource.Create(api.OwnerConnectionString);
        await ExecuteAsync(owner, "CREATE DATABASE due_date_of_stored_invoices");
        // Not pooled, so nothing stays open when the test ends.
        await using var database = NpgsqlDataSource.Create(
            new NpgsqlConnectionStringBuilder(api.OwnerConnectionString) { Database = "due_date_of_stored_invoices", Pooling = false, PersistSecurityInfo = true }.ConnectionString);
        await using var services = ApiFactory.CreateMigratorServices(database.ConnectionString);
        await using var scope = services.CreateAsyncScope();
        var contextType = scope.ServiceProvider.GetRequiredService<ModuleDbContextRegistry>().ContextTypes.Single(type => type.Name == "InvoicingDbContext");
        var migrator = ((DbContext)scope.ServiceProvider.GetRequiredService(contextType)).GetInfrastructure().GetRequiredService<IMigrator>();
        await migrator.MigrateAsync("CustomerLanguage", cancellationToken: Ct);
        await ExecuteAsync(database, """
            INSERT INTO invoicing.posted_invoices (id, tenant_id, no, posting_date, sales_order_id, sales_order_no,
                seller_name, seller_tax_id, seller_registration_no, seller_address,
                customer_id, customer_name, customer_tax_id, customer_address, net_amount, vat_amount, gross_amount, posted_at, posted_by)
            SELECT gen_random_uuid(), gen_random_uuid(), 'INV-1', posting_date, gen_random_uuid(), 'SO-1',
                'Seller', '101134702', '17162543', 'Novi Sad', gen_random_uuid(), 'Customer', '100002887', 'Beograd', 1, 0.2, 1.2, now(), 'finance'
            FROM unnest(ARRAY['2026-01-31', '2026-03-05']::date[]) AS posting_date;
            """);

        await migrator.MigrateAsync(cancellationToken: Ct);

        await using var command = database.CreateCommand(
            "SELECT string_agg(due_date::text || coalesce(payment_terms_code, ''), ' ' ORDER BY due_date) FROM invoicing.posted_invoices WHERE due_date = posting_date");
        (await command.ExecuteScalarAsync(Ct)).ShouldBe("2026-01-31 2026-03-05");
    }

    private static async Task ExecuteAsync(NpgsqlDataSource database, string sql)
    {
        await using var command = database.CreateCommand(sql);
        await command.ExecuteNonQueryAsync(Ct);
    }
}
