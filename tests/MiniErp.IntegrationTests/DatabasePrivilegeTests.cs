using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using MiniErp.IntegrationTests.Inventory;
using MiniErp.IntegrationTests.Sales;
using Npgsql;
using Shouldly;

namespace MiniErp.IntegrationTests;

/// <summary>
/// The API connects as the application role, which has only the table privileges the code needs
/// (ADR-0012). The database itself refuses to change or delete ledger entries (BR-01) and posted
/// documents (BR-06), whatever SQL the application sends. Migrations run under the owner role in a
/// separate process (MiniErp.Migrator), so the API never holds the owner's privileges.
/// </summary>
public class DatabasePrivilegeTests(ApiFactory api)
{
    private const string InsufficientPrivilege = "42501";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// Every schema that is not PostgreSQL's own, with what the application role may do in it,
    /// written out on purpose: a new module schema fails this test until it is listed here.
    /// </summary>
    private static readonly SortedDictionary<string, string> ExpectedSchemaPrivileges = new()
    {
        ["catalog"] = "USAGE",
        ["inventory"] = "USAGE",
        ["invoicing"] = "USAGE",
        ["platform"] = "USAGE",
        ["public"] = "USAGE", // PostgreSQL's default schema: empty, usable by everyone, no CREATE since PostgreSQL 15
        ["sales"] = "USAGE",
    };

    /// <summary>
    /// Every table in every schema that is not PostgreSQL's own, with the privileges the application
    /// role holds on it, written out on purpose: a new table appears here with no privileges and fails
    /// this test until its migration grants exactly what it needs.
    /// </summary>
    private static readonly SortedDictionary<string, string> ExpectedTablePrivileges = new()
    {
        ["catalog.__ef_migrations_history"] = "",
        ["catalog.units_of_measure"] = "SELECT, INSERT, UPDATE",
        ["catalog.vat_exemption_reasons"] = "SELECT, INSERT, UPDATE",
        ["catalog.items"] = "SELECT, INSERT, UPDATE, DELETE",
        ["inventory.__ef_migrations_history"] = "",
        ["inventory.inventory_balances"] = "SELECT, INSERT, UPDATE",
        ["inventory.inventory_ledger_entries"] = "SELECT, INSERT",
        ["inventory.posted_adjustment_lines"] = "SELECT, INSERT",
        ["inventory.posted_adjustments"] = "SELECT, INSERT",
        ["inventory.posted_receipt_lines"] = "SELECT, INSERT",
        ["inventory.posted_receipts"] = "SELECT, INSERT",
        ["inventory.reservations"] = "SELECT, INSERT, UPDATE, DELETE",
        ["inventory.warehouses"] = "SELECT, INSERT, UPDATE, DELETE",
        ["invoicing.__ef_migrations_history"] = "",
        ["invoicing.e_invoice_attempts"] = "SELECT, INSERT",
        ["invoicing.e_invoice_status_readings"] = "SELECT, INSERT, UPDATE",
        ["invoicing.e_invoice_submissions"] = "SELECT, INSERT, UPDATE",
        ["invoicing.e_invoicing_keys"] = "SELECT, INSERT, UPDATE",
        ["invoicing.posted_credit_memo_line_shipments"] = "SELECT, INSERT",
        ["invoicing.posted_credit_memo_lines"] = "SELECT, INSERT",
        ["invoicing.posted_credit_memo_vat_amounts"] = "SELECT, INSERT",
        ["invoicing.posted_credit_memos"] = "SELECT, INSERT",
        ["invoicing.posted_invoice_line_shipments"] = "SELECT, INSERT",
        ["invoicing.posted_invoice_lines"] = "SELECT, INSERT",
        ["invoicing.posted_invoice_vat_amounts"] = "SELECT, INSERT",
        ["invoicing.posted_invoices"] = "SELECT, INSERT",
        ["platform.__ef_migrations_history"] = "",
        ["platform.audit_entries"] = "SELECT",
        ["platform.audit_settings"] = "SELECT, INSERT, UPDATE",
        ["platform.bank_accounts"] = "SELECT, INSERT, UPDATE",
        ["platform.company_information"] = "SELECT, INSERT, UPDATE",
        ["platform.idempotency_records"] = "SELECT, INSERT",
        ["platform.number_series"] = "SELECT, INSERT, UPDATE",
        ["platform.outbox_messages"] = "SELECT, INSERT, UPDATE",
        ["sales.__ef_migrations_history"] = "",
        ["sales.customers"] = "SELECT, INSERT, UPDATE, DELETE",
        ["sales.payment_terms"] = "SELECT, INSERT, UPDATE",
        ["sales.posted_shipment_lines"] = "SELECT, INSERT",
        ["sales.posted_shipment_reversal_lines"] = "SELECT, INSERT",
        ["sales.posted_shipment_reversals"] = "SELECT, INSERT",
        ["sales.posted_shipments"] = "SELECT, INSERT",
        ["sales.sales_order_lines"] = "SELECT, INSERT, UPDATE, DELETE",
        ["sales.sales_orders"] = "SELECT, INSERT, UPDATE",
    };

    [Fact]
    public async Task The_api_connects_as_the_application_role_without_special_attributes()
    {
        await using var command = DataSource.CreateCommand("""
            SELECT rolname, rolsuper, rolcreaterole, rolcreatedb, rolbypassrls
            FROM pg_roles
            WHERE rolname = current_user
            """);
        await using var reader = await command.ExecuteReaderAsync(Ct);

        (await reader.ReadAsync(Ct)).ShouldBeTrue();
        reader.GetString(0).ShouldBe("mini_erp_app");
        reader.GetBoolean(1).ShouldBeFalse("superuser");
        reader.GetBoolean(2).ShouldBeFalse("may create roles");
        reader.GetBoolean(3).ShouldBeFalse("may create databases");
        reader.GetBoolean(4).ShouldBeFalse("bypasses row-level security");
    }

    [Fact]
    public async Task The_application_role_has_exactly_the_expected_table_privileges()
    {
        await using var command = DataSource.CreateCommand("""
            SELECT t.schemaname || '.' || t.tablename,
                   COALESCE(string_agg(p.privilege, ', ' ORDER BY p.position), '')
            FROM pg_tables t
            LEFT JOIN LATERAL (
                SELECT privilege, position
                FROM unnest(ARRAY['SELECT', 'INSERT', 'UPDATE', 'DELETE', 'TRUNCATE', 'REFERENCES', 'TRIGGER'])
                     WITH ORDINALITY AS all_privileges(privilege, position)
                WHERE has_table_privilege(current_user, format('%I.%I', t.schemaname, t.tablename), privilege)
            ) p ON true
            WHERE t.schemaname NOT IN ('pg_catalog', 'information_schema')
            GROUP BY t.schemaname, t.tablename
            """);
        await using var reader = await command.ExecuteReaderAsync(Ct);

        var actual = new SortedDictionary<string, string>();
        while (await reader.ReadAsync(Ct))
        {
            actual.Add(reader.GetString(0), reader.GetString(1));
        }

        actual.ShouldBe(ExpectedTablePrivileges);
    }

    [Fact]
    public async Task The_application_role_can_use_every_schema_but_create_in_none()
    {
        await using var command = DataSource.CreateCommand("""
            SELECT n.nspname,
                   concat_ws(', ',
                       CASE WHEN has_schema_privilege(current_user, n.oid, 'USAGE') THEN 'USAGE' END,
                       CASE WHEN has_schema_privilege(current_user, n.oid, 'CREATE') THEN 'CREATE' END)
            FROM pg_namespace n
            WHERE n.nspname NOT IN ('pg_catalog', 'information_schema')
              AND n.nspname NOT LIKE 'pg\_toast%'
              AND n.nspname NOT LIKE 'pg\_temp\_%'
            """);
        await using var reader = await command.ExecuteReaderAsync(Ct);

        var actual = new SortedDictionary<string, string>();
        while (await reader.ReadAsync(Ct))
        {
            actual.Add(reader.GetString(0), reader.GetString(1));
        }

        actual.ShouldBe(ExpectedSchemaPrivileges);
    }

    [Fact]
    public async Task BR01_the_database_refuses_to_update_or_delete_ledger_entries()
    {
        var tenant = Guid.NewGuid();
        await PostReceiptAsync(tenant);

        await ShouldBeRefusedAsync("UPDATE inventory.inventory_ledger_entries SET quantity = quantity + 1 WHERE tenant_id = @tenant", tenant);
        await ShouldBeRefusedAsync("DELETE FROM inventory.inventory_ledger_entries WHERE tenant_id = @tenant", tenant);

        (await CountAsync("inventory.inventory_ledger_entries", tenant)).ShouldBe(1);
    }

    [Fact]
    public async Task BR06_the_database_refuses_to_update_or_delete_posted_receipts()
    {
        var tenant = Guid.NewGuid();
        await PostReceiptAsync(tenant);

        await ShouldBeRefusedAsync("UPDATE inventory.posted_receipts SET posted_by = 'someone else' WHERE tenant_id = @tenant", tenant);
        await ShouldBeRefusedAsync("DELETE FROM inventory.posted_receipts WHERE tenant_id = @tenant", tenant);
        await ShouldBeRefusedAsync("UPDATE inventory.posted_receipt_lines SET quantity = quantity + 1 WHERE tenant_id = @tenant", tenant);
        await ShouldBeRefusedAsync("DELETE FROM inventory.posted_receipt_lines WHERE tenant_id = @tenant", tenant);

        (await CountAsync("inventory.posted_receipts", tenant)).ShouldBe(1);
        (await CountAsync("inventory.posted_receipt_lines", tenant)).ShouldBe(1);
    }

    [Fact]
    public async Task BR06_the_database_refuses_to_update_or_delete_posted_adjustments()
    {
        var tenant = Guid.NewGuid();
        var (warehouseId, itemId) = await PostReceiptAsync(tenant);
        await PostAdjustmentAsync(tenant, warehouseId, itemId);

        await ShouldBeRefusedAsync("UPDATE inventory.posted_adjustments SET reason = 'another reason' WHERE tenant_id = @tenant", tenant);
        await ShouldBeRefusedAsync("DELETE FROM inventory.posted_adjustments WHERE tenant_id = @tenant", tenant);
        await ShouldBeRefusedAsync("UPDATE inventory.posted_adjustment_lines SET quantity = quantity + 1 WHERE tenant_id = @tenant", tenant);
        await ShouldBeRefusedAsync("DELETE FROM inventory.posted_adjustment_lines WHERE tenant_id = @tenant", tenant);

        (await CountAsync("inventory.posted_adjustments", tenant)).ShouldBe(1);
        (await CountAsync("inventory.posted_adjustment_lines", tenant)).ShouldBe(1);
    }

    [Fact]
    public async Task BR06_the_database_refuses_to_update_or_delete_posted_shipments()
    {
        var orders = new SalesOrderTestData(api);
        var company = await orders.CreateCompanyAsync();
        var bolt = await orders.CreateItemWithStockAsync(company, "BOLT", 5m);
        var order = await orders.CreateReleasedOrderAsync(company, (bolt, 1m));
        using var admin = api.CreateClientFor(company.Tenant, "Admin");
        var shipped = await SalesOrderTestData.ShipAsync(admin, order, (order.Lines[0].Id, 1m));
        shipped.StatusCode.ShouldBe(HttpStatusCode.Created);
        (await SalesOrderTestData.SendAsync(
            admin, HttpMethod.Post, $"{shipped.Headers.Location}/reversals", (await orders.ReadOrderAsync(company, order.Id)).ETag,
            new { reason = "Returned", lines = new[] { new { shipmentLineNo = 1, quantity = 1m } } })).StatusCode.ShouldBe(HttpStatusCode.Created);

        await ShouldBeRefusedAsync("UPDATE sales.posted_shipment_reversals SET reason = 'another reason' WHERE tenant_id = @tenant", company.Tenant);
        await ShouldBeRefusedAsync("DELETE FROM sales.posted_shipment_reversals WHERE tenant_id = @tenant", company.Tenant);
        await ShouldBeRefusedAsync("UPDATE sales.posted_shipment_reversal_lines SET quantity = quantity + 1 WHERE tenant_id = @tenant", company.Tenant);
        await ShouldBeRefusedAsync("DELETE FROM sales.posted_shipment_reversal_lines WHERE tenant_id = @tenant", company.Tenant);
        await ShouldBeRefusedAsync("UPDATE sales.posted_shipments SET customer_name = 'someone else' WHERE tenant_id = @tenant", company.Tenant);
        await ShouldBeRefusedAsync("DELETE FROM sales.posted_shipments WHERE tenant_id = @tenant", company.Tenant);
        await ShouldBeRefusedAsync("UPDATE sales.posted_shipment_lines SET quantity = quantity + 1 WHERE tenant_id = @tenant", company.Tenant);
        await ShouldBeRefusedAsync("DELETE FROM sales.posted_shipment_lines WHERE tenant_id = @tenant", company.Tenant);

        (await CountAsync("sales.posted_shipments", company.Tenant)).ShouldBe(1);
        (await CountAsync("sales.posted_shipment_lines", company.Tenant)).ShouldBe(1);
    }

    [Fact]
    public async Task BR06_the_database_refuses_to_update_or_delete_posted_invoices_and_credit_memos()
    {
        var orders = new SalesOrderTestData(api);
        var company = await orders.CreateCompanyAsync();
        var bolt = await orders.CreateItemWithStockAsync(company, "BOLT", 5m);
        var order = await orders.CreatePartiallyShippedOrderAsync(company, (bolt, 1m));
        using var admin = api.CreateClientFor(company.Tenant, "Admin");
        (await admin.PutAsJsonAsync(
            "/api/platform/company",
            new { name = "Prodavac d.o.o.", taxId = "101134702", registrationNo = "17162543", address = "Ulica 2", postalCode = "21000", city = "Novi Sad" },
            Ct)).IsSuccessStatusCode.ShouldBeTrue();
        var invoice = await SalesOrderTestData.SendAsync(
            admin, HttpMethod.Post, $"{SalesOrderTestData.OrdersUrl}/{order.Id}/invoices", order.ETag,
            SalesOrderTestData.ShipmentBody((order.Lines[0].Id, 1m)));
        invoice.StatusCode.ShouldBe(HttpStatusCode.Created);
        order = await orders.ReadOrderAsync(company, order.Id);
        (await SalesOrderTestData.SendAsync(
            admin, HttpMethod.Post, $"{invoice.Headers.Location}/credit-memos", order.ETag,
            new { reason = "Wrong", lines = new[] { new { invoiceLineNo = 1, quantity = 1m } } })).StatusCode.ShouldBe(HttpStatusCode.Created);

        foreach (var (table, column) in new[]
        {
            ("posted_invoices", "vat_amount"), ("posted_invoice_lines", "quantity"),
            ("posted_invoice_vat_amounts", "vat_amount"), ("posted_invoice_line_shipments", "quantity"),
            ("posted_credit_memos", "vat_amount"), ("posted_credit_memo_lines", "quantity"),
            ("posted_credit_memo_vat_amounts", "vat_amount"), ("posted_credit_memo_line_shipments", "quantity"),
        })
        {
            await ShouldBeRefusedAsync($"UPDATE invoicing.{table} SET {column} = {column} + 1 WHERE tenant_id = @tenant", company.Tenant);
            await ShouldBeRefusedAsync($"DELETE FROM invoicing.{table} WHERE tenant_id = @tenant", company.Tenant);
            (await CountAsync($"invoicing.{table}", company.Tenant)).ShouldBe(1);
        }
    }

    private NpgsqlDataSource DataSource => api.Services.GetRequiredService<NpgsqlDataSource>();

    // Raw SQL bypasses the tenant filter, so every statement here filters by tenant itself (ADR-0003).
    private async Task ShouldBeRefusedAsync(string sql, Guid tenant)
    {
        await using var connection = await api.OpenConnectionForAsync(tenant, Ct);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("tenant", tenant);

        var error = await Should.ThrowAsync<PostgresException>(() => command.ExecuteNonQueryAsync(Ct));

        error.SqlState.ShouldBe(InsufficientPrivilege, sql);
    }

    private async Task<long> CountAsync(string table, Guid tenant)
    {
        await using var connection = await api.OpenConnectionForAsync(tenant, Ct);
        await using var command = new NpgsqlCommand($"SELECT count(*) FROM {table} WHERE tenant_id = @tenant", connection);
        command.Parameters.AddWithValue("tenant", tenant);
        return (long)(await command.ExecuteScalarAsync(Ct))!;
    }

    private async Task<(Guid WarehouseId, Guid ItemId)> PostReceiptAsync(Guid tenant)
    {
        var stock = new StockTestData(api);
        var warehouseId = await stock.CreateWarehouseAsync(tenant, "MAIN");
        var itemId = await stock.CreateItemAsync(tenant, "BOLT-M8", "Bolt M8");
        await stock.ReceiveAsync(tenant, warehouseId, (itemId, 5m));
        return (warehouseId, itemId);
    }

    private async Task PostAdjustmentAsync(Guid tenant, Guid warehouseId, Guid itemId)
    {
        using var admin = api.CreateClientFor(tenant, "Admin");
        var adjustment = await admin.PostAsJsonAsync(
            "/api/inventory/adjustments",
            new { warehouseId, reason = "Damaged", lines = new[] { new { itemId, entryType = "NegativeAdjustment", quantity = 1m } } },
            Ct);
        adjustment.StatusCode.ShouldBe(HttpStatusCode.Created);
    }
}
