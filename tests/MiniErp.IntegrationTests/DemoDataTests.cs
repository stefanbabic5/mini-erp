using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using MiniErp.DemoData;
using MiniErp.IntegrationTests.Inventory;
using MiniErp.IntegrationTests.Invoicing;
using MiniErp.IntegrationTests.Sales;
using Npgsql;
using Shouldly;

namespace MiniErp.IntegrationTests;

/// <summary>
/// The program that fills the demo companies (specification §8, phase 4), against the real API. Every test fills
/// tenants of its own in place of Alfa and Beta, with one user per role as in the Keycloak realm.
/// </summary>
[Collection(EInvoiceTests.OneAtATime)]
public class DemoDataTests(ApiFactory api)
{
    private const string OrdersUrl = "/api/sales/orders";
    private const string ItemsUrl = "/api/catalog/items?take=100";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Alfa_gets_master_data_stock_and_orders_in_every_state_of_the_normal_flow()
    {
        var tenant = Guid.NewGuid();

        await WriteAsync(DemoCompany.Alfa, tenant);

        using var admin = api.CreateClientFor(tenant, "Admin");
        (await admin.GetAsync("/api/platform/company", Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await admin.GetAsync("/api/invoicing/e-invoicing-key", Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await ReadAsync(admin, "/api/platform/company/bank-accounts", "bankAccounts")).ShouldContain(account => account.GetProperty("isMain").GetBoolean());
        (await ReadAsync(admin, "/api/sales/customers", "customers")).Length.ShouldBe(5);
        (await ReadAsync(admin, "/api/inventory/warehouses", "warehouses")).ShouldHaveSingleItem();

        var items = await ReadAsync(admin, ItemsUrl, "items");
        items.Length.ShouldBe(10);
        items.Select(item => Text(item, "vatRate")).Distinct().ShouldBe(["Standard", "Reduced", "Exempt"], ignoreOrder: true);
        (await ReadAsync(admin, "/api/inventory/balances?take=100", "balances"))
            .ShouldAllBe(balance => balance.GetProperty("available").GetDecimal() > 0);

        (await ReadAsync(admin, OrdersUrl, "orders")).Select(order => Text(order, "status"))
            .ShouldBe(["Draft", "Released", "PartiallyShipped", "Shipped", "Invoiced"], ignoreOrder: true);
        (await ReadAsync(admin, "/api/invoicing/e-invoices", "eInvoices")).ShouldHaveSingleItem();
        await new StockTestData(api).ShouldReconcileAsync(tenant);
        await new SalesOrderTestData(api).ReservationsShouldReconcileAsync(tenant);
    }

    [Fact]
    public async Task A_second_run_changes_nothing()
    {
        var tenant = Guid.NewGuid();
        await WriteAsync(DemoCompany.Alfa, tenant);
        var before = await SnapshotAsync(tenant);

        await WriteAsync(DemoCompany.Alfa, tenant);

        (await SnapshotAsync(tenant)).ShouldBe(before);
    }

    [Fact]
    public async Task What_a_user_changed_or_entered_stays_and_only_what_is_missing_is_added()
    {
        var tenant = Guid.NewGuid();
        var stock = new StockTestData(api);
        var ownItem = await stock.CreateItemAsync(tenant, DemoCompany.Alfa.Items[0].Sku, "Entered by hand");

        await WriteAsync(DemoCompany.Alfa, tenant);

        using var admin = api.CreateClientFor(tenant, "Admin");
        var items = await ReadAsync(admin, ItemsUrl, "items");
        items.Length.ShouldBe(10);
        Text(items.Single(item => item.GetProperty("id").GetGuid() == ownItem), "name").ShouldBe("Entered by hand");
    }

    [Fact]
    public async Task A_company_that_already_has_an_order_gets_no_example_orders()
    {
        var orders = new SalesOrderTestData(api);
        var company = await orders.CreateCompanyAsync();
        var (orderId, _) = await orders.CreateOrderAsync(company);

        await WriteAsync(DemoCompany.Alfa, company.Tenant);

        using var admin = api.CreateClientFor(company.Tenant, "Admin");
        (await ReadAsync(admin, OrdersUrl, "orders")).ShouldHaveSingleItem().GetProperty("id").GetGuid().ShouldBe(orderId);
        (await ReadAsync(admin, ItemsUrl, "items")).Length.ShouldBe(10);
    }

    [Fact]
    public async Task Stock_in_another_warehouse_does_not_replace_the_stock_the_example_orders_need()
    {
        var tenant = Guid.NewGuid();
        var stock = new StockTestData(api);
        var drill = await stock.CreateItemAsync(tenant, "DRILL-18V");
        await stock.ReceiveAsync(tenant, await stock.CreateWarehouseAsync(tenant, "WEST"), (drill, 5m));

        await WriteAsync(DemoCompany.Alfa, tenant);

        using var admin = api.CreateClientFor(tenant, "Admin");
        (await ReadAsync(admin, OrdersUrl, "orders")).Length.ShouldBe(5);
        (await ReadAsync(admin, $"/api/inventory/balances?itemId={drill}", "balances")).Length.ShouldBe(2);
    }

    [Fact]
    public async Task Too_little_stock_for_the_example_orders_leaves_them_out_and_says_so()
    {
        var tenant = Guid.NewGuid();
        var stock = new StockTestData(api);
        var drill = await stock.CreateItemAsync(tenant, "DRILL-18V");
        await stock.ReceiveAsync(tenant, await stock.CreateWarehouseAsync(tenant, "MAIN"), (drill, 1m));

        var output = await WriteAsync(DemoCompany.Alfa, tenant);

        await ShouldHaveMasterDataWithoutOrdersAsync(tenant);
        output.ShouldContain("no example orders");
        output.ShouldContain("DRILL-18V");
    }

    [Theory]
    [InlineData("item")]
    [InlineData("customer")]
    [InlineData("warehouse")]
    public async Task Something_blocked_leaves_the_example_orders_out_and_says_so(string blocked)
    {
        var tenant = Guid.NewGuid();
        var stock = new StockTestData(api);
        using var admin = api.CreateClientFor(tenant, "Admin");
        var customer = DemoCompany.Alfa.Customers[0];
        var (path, id, name) = blocked switch
        {
            "item" => ("/api/catalog/items", await stock.CreateItemAsync(tenant, "BOOK-WOOD"), "BOOK-WOOD"),
            "customer" => ("/api/sales/customers", await CreateAsync(customer), customer.TaxId),
            _ => ("/api/inventory/warehouses", await stock.CreateWarehouseAsync(tenant, "MAIN"), "MAIN"),
        };
        (await admin.PostAsync($"{path}/{id}/block", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        var output = await WriteAsync(DemoCompany.Alfa, tenant);

        await ShouldHaveMasterDataWithoutOrdersAsync(tenant);
        output.ShouldContain($"{name} is blocked");

        async Task<Guid> CreateAsync(DemoCustomer body)
        {
            var created = await admin.PostAsJsonAsync("/api/sales/customers",
                new { body.Name, body.TaxId, body.RegistrationNo, body.Address, body.PostalCode, body.City }, Ct);
            created.StatusCode.ShouldBe(HttpStatusCode.Created);
            return (await created.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetGuid();
        }
    }

    // Records like these are only in databases from before the address had parts, items had units and reasons had a category (BR-22, BR-23, BR-25).
    [Theory]
    [InlineData("UPDATE platform.company_information SET postal_code = '', city = ''", "the company")]
    [InlineData("UPDATE sales.customers SET postal_code = '', city = '' WHERE tax_id = '999000025'", "999000025")]
    [InlineData("UPDATE catalog.items SET unit_of_measure_id = NULL WHERE sku = 'BOOK-WOOD'", "BOOK-WOOD")]
    [InlineData("UPDATE catalog.items SET vat_exemption_reason_id = NULL WHERE sku = 'COURSE-SAFE'", "COURSE-SAFE")]
    [InlineData("UPDATE catalog.vat_exemption_reasons SET category = NULL WHERE code = 'PDV-RS-DEMO'", "the VAT exemption reason of COURSE-SAFE")]
    public async Task Something_incomplete_leaves_the_example_orders_out_and_says_so(string makeIncomplete, string name)
    {
        // The first run writes only master data, because the warehouse is blocked.
        var tenant = Guid.NewGuid();
        var stock = new StockTestData(api);
        var main = await stock.CreateWarehouseAsync(tenant, "MAIN");
        await stock.SetWarehouseBlockedAsync(tenant, main, blocked: true);
        await WriteAsync(DemoCompany.Alfa, tenant);
        await stock.SetWarehouseBlockedAsync(tenant, main, blocked: false);
        await using (var connection = await api.OpenConnectionForAsync(tenant, Ct))
        await using (var command = new NpgsqlCommand(makeIncomplete, connection))
        {
            (await command.ExecuteNonQueryAsync(Ct)).ShouldBe(1);
        }

        var output = await WriteAsync(DemoCompany.Alfa, tenant);

        await ShouldHaveMasterDataWithoutOrdersAsync(tenant);
        output.ShouldContain($"{name} is incomplete");
    }

    [Fact]
    public async Task A_refusal_that_was_not_foreseen_is_reported_and_the_next_company_still_gets_its_data()
    {
        // Two reasons of one category cannot stand on one invoice (BR-26), and the first example order has both items.
        var (alfa, beta) = (Guid.NewGuid(), Guid.NewGuid());
        using var admin = api.CreateClientFor(alfa, "Admin");
        var unitOfMeasureId = await Catalog.UnitOfMeasureTests.PieceAsync(admin);
        foreach (var (sku, code) in new[] { ("DRILL-18V", "PDV-RS-1"), ("BOOK-WOOD", "PDV-RS-2") })
        {
            var reason = await admin.PostAsJsonAsync("/api/catalog/vat-exemption-reasons", new { code, category = "E", textSr = code, textEn = code }, Ct);
            var vatExemptionReasonId = (await reason.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetGuid();
            (await admin.PostAsJsonAsync("/api/catalog/items", new { sku, name = sku, unitPrice = 1m, vatRate = "Exempt", vatExemptionReasonId, unitOfMeasureId }, Ct))
                .StatusCode.ShouldBe(HttpStatusCode.Created);
        }

        var errors = new StringWriter();
        var exitCode = await DemoData.Program.WriteCompaniesAsync(
            company => WriteAsync(company, company == DemoCompany.Alfa ? alfa : beta), errors);

        exitCode.ShouldBe(1);
        errors.ToString().ShouldContain("Alfa Alati d.o.o.");
        errors.ToString().ShouldContain("invoicing.several_vat_exemption_reasons");
        using var betaAdmin = api.CreateClientFor(beta, "Admin");
        (await ReadAsync(betaAdmin, OrdersUrl, "orders")).ShouldHaveSingleItem();
    }

    [Fact]
    public async Task After_an_interrupted_run_the_output_says_that_examples_may_be_missing()
    {
        var orders = new SalesOrderTestData(api);
        var company = await orders.CreateCompanyAsync();
        await orders.CreateOrderAsync(company);

        var output = await WriteAsync(DemoCompany.Alfa, company.Tenant);

        output.ShouldContain("no example orders");
        output.ShouldContain("interrupted");
    }

    [Fact]
    public async Task A_program_that_accepts_connections_but_does_not_answer_is_not_ready()
    {
        using var silent = new TcpListener(IPAddress.Loopback, 0);
        silent.Start();
        using var http = new HttpClient { Timeout = TimeSpan.FromMilliseconds(200) };

        var error = await Should.ThrowAsync<DemoDataException>(() => DemoData.Program.WaitForAsync(
            http, new Uri($"http://{silent.LocalEndpoint}/"), "the silent program", TimeSpan.FromMilliseconds(300)));

        error.Message.ShouldContain("the silent program");
    }

    [Fact]
    public async Task BR13_both_companies_have_the_same_sku_and_order_number_with_their_own_content()
    {
        var (alfa, beta) = (Guid.NewGuid(), Guid.NewGuid());
        await WriteAsync(DemoCompany.Alfa, alfa);
        await WriteAsync(DemoCompany.Beta, beta);

        using var alfaSales = api.CreateClientFor(alfa, "Sales");
        using var betaSales = api.CreateClientFor(beta, "Sales");
        var alfaItems = (await ReadAsync(alfaSales, ItemsUrl, "items")).ToDictionary(item => Text(item, "sku"));
        var betaItems = (await ReadAsync(betaSales, ItemsUrl, "items")).ToDictionary(item => Text(item, "sku"));
        var shared = alfaItems.Keys.Intersect(betaItems.Keys).ShouldHaveSingleItem();
        Text(alfaItems[shared], "name").ShouldNotBe(Text(betaItems[shared], "name"));

        var alfaFirst = (await ReadAsync(alfaSales, OrdersUrl, "orders")).Single(order => Text(order, "no") == "SO-00001");
        var betaOnly = (await ReadAsync(betaSales, OrdersUrl, "orders")).ShouldHaveSingleItem();
        Text(betaOnly, "no").ShouldBe("SO-00001");
        Text(betaOnly, "status").ShouldBe("Draft");
        Text(betaOnly, "customerName").ShouldNotBe(Text(alfaFirst, "customerName"));

        (await betaSales.GetAsync($"{OrdersUrl}/{Text(alfaFirst, "id")}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task The_draft_order_can_be_taken_to_an_invoice()
    {
        var tenant = Guid.NewGuid();
        await WriteAsync(DemoCompany.Alfa, tenant);
        using var admin = api.CreateClientFor(tenant, "Admin");
        var draft = (await ReadAsync(admin, OrdersUrl, "orders")).Single(order => Text(order, "status") == "Draft");
        var company = new SalesOrderTestData.Company(tenant, Guid.Empty, Guid.Empty);
        var orders = new SalesOrderTestData(api);

        var order = await orders.ReadOrderAsync(company, draft.GetProperty("id").GetGuid());
        (await SalesOrderTestData.ActAsync(admin, order, "release")).StatusCode.ShouldBe(HttpStatusCode.OK);
        order = await orders.ReadOrderAsync(company, order.Id);
        (await SalesOrderTestData.ShipAsync(admin, order, [.. order.Lines.Select(line => (line.Id, line.Quantity))])).StatusCode.ShouldBe(HttpStatusCode.Created);
        order = await orders.ReadOrderAsync(company, order.Id);
        var invoice = await SalesOrderTestData.SendAsync(admin, HttpMethod.Post, $"{OrdersUrl}/{order.Id}/invoices", order.ETag,
            new { lines = order.Lines.Select(line => new { salesOrderLineId = line.Id, quantity = line.Quantity }) });

        invoice.StatusCode.ShouldBe(HttpStatusCode.Created);
    }

    [Fact]
    public async Task A_refused_request_stops_the_program_and_says_which_one_and_why()
    {
        // The role that writes customers is missing, so the API answers 403.
        var tenant = Guid.NewGuid();
        var writer = new DemoDataWriter(user => api.CreateClientFor(tenant, user.EndsWith("sales", StringComparison.Ordinal) ? "Warehouse" : "Admin"), TextWriter.Null);

        var error = await Should.ThrowAsync<DemoDataException>(() => writer.WriteAsync(DemoCompany.Alfa, Ct));

        error.Message.ShouldContain("/api/sales/customers");
        error.Message.ShouldContain("403");
    }

    /// <summary>Returns what the program printed.</summary>
    private async Task<string> WriteAsync(DemoCompany company, Guid tenant)
    {
        var output = new StringWriter();
        await new DemoDataWriter(user => api.CreateClientFor(tenant, RoleOf(user)), output).WriteAsync(company, Ct);
        return output.ToString();
    }

    private async Task ShouldHaveMasterDataWithoutOrdersAsync(Guid tenant)
    {
        using var admin = api.CreateClientFor(tenant, "Admin");
        (await ReadAsync(admin, ItemsUrl, "items")).Length.ShouldBe(10);
        (await ReadAsync(admin, "/api/sales/customers", "customers")).Length.ShouldBe(5);
        (await ReadAsync(admin, OrdersUrl, "orders")).ShouldBeEmpty();
    }

    /// <summary>As in deploy/keycloak/realm-mini-erp.json: <c>alfa.sales</c> has the role Sales.</summary>
    private static string RoleOf(string user) => user.Split('.')[1] switch
    {
        "admin" => "Admin",
        "sales" => "Sales",
        "warehouse" => "Warehouse",
        "finance" => "Finance",
        _ => throw new ArgumentException($"The realm has no user {user}."),
    };

    /// <summary>The lists as text, and the audit trail, which has an entry for every change of master data and orders.</summary>
    private async Task<string> SnapshotAsync(Guid tenant)
    {
        using var admin = api.CreateClientFor(tenant, "Admin");
        var parts = new List<string>();
        foreach (var url in new[]
        {
            ItemsUrl, "/api/sales/customers", "/api/inventory/balances?take=100", OrdersUrl,
            "/api/invoicing/e-invoices", "/api/platform/audit/entries",
        })
        {
            var response = await admin.GetAsync(url, Ct);
            response.StatusCode.ShouldBe(HttpStatusCode.OK, url);
            parts.Add(await response.Content.ReadAsStringAsync(Ct));
        }

        return string.Join('\n', parts);
    }

    private static async Task<JsonElement[]> ReadAsync(HttpClient client, string url, string list) =>
        [.. (await client.GetFromJsonAsync<JsonElement>(url, Ct)).GetProperty(list).EnumerateArray()];

    private static string Text(JsonElement element, string property) => element.GetProperty(property).GetString()!;
}
