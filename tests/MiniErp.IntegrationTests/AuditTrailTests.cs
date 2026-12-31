using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using MiniErp.IntegrationTests.Invoicing;
using MiniErp.IntegrationTests.Sales;
using MiniErp.Platform.Auditing;
using MiniErp.Platform.Numbering;
using MiniErp.Platform.Security;
using Npgsql;
using Shouldly;

namespace MiniErp.IntegrationTests;

/// <summary>
/// Who changed what and when, with the old and the new values (BR-36), and the settings of the trail (BR-37).
/// The database writes it, so the tests also change rows behind the back of the API (ADR-0030).
/// </summary>
public class AuditTrailTests(ApiFactory api)
{
    private const string Entries = "/api/platform/audit/entries";
    private const string Settings = "/api/platform/audit/settings";
    private const string InsufficientPrivilege = "42501";

    private readonly SalesOrderTestData _orders = new(api);

    private sealed record Entry(
        Guid Id, DateTimeOffset ChangedAt, string Origin, string? UserId, string? UserName, string DatabaseUser,
        string Table, string RowId, Guid? ParentId, string Action, JsonElement Changes)
    {
        public string? Old(string column) => Changes.GetProperty(column).GetProperty("old").ToString();

        public string? New(string column) => Changes.GetProperty(column).GetProperty("new").ToString();

        public string[] Columns => Changes.EnumerateObject().Select(change => change.Name).Order(StringComparer.Ordinal).ToArray();
    }

    private sealed record Page(Entry[] Entries, Guid? Next);

    private sealed record AuditSettings(bool IsEnabled, int KeepMonths);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task BR36_a_changed_price_is_recorded_with_the_user_the_time_and_both_values()
    {
        var (tenant, user) = (Guid.NewGuid(), Guid.NewGuid().ToString());
        var item = await new Inventory.StockTestData(api).CreateItemAsync(tenant, "BOLT");
        using var client = api.CreateClientWithToken(TestTokens.ForUser(user, tenant, "Admin"));
        var before = await client.GetAsync($"/api/catalog/items/{item}", Ct);
        var body = await before.Content.ReadFromJsonAsync<JsonElement>(Ct);

        (await SalesOrderTestData.SendAsync(client, HttpMethod.Put, $"/api/catalog/items/{item}", before.Headers.ETag!.Tag, new
        {
            name = body.GetProperty("name").GetString(),
            unitPrice = 123.45m,
            vatRate = body.GetProperty("vatRate").GetString(),
            unitOfMeasureId = body.GetProperty("unitOfMeasureId").GetGuid(),
        })).StatusCode.ShouldBe(HttpStatusCode.OK);

        var entry = (await ReadAsync(tenant, "catalog.items", item)).First();
        entry.Action.ShouldBe("Update");
        entry.Origin.ShouldBe("Request");
        entry.UserId.ShouldBe(user);
        entry.UserName.ShouldBe("test.user");
        entry.ChangedAt.ShouldBe(DateTimeOffset.UtcNow, TimeSpan.FromMinutes(1));
        entry.Columns.ShouldBe(["unit_price"]); // only what changed
        entry.Old("unit_price").ShouldBe(body.GetProperty("unitPrice").GetRawText());
        entry.New("unit_price").ShouldBe("123.45");
    }

    [Fact]
    public async Task BR36_a_new_row_is_recorded_with_its_values()
    {
        var company = await _orders.CreateCompanyAsync();

        var entry = (await ReadAsync(company.Tenant, "sales.customers", company.CustomerId)).ShouldHaveSingleItem();

        entry.Action.ShouldBe("Insert");
        entry.New("name").ShouldBe("Alfa d.o.o.");
        entry.Old("name").ShouldBeEmpty();
        entry.Columns.ShouldNotContain("tenant_id");
    }

    [Fact]
    public async Task BR36_changes_and_removals_of_a_line_are_found_under_its_order()
    {
        var company = await _orders.CreateCompanyAsync();
        var item = await _orders.CreateItemWithStockAsync(company, "BOLT", 100m);
        var (id, etag) = await _orders.CreateOrderAsync(company, (item, 10m));
        var line = (await _orders.ReadOrderAsync(company, id)).Lines.Single().Id;
        using var sales = api.CreateClientFor(company.Tenant, "Sales");

        var changed = await SalesOrderTestData.SendAsync(
            sales, HttpMethod.Put, $"/api/sales/orders/{id}/lines/{line}", etag, new { quantity = 100m, unitPrice = 5m });
        changed.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await SalesOrderTestData.SendAsync(sales, HttpMethod.Delete, $"/api/sales/orders/{id}/lines/{line}", changed.Headers.ETag!.Tag, null))
            .IsSuccessStatusCode.ShouldBeTrue();

        var lines = (await ReadAsync(company.Tenant, "sales.sales_order_lines", id)).ToList();
        lines.Select(entry => entry.Action).ShouldBe(["Delete", "Update", "Insert"]);
        lines.ShouldAllBe(entry => entry.ParentId == id && entry.RowId == line.ToString());
        decimal.Parse(lines[1].Old("quantity")!, System.Globalization.CultureInfo.InvariantCulture).ShouldBe(10m);
        decimal.Parse(lines[1].New("quantity")!, System.Globalization.CultureInfo.InvariantCulture).ShouldBe(100m);
    }

    [Fact]
    public async Task BR36_a_change_past_the_application_is_recorded_as_one_of_the_database()
    {
        var company = await _orders.CreateCompanyAsync();

        await ExecuteAsOwnerAsync("UPDATE sales.customers SET name = 'Someone else' WHERE tenant_id = @tenant", company.Tenant);
        // The same connections as the API uses: the identity of an earlier request must not stay on them.
        await ExecuteAsApplicationAsync("UPDATE sales.customers SET name = 'Another' WHERE tenant_id = @tenant", company.Tenant);

        var entries = (await ReadAsync(company.Tenant, "sales.customers", company.CustomerId)).ToList();
        entries.Take(2).ShouldAllBe(entry => entry.Origin == "Database" && entry.UserId == null && entry.UserName == null);
        entries.Take(2).Select(entry => entry.DatabaseUser).ShouldBe(["mini_erp_app", "mini_erp"]);
        entries[0].Old("name").ShouldBe("Someone else");
        entries[0].New("name").ShouldBe("Another");
        entries[2].Origin.ShouldBe("Request");
    }

    /// <summary>Only possible past the application. Each company learns what it lost or got, and nothing about the other one.</summary>
    [Fact]
    public async Task BR36_a_row_moved_to_another_tenant_is_recorded_for_both()
    {
        var (from, to) = (await _orders.CreateCompanyAsync(), Guid.NewGuid());
        using var admin = api.CreateClientFor(from.Tenant, "Admin");

        await ExecuteAsOwnerAsync($"UPDATE sales.customers SET tenant_id = '{to}', name = 'Moved' WHERE tenant_id = @tenant", from.Tenant);

        var lost = (await ReadAsync(from.Tenant, "sales.customers", from.CustomerId)).First();
        (lost.Action, lost.Origin, lost.Old("name"), lost.New("name")).ShouldBe(("Delete", "Database", "Alfa d.o.o.", ""));
        var got = (await ReadAsync(to, "sales.customers", from.CustomerId)).ShouldHaveSingleItem();
        (got.Action, got.Origin, got.Old("name"), got.New("name")).ShouldBe(("Insert", "Database", "", "Moved"));

        // Back again, while the trail of the company that gets it is off: only the other one has an entry.
        (await admin.PutAsJsonAsync(Settings, new { isEnabled = false, keepMonths = 12 }, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        await ExecuteAsOwnerAsync($"UPDATE sales.customers SET tenant_id = '{from.Tenant}' WHERE tenant_id = @tenant", to);

        (await ReadAsync(to, "sales.customers", from.CustomerId)).First().Action.ShouldBe("Delete");
        (await ReadAsync(from.Tenant, "sales.customers", from.CustomerId)).First().Id.ShouldBe(lost.Id);
    }

    [Fact]
    public async Task BR36_a_change_by_background_work_is_recorded_as_such()
    {
        var tenant = Guid.NewGuid();
        await using var scope = api.Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<MessageTenant>().TenantId = tenant; // as the outbox processor does

        await scope.ServiceProvider.GetRequiredService<INumberSeriesService>().NextAsync("CUST", Ct);

        var entry = (await ReadAsync(tenant)).ShouldHaveSingleItem();
        entry.Origin.ShouldBe("Background");
        entry.UserId.ShouldBeNull();
    }

    /// <summary>What the application changes in them is not recorded, because the postings themselves already say who posted.</summary>
    [Fact]
    public async Task BR36_stock_and_postings_are_recorded_only_when_changed_past_the_application()
    {
        var company = await _orders.CreateCompanyAsync();
        await _orders.CreateItemWithStockAsync(company, "BOLT", 5m);
        string[] tables = ["inventory.inventory_ledger_entries", "inventory.inventory_balances", "inventory.posted_receipts"];
        foreach (var table in tables)
        {
            (await ReadAsync(company.Tenant, table)).ShouldBeEmpty(table);
        }

        await ExecuteAsOwnerAsync("UPDATE inventory.inventory_ledger_entries SET quantity = 500 WHERE tenant_id = @tenant", company.Tenant);
        await ExecuteAsOwnerAsync("UPDATE inventory.inventory_balances SET on_hand = 500 WHERE tenant_id = @tenant", company.Tenant);
        await ExecuteAsOwnerAsync("UPDATE inventory.posted_receipts SET posted_by = 'nobody' WHERE tenant_id = @tenant", company.Tenant);

        foreach (var table in tables)
        {
            (await ReadAsync(company.Tenant, table)).ShouldHaveSingleItem().Origin.ShouldBe("Database");
        }
    }

    /// <summary>One line of a document of each module, which is found by its document, and one e-invoice.</summary>
    [Fact]
    public async Task BR36_lines_of_posted_documents_and_e_invoices_are_recorded_when_changed_past_the_application()
    {
        var invoices = new InvoiceTestData(api);
        var company = await invoices.CreateSellerAsync();
        var bolt = await invoices.CreateItemAsync(company, "BOLT", 1m, "Standard");
        var order = await _orders.CreatePartiallyShippedOrderAsync(company, (bolt, 4m));
        using var admin = api.CreateClientFor(company.Tenant, "Admin");
        var posted = await InvoiceTestData.InvoiceAsync(admin, order, null, (order.Lines[0].Id, 1m));
        var invoiceId = (await posted.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetGuid();
        (string Table, string Change)[] tables =
        [
            ("sales.posted_shipment_lines", "quantity = quantity + 1"),
            ("invoicing.posted_invoice_lines", "quantity = quantity + 1"),
            ("invoicing.e_invoice_submissions", "status = 'Withdrawn'"),
        ];

        foreach (var (table, change) in tables)
        {
            (await ReadAsync(company.Tenant, table)).ShouldBeEmpty(table);
            await ExecuteAsOwnerAsync($"UPDATE {table} SET {change} WHERE tenant_id = @tenant", company.Tenant);
        }

        var shipmentLine = (await ReadAsync(company.Tenant, "sales.posted_shipment_lines")).ShouldHaveSingleItem();
        (shipmentLine.Origin, shipmentLine.ParentId).ShouldBe(("Database", await ShipmentIdAsync(company.Tenant)));
        var invoiceLine = (await ReadAsync(company.Tenant, "invoicing.posted_invoice_lines")).ShouldHaveSingleItem();
        (invoiceLine.Origin, invoiceLine.ParentId).ShouldBe(("Database", invoiceId));
        var submission = (await ReadAsync(company.Tenant, "invoicing.e_invoice_submissions")).ShouldHaveSingleItem();
        (submission.Origin, submission.RowId, submission.New("status")).ShouldBe(("Database", invoiceId.ToString(), "Withdrawn"));
    }

    [Fact]
    public async Task BR36_numbers_handed_out_are_not_recorded_but_a_counter_changed_past_the_application_is()
    {
        var company = await _orders.CreateCompanyAsync(); // takes numbers
        await _orders.CreateOrderAsync(company);
        await _orders.CreateOrderAsync(company);

        var orders = (await ReadAsync(company.Tenant, "platform.number_series")).Where(entry => entry.RowId == "SO/0").ToList();
        orders.ShouldHaveSingleItem().Action.ShouldBe("Insert");
        orders[0].Origin.ShouldBe("Request");

        await ExecuteAsOwnerAsync("UPDATE platform.number_series SET last_no = 900 WHERE code = 'SO' AND tenant_id = @tenant", company.Tenant);

        var changed = (await ReadAsync(company.Tenant, "platform.number_series")).First();
        changed.Origin.ShouldBe("Database");
        changed.New("last_no").ShouldBe("900");
    }

    /// <summary>This endpoint changes the row with one UPDATE and not through a loaded entity.</summary>
    [Fact]
    public async Task BR36_a_change_that_does_not_load_the_row_is_recorded_too()
    {
        var tenant = Guid.NewGuid();
        using var admin = api.CreateClientFor(tenant, "Admin");
        var year = DateTime.UtcNow.Year;
        var url = $"/api/platform/number-series/INV/{year}";
        (await admin.PutAsJsonAsync(url, new { prefix = "A-", digits = 5 }, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);

        (await admin.PutAsJsonAsync(url, new { prefix = "B-", digits = 5 }, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);

        var entry = (await ReadAsync(tenant, "platform.number_series")).First();
        entry.Action.ShouldBe("Update");
        entry.Columns.ShouldBe(["prefix"]);
        entry.UserName.ShouldBe("test.user");
    }

    [Fact]
    public async Task BR36_secrets_and_pictures_are_recorded_without_their_content()
    {
        var tenant = Guid.NewGuid();
        using var admin = api.CreateClientFor(tenant, "Admin");
        (await admin.PutAsJsonAsync("/api/invoicing/e-invoicing-key", new { apiKey = "my-secret-key" }, Ct)).IsSuccessStatusCode.ShouldBeTrue();

        var entry = (await ReadAsync(tenant, "invoicing.e_invoicing_keys")).ShouldHaveSingleItem();

        entry.Changes.GetProperty("encrypted").GetRawText().Replace(" ", "").ShouldBe("""{"hidden":true}""");

        (await admin.PutAsJsonAsync(
            "/api/platform/company",
            new { name = "Alfa d.o.o.", taxId = "100002887", registrationNo = "07023014", address = "Bulevar 1", postalCode = "11000", city = "Beograd" },
            Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        await ExecuteAsOwnerAsync("UPDATE platform.company_information SET logo = 'picture'::bytea WHERE tenant_id = @tenant", tenant);

        var logo = (await ReadAsync(tenant, "platform.company_information")).First();
        logo.Columns.ShouldBe(["logo"]);
        logo.Changes.GetProperty("logo").GetRawText().Replace(" ", "").ShouldBe("""{"hidden":true}""");
    }

    [Fact]
    public async Task BR36_a_change_that_is_rolled_back_leaves_no_entry()
    {
        var company = await _orders.CreateCompanyAsync();
        await using var owner = NpgsqlDataSource.Create(api.OwnerConnectionString);
        await using var connection = await owner.OpenConnectionAsync(Ct);
        await using (var transaction = await connection.BeginTransactionAsync(Ct))
        {
            await using var command = new NpgsqlCommand("UPDATE sales.customers SET name = 'x' WHERE tenant_id = @tenant", connection, transaction);
            command.Parameters.AddWithValue("tenant", company.Tenant);
            (await command.ExecuteNonQueryAsync(Ct)).ShouldBe(1);
            await transaction.RollbackAsync(Ct);
        }

        (await ReadAsync(company.Tenant, "sales.customers")).ShouldHaveSingleItem().Action.ShouldBe("Insert");
    }

    [Fact]
    public async Task BR36_the_time_is_the_one_of_the_change_and_not_of_the_start_of_its_transaction()
    {
        var company = await _orders.CreateCompanyAsync();
        await using var change = await _orders.OpenTransactionAsync("SELECT clock_timestamp() WHERE @id <> @tenant", Guid.Empty, company.Tenant);
        await Task.Delay(500, Ct);
        var before = DateTimeOffset.UtcNow;
        await Task.Delay(500, Ct);

        await SalesOrderTestData.ExecuteAsync(change, "UPDATE sales.customers SET name = 'x' WHERE id = @id AND tenant_id = @tenant", company.CustomerId, company.Tenant);
        await change.CommitAsync(Ct);

        (await ReadAsync(company.Tenant, "sales.customers")).First().ChangedAt.ShouldBeGreaterThan(before);
    }

    [Fact]
    public async Task BR36_the_application_cannot_write_change_or_delete_entries()
    {
        var company = await _orders.CreateCompanyAsync();

        foreach (var sql in new[]
        {
            "UPDATE platform.audit_entries SET user_name = 'x' WHERE tenant_id = @tenant",
            "DELETE FROM platform.audit_entries WHERE tenant_id = @tenant",
            "INSERT INTO platform.audit_entries (tenant_id) VALUES (@tenant)",
        })
        {
            (await Should.ThrowAsync<PostgresException>(() => ExecuteAsApplicationAsync(sql, company.Tenant)))
                .SqlState.ShouldBe(InsufficientPrivilege);
        }
    }

    /// <summary>A new table fails this test until its migration adds a trigger, or it is listed here.</summary>
    [Fact]
    public async Task BR36_every_table_of_a_tenant_is_in_the_trail()
    {
        await using var command = api.Services.GetRequiredService<NpgsqlDataSource>().CreateCommand("""
            SELECT c.oid::regclass::text
            FROM pg_class c
            JOIN pg_namespace n ON n.oid = c.relnamespace
            JOIN pg_attribute a ON a.attrelid = c.oid AND a.attname = 'tenant_id'
            WHERE c.relkind = 'r' AND n.nspname NOT IN ('pg_catalog', 'information_schema')
              AND NOT EXISTS (SELECT FROM pg_trigger t WHERE t.tgrelid = c.oid AND t.tgname = 'record_change' AND t.tgenabled = 'O')
            ORDER BY 1
            """);
        await using var reader = await command.ExecuteReaderAsync(Ct);
        var without = new List<string>();
        while (await reader.ReadAsync(Ct))
        {
            without.Add(reader.GetString(0));
        }

        without.ShouldBe(["platform.audit_entries", "platform.idempotency_records", "platform.outbox_messages"]);
    }

    [Fact]
    public async Task BR36_entries_come_newest_first_and_in_pages()
    {
        var company = await _orders.CreateCompanyAsync();
        for (var i = 0; i < 4; i++)
        {
            await ExecuteAsOwnerAsync($"UPDATE sales.customers SET name = 'Name {i}' WHERE tenant_id = @tenant", company.Tenant);
        }

        using var finance = api.CreateClientFor(company.Tenant, "Finance");
        var url = $"{Entries}?table=sales.customers&limit=3";
        var first = (await finance.GetFromJsonAsync<Page>(url, Ct))!;
        var second = (await finance.GetFromJsonAsync<Page>($"{url}&after={first.Next}", Ct))!;

        first.Entries.Select(entry => entry.New("name")).ShouldBe(["Name 3", "Name 2", "Name 1"]);
        second.Entries.Select(entry => entry.New("name")).ShouldBe(["Name 0", "Alfa d.o.o."]);
        second.Next.ShouldBeNull();
    }

    [Fact]
    public async Task BR13_another_tenant_sees_neither_the_entries_nor_the_settings()
    {
        var company = await _orders.CreateCompanyAsync();
        using var admin = api.CreateClientFor(company.Tenant, "Admin");
        (await admin.PutAsJsonAsync(Settings, new { isEnabled = false, keepMonths = 24 }, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        var other = Guid.NewGuid();

        (await ReadAsync(other, "sales.customers", company.CustomerId)).ShouldBeEmpty();
        (await ReadAsync(other)).ShouldBeEmpty();
        using var stranger = api.CreateClientFor(other, "Admin");
        (await stranger.GetFromJsonAsync<AuditSettings>(Settings, Ct)).ShouldBe(new AuditSettings(true, 12));
        (await stranger.PutAsJsonAsync(Settings, new { isEnabled = true, keepMonths = 6 }, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await admin.GetFromJsonAsync<AuditSettings>(Settings, Ct)).ShouldBe(new AuditSettings(false, 24));
    }

    [Fact]
    public async Task BR37_the_trail_can_be_switched_off_and_on_and_every_switch_is_recorded()
    {
        var company = await _orders.CreateCompanyAsync();
        using var admin = api.CreateClientFor(company.Tenant, "Admin");
        var off = await admin.PutAsJsonAsync(Settings, new { isEnabled = false, keepMonths = 12 }, Ct);
        off.StatusCode.ShouldBe(HttpStatusCode.OK);

        await ExecuteAsOwnerAsync("UPDATE sales.customers SET name = 'While off' WHERE tenant_id = @tenant", company.Tenant);
        (await SalesOrderTestData.SendAsync(admin, HttpMethod.Put, Settings, off.Headers.ETag!.Tag, new { isEnabled = true, keepMonths = 12 }))
            .StatusCode.ShouldBe(HttpStatusCode.OK);
        await ExecuteAsOwnerAsync("UPDATE sales.customers SET name = 'While on' WHERE tenant_id = @tenant", company.Tenant);

        (await ReadAsync(company.Tenant, "sales.customers")).Select(entry => entry.New("name")).ShouldBe(["While on", "Alfa d.o.o."]);
        var switches = (await ReadAsync(company.Tenant, "platform.audit_settings")).ToList();
        switches.Select(entry => entry.New("is_enabled")).ShouldBe(["True", "False"]);
        switches.ShouldAllBe(entry => entry.UserName == "test.user");
    }

    [Fact]
    public async Task BR37_a_switch_past_the_application_is_recorded_too()
    {
        var tenant = Guid.NewGuid();

        await ExecuteAsOwnerAsync("INSERT INTO platform.audit_settings (tenant_id, is_enabled, keep_months) VALUES (@tenant, false, 12)", tenant);

        (await ReadAsync(tenant, "platform.audit_settings")).ShouldHaveSingleItem().Origin.ShouldBe("Database");
    }

    [Theory]
    [InlineData("Finance")]
    [InlineData("Sales")]
    [InlineData("Warehouse")]
    public async Task BR37_only_an_admin_changes_the_settings(string role)
    {
        using var client = api.CreateClientFor(Guid.NewGuid(), role);

        (await client.PutAsJsonAsync(Settings, new { isEnabled = false, keepMonths = 12 }, Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    [Theory]
    [InlineData("Sales")]
    [InlineData("Warehouse")]
    public async Task BR36_only_an_admin_and_finance_read_the_trail(string role)
    {
        using var client = api.CreateClientFor(Guid.NewGuid(), role);

        (await client.GetAsync(Entries, Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await client.GetAsync(Settings, Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    [Theory]
    [InlineData("""{"isEnabled":true,"keepMonths":5}""", "keepMonths")]
    [InlineData("""{"isEnabled":true,"keepMonths":121}""", "keepMonths")]
    [InlineData("""{"isEnabled":true}""", "keepMonths")]
    [InlineData("""{"keepMonths":12}""", "isEnabled")]
    public async Task BR37_wrong_settings_are_refused(string body, string field)
    {
        using var admin = api.CreateClientFor(Guid.NewGuid(), "Admin");

        var response = await admin.PutAsync(Settings, new StringContent(body, System.Text.Encoding.UTF8, "application/json"), Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("errors").TryGetProperty(field, out _).ShouldBeTrue();
    }

    [Fact]
    public async Task BR37_a_change_of_the_settings_needs_the_current_version()
    {
        using var admin = api.CreateClientFor(Guid.NewGuid(), "Admin");
        var first = await admin.PutAsJsonAsync(Settings, new { isEnabled = true, keepMonths = 24 }, Ct);
        var body = new { isEnabled = true, keepMonths = 36 };

        (await admin.PutAsJsonAsync(Settings, body, Ct)).StatusCode.ShouldBe(HttpStatusCode.PreconditionRequired);
        (await SalesOrderTestData.SendAsync(admin, HttpMethod.Put, Settings, first.Headers.ETag!.Tag, body)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await SalesOrderTestData.SendAsync(admin, HttpMethod.Put, Settings, first.Headers.ETag!.Tag, body)).StatusCode.ShouldBe(HttpStatusCode.PreconditionFailed);
    }

    [Fact]
    public async Task BR37_an_etag_for_settings_that_nobody_has_changed_answers_412()
    {
        using var admin = api.CreateClientFor(Guid.NewGuid(), "Admin");

        (await SalesOrderTestData.SendAsync(admin, HttpMethod.Put, Settings, "\"1\"", new { isEnabled = false, keepMonths = 12 }))
            .StatusCode.ShouldBe(HttpStatusCode.PreconditionFailed);

        (await admin.GetFromJsonAsync<AuditSettings>(Settings, Ct)).ShouldBe(new AuditSettings(true, 12));
    }

    [Fact]
    public async Task BR37_of_two_first_changes_of_the_settings_at_the_same_time_the_second_answers_412()
    {
        var tenant = Guid.NewGuid();
        using var admin = api.CreateClientFor(tenant, "Admin");

        // Not committed yet, so the request does not see it, adds the settings too and waits at the key.
        await using var first = await _orders.OpenTransactionAsync(
            "INSERT INTO platform.audit_settings (tenant_id, is_enabled, keep_months) VALUES (@tenant, true, 24) RETURNING @id", Guid.Empty, tenant);
        var second = admin.PutAsJsonAsync(Settings, new { isEnabled = false, keepMonths = 6 }, Ct);
        (await _orders.WaitUntilBlockedByAsync(first.Connection.ProcessID, second)).ShouldNotBeNull("the second change should be waiting for the first");
        await first.CommitAsync(Ct);

        (await second).StatusCode.ShouldBe(HttpStatusCode.PreconditionFailed);
        (await admin.GetFromJsonAsync<AuditSettings>(Settings, Ct)).ShouldBe(new AuditSettings(true, 24));
    }

    [Fact]
    public async Task BR37_old_entries_are_deleted_after_a_year_or_after_the_chosen_time()
    {
        var (withDefault, chosen) = (Guid.NewGuid(), Guid.NewGuid());
        using var admin = api.CreateClientFor(chosen, "Admin");
        (await admin.PutAsJsonAsync(Settings, new { isEnabled = true, keepMonths = 6 }, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        foreach (var tenant in new[] { withDefault, chosen })
        {
            foreach (var months in new[] { 5, 7, 13 })
            {
                await AddOldEntryAsync(tenant, months);
            }
        }

        // As the application: it may run the function, though it may not delete entries itself.
        await using var cleanUp = api.Services.GetRequiredService<NpgsqlDataSource>().CreateCommand("SELECT platform.delete_old_audit_entries(1000)");
        await cleanUp.ExecuteScalarAsync(Ct);

        (await ReadAsync(withDefault, "old")).Select(entry => entry.RowId).Order().ShouldBe(["5", "7"]);
        (await ReadAsync(chosen, "old")).Select(entry => entry.RowId).ShouldBe(["5"]);
    }

    /// <summary>Millions of entries can be due at once, when an Admin shortens the time. In one statement they would run into its timeout.</summary>
    [Fact]
    public async Task BR37_old_entries_are_deleted_in_parts_until_none_is_left()
    {
        var tenant = Guid.NewGuid();
        for (var i = 0; i < 5; i++)
        {
            await AddOldEntryAsync(tenant, 13);
        }

        var database = api.Services.GetRequiredService<NpgsqlDataSource>();
        await using (var one = database.CreateCommand("SELECT platform.delete_old_audit_entries(1)"))
        {
            ((long)(await one.ExecuteScalarAsync(Ct))!).ShouldBeLessThanOrEqualTo(1); // 0 when another test cleans up now
        }

        await new AuditCleanUp(database, TimeProvider.System, NullLogger<AuditCleanUp>.Instance).DeleteOldAsync(1, Ct);

        (await ReadAsync(tenant, "old")).ShouldBeEmpty();
    }

    [Fact]
    public async Task BR37_the_api_deletes_old_entries_by_itself()
    {
        var tenant = Guid.NewGuid();
        await AddOldEntryAsync(tenant, 13);
        await AddOldEntryAsync(tenant, 1);

        await using var host = api.WithWebHostBuilder(_ => { });
        _ = host.Server; // starts it

        var left = await ReadAsync(tenant);
        for (var i = 0; i < 100 && left.Length > 1; i++)
        {
            await Task.Delay(100, Ct);
            left = await ReadAsync(tenant);
        }

        left.ShouldHaveSingleItem().RowId.ShouldBe("1");
    }

    private async Task AddOldEntryAsync(Guid tenant, int months) => await ExecuteAsOwnerAsync(
        $"""
        INSERT INTO platform.audit_entries (id, tenant_id, changed_at, origin, database_user, table_name, row_id, action, changes)
        VALUES (uuidv7(interval '-{months} months'), @tenant, now() - interval '{months} months', 'Request', 'test', 'old', '{months}', 'Update', jsonb_build_object())
        """,
        tenant);

    private async Task<Entry[]> ReadAsync(Guid tenant, string? table = null, Guid? rowId = null)
    {
        using var finance = api.CreateClientFor(tenant, "Finance");
        var response = await finance.GetAsync($"{Entries}?limit=100&table={table}&rowId={rowId}", Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        return (await response.Content.ReadFromJsonAsync<Page>(Ct))!.Entries;
    }

    private async Task<Guid> ShipmentIdAsync(Guid tenant)
    {
        await using var connection = await api.OpenConnectionForAsync(tenant, Ct);
        await using var command = new NpgsqlCommand("SELECT id FROM sales.posted_shipments WHERE tenant_id = @tenant", connection);
        command.Parameters.AddWithValue("tenant", tenant);
        return (Guid)(await command.ExecuteScalarAsync(Ct))!;
    }

    private async Task ExecuteAsOwnerAsync(string sql, Guid tenant)
    {
        await using var owner = NpgsqlDataSource.Create(api.OwnerConnectionString);
        await using var connection = await owner.OpenConnectionAsync(Ct);
        await ExecuteAsync(connection, sql, tenant);
    }

    private async Task ExecuteAsApplicationAsync(string sql, Guid tenant)
    {
        await using var connection = await api.OpenConnectionForAsync(tenant, Ct);
        await ExecuteAsync(connection, sql, tenant);
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, string sql, Guid tenant)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("tenant", tenant);
        (await command.ExecuteNonQueryAsync(Ct)).ShouldBeGreaterThan(0);
    }
}
