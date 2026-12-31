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
        await using var database = await CreateDatabaseAsync("due_date_of_stored_invoices");
        await using var services = ApiFactory.CreateMigratorServices(database.ConnectionString);
        await using var scope = services.CreateAsyncScope();
        var contextType = scope.ServiceProvider.GetRequiredService<ModuleDbContextRegistry>().ContextTypes.Single(type => type.Name == "InvoicingDbContext");
        var migrator = ((DbContext)scope.ServiceProvider.GetRequiredService(contextType)).GetInfrastructure().GetRequiredService<IMigrator>();
        await ApiFactory.MigratePlatformAsync(scope.ServiceProvider, Ct);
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

    /// <summary>Two tenants: the primary key changes, and the attempts keep pointing at their submission.</summary>
    [Fact]
    public async Task BR33_submissions_from_before_credit_memos_were_sent_stay_those_of_their_invoices()
    {
        await using var database = await CreateDatabaseAsync("submissions_of_stored_invoices");
        await using var services = ApiFactory.CreateMigratorServices(database.ConnectionString);
        await using var scope = services.CreateAsyncScope();
        var contextType = scope.ServiceProvider.GetRequiredService<ModuleDbContextRegistry>().ContextTypes.Single(type => type.Name == "InvoicingDbContext");
        var migrator = ((DbContext)scope.ServiceProvider.GetRequiredService(contextType)).GetInfrastructure().GetRequiredService<IMigrator>();
        await ApiFactory.MigratePlatformAsync(scope.ServiceProvider, Ct);
        await migrator.MigrateAsync("CreditMemos", cancellationToken: Ct);
        await ExecuteAsync(database, """
            INSERT INTO invoicing.posted_invoices (id, tenant_id, no, posting_date, due_date, sales_order_id, sales_order_no,
                seller_name, seller_tax_id, seller_registration_no, seller_address, seller_postal_code, seller_city,
                customer_id, customer_name, customer_tax_id, customer_registration_no, customer_address, customer_postal_code, customer_city,
                net_amount, vat_amount, gross_amount, posted_at, posted_by)
            SELECT gen_random_uuid(), gen_random_uuid(), no, '2026-12-01', '2026-12-01', gen_random_uuid(), 'SO-1',
                'Seller', '101134702', '17162543', 'Ulica 1', '21000', 'Novi Sad',
                gen_random_uuid(), 'Customer', '100002887', '07023014', 'Bulevar 1', '11000', 'Beograd', 1, 0.2, 1.2, now(), 'finance'
            FROM unnest(ARRAY['INV-1', 'INV-2']) AS no;
            INSERT INTO invoicing.e_invoice_submissions (invoice_id, tenant_id, invoice_no, status, request_id, request_may_have_arrived, requested_by, created_at, updated_at)
            SELECT id, tenant_id, no, 'Sent', gen_random_uuid(), true, 'finance', now(), now() FROM invoicing.posted_invoices;
            INSERT INTO invoicing.e_invoice_attempts (id, tenant_id, invoice_id, request_id, requested_by, outcome, started_at, ended_at)
            SELECT gen_random_uuid(), tenant_id, invoice_id, request_id, 'finance', 'Sent', now(), now() FROM invoicing.e_invoice_submissions;
            """);

        await migrator.MigrateAsync(cancellationToken: Ct);

        await using var command = database.CreateCommand("""
            SELECT string_agg(i.no || ' ' || s.kind, ', ' ORDER BY i.no)
            FROM invoicing.posted_invoices i
            JOIN invoicing.e_invoice_submissions s ON s.id = i.id AND s.invoice_id = i.id AND s.tenant_id = i.tenant_id
            JOIN invoicing.e_invoice_attempts a ON a.submission_id = s.id AND a.request_id = s.request_id
            """);
        (await command.ExecuteScalarAsync(Ct)).ShouldBe("INV-1 Invoice, INV-2 Invoice");
    }

    private async Task<NpgsqlDataSource> CreateDatabaseAsync(string name)
    {
        await using var owner = NpgsqlDataSource.Create(api.OwnerConnectionString);
        await ExecuteAsync(owner, $"CREATE DATABASE {name}");
        // Not pooled, so nothing stays open when the test ends.
        return NpgsqlDataSource.Create(
            new NpgsqlConnectionStringBuilder(api.OwnerConnectionString) { Database = name, Pooling = false, PersistSecurityInfo = true }.ConnectionString);
    }

    private static async Task ExecuteAsync(NpgsqlDataSource database, string sql)
    {
        await using var command = database.CreateCommand(sql);
        await command.ExecuteNonQueryAsync(Ct);
    }
}
