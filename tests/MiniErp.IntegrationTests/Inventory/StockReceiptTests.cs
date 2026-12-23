using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Shouldly;

namespace MiniErp.IntegrationTests.Inventory;

/// <summary>
/// <c>/api/inventory/receipts</c> and <c>/api/inventory/balances</c>: posting a stock receipt writes
/// the posted receipt, one ledger entry per line and the balance, all or nothing (ADR-0004).
/// Every test uses fresh tenants, so they never see each other's stock.
/// </summary>
public class StockReceiptTests(ApiFactory api)
{
    private const string ReceiptsUrl = "/api/inventory/receipts";
    private const string BalancesUrl = "/api/inventory/balances";

    internal sealed record ReceiptLine(int LineNo, Guid ItemId, string Sku, string ItemName, decimal Quantity);

    internal sealed record Receipt(Guid Id, string No, Guid WarehouseId, string PostedBy, ReceiptLine[] Lines);

    internal sealed record Balance(Guid ItemId, Guid WarehouseId, decimal OnHand, decimal Reserved, decimal Available);

    internal sealed record BalancePage(Balance[] Balances, int Skip, int Take, int Total);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Warehouse_role_posts_a_receipt_and_the_stock_goes_up()
    {
        var tenant = Guid.NewGuid();
        var warehouseId = await CreateWarehouseAsync(tenant, "MAIN");
        var itemId = await CreateItemAsync(tenant, "BOLT-M8", "Bolt M8");
        using var warehouse = api.CreateClientFor(tenant, "Warehouse");

        var response = await warehouse.PostAsJsonAsync(ReceiptsUrl, NewReceipt(warehouseId, (itemId, 12.5m)), Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.Created);
        var receipt = await response.Content.ReadFromJsonAsync<Receipt>(Ct);
        receipt.ShouldNotBeNull();
        response.Headers.Location!.ToString().ShouldBe($"{ReceiptsUrl}/{receipt.Id}");
        receipt.No.ShouldBe("RCPT-00001");
        receipt.WarehouseId.ShouldBe(warehouseId);
        receipt.PostedBy.ShouldBe("test.user");
        receipt.Lines.ShouldBe([new ReceiptLine(1, itemId, "BOLT-M8", "Bolt M8", 12.5m)]);

        (await warehouse.GetFromJsonAsync<Receipt>($"{ReceiptsUrl}/{receipt.Id}", Ct)).ShouldBeEquivalentTo(receipt);

        var balance = await BalanceAsync(warehouse, warehouseId, itemId);
        balance.ShouldBe(new Balance(itemId, warehouseId, 12.5m, 0m, 12.5m));
    }

    [Fact]
    public async Task Receipts_add_up_per_item_and_warehouse()
    {
        var tenant = Guid.NewGuid();
        var main = await CreateWarehouseAsync(tenant, "MAIN");
        var north = await CreateWarehouseAsync(tenant, "NORTH");
        var bolt = await CreateItemAsync(tenant, "BOLT-M8");
        var nut = await CreateItemAsync(tenant, "NUT-M8");
        using var warehouse = api.CreateClientFor(tenant, "Warehouse");

        await PostAsync(warehouse, NewReceipt(main, (bolt, 10m), (nut, 3m)));
        await PostAsync(warehouse, NewReceipt(main, (bolt, 2.25m)));
        await PostAsync(warehouse, NewReceipt(north, (bolt, 1m)));

        (await BalanceAsync(warehouse, main, bolt)).OnHand.ShouldBe(12.25m);
        (await BalanceAsync(warehouse, main, nut)).OnHand.ShouldBe(3m);
        (await BalanceAsync(warehouse, north, bolt)).OnHand.ShouldBe(1m);
    }

    [Theory]
    [InlineData("Admin")]
    [InlineData("Sales")]
    [InlineData("Warehouse")]
    [InlineData("Finance")]
    public async Task Every_role_can_read_receipts_and_stock(string role)
    {
        var tenant = Guid.NewGuid();
        var (receipt, warehouseId, itemId) = await PostSampleReceiptAsync(tenant);
        using var client = api.CreateClientFor(tenant, role);

        (await client.GetAsync($"{ReceiptsUrl}/{receipt.Id}", Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await client.GetAsync($"{BalancesUrl}?warehouseId={warehouseId}&itemId={itemId}", Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Theory]
    [InlineData("Sales")]
    [InlineData("Finance")]
    public async Task Roles_without_stock_write_cannot_post_receipts(string role)
    {
        var tenant = Guid.NewGuid();
        var warehouseId = await CreateWarehouseAsync(tenant, "MAIN");
        var itemId = await CreateItemAsync(tenant, "BOLT-M8");
        using var client = api.CreateClientFor(tenant, role);

        var response = await client.PostAsJsonAsync(ReceiptsUrl, NewReceipt(warehouseId, (itemId, 1m)), Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task A_blocked_item_can_still_be_received()
    {
        var tenant = Guid.NewGuid();
        var warehouseId = await CreateWarehouseAsync(tenant, "MAIN");
        var itemId = await CreateItemAsync(tenant, "OLD-1");
        using var admin = api.CreateClientFor(tenant, "Admin");
        (await admin.PostAsync($"/api/catalog/items/{itemId}/block", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        var response = await admin.PostAsJsonAsync(ReceiptsUrl, NewReceipt(warehouseId, (itemId, 4m)), Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.Created);
    }

    public static TheoryData<string, string> InvalidReceipts => new()
    {
        { "warehouseId", "{ \"lines\": [ { \"itemId\": \"%ITEM%\", \"quantity\": 1 } ] }" },
        { "lines", "{ \"warehouseId\": \"%WAREHOUSE%\" }" },
        { "lines", "{ \"warehouseId\": \"%WAREHOUSE%\", \"lines\": [] }" },
        { "lines[0].itemId", "{ \"warehouseId\": \"%WAREHOUSE%\", \"lines\": [ { \"quantity\": 1 } ] }" },
        { "lines[0].quantity", "{ \"warehouseId\": \"%WAREHOUSE%\", \"lines\": [ { \"itemId\": \"%ITEM%\" } ] }" },
        { "lines[0].quantity", "{ \"warehouseId\": \"%WAREHOUSE%\", \"lines\": [ { \"itemId\": \"%ITEM%\", \"quantity\": 0 } ] }" },
        { "lines[0].quantity", "{ \"warehouseId\": \"%WAREHOUSE%\", \"lines\": [ { \"itemId\": \"%ITEM%\", \"quantity\": -2 } ] }" },
        { "lines[0].quantity", "{ \"warehouseId\": \"%WAREHOUSE%\", \"lines\": [ { \"itemId\": \"%ITEM%\", \"quantity\": 1.0005 } ] }" },
        { "lines[1].quantity", "{ \"warehouseId\": \"%WAREHOUSE%\", \"lines\": [ { \"itemId\": \"%ITEM%\", \"quantity\": 1 }, { \"itemId\": \"%ITEM%\", \"quantity\": 1000000000000000 } ] }" },
    };

    [Theory]
    [MemberData(nameof(InvalidReceipts))]
    public async Task Invalid_receipt_answers_400_naming_the_field_and_changes_nothing(string field, string bodyTemplate)
    {
        var tenant = Guid.NewGuid();
        var warehouseId = await CreateWarehouseAsync(tenant, "MAIN");
        var itemId = await CreateItemAsync(tenant, "BOLT-M8");
        using var admin = api.CreateClientFor(tenant, "Admin");
        var body = bodyTemplate.Replace("%WAREHOUSE%", warehouseId.ToString()).Replace("%ITEM%", itemId.ToString());

        var response = await admin.PostAsync(ReceiptsUrl, new StringContent(body, System.Text.Encoding.UTF8, "application/json"), Ct);

        await ShouldBeValidationErrorAsync(response, field);
        (await admin.GetFromJsonAsync<BalancePage>(BalancesUrl, Ct))!.Total.ShouldBe(0);
    }

    [Fact]
    public async Task Lines_of_one_item_that_add_up_to_more_than_the_maximum_answer_400()
    {
        var tenant = Guid.NewGuid();
        var warehouseId = await CreateWarehouseAsync(tenant, "MAIN");
        var itemId = await CreateItemAsync(tenant, "BOLT-M8");
        using var admin = api.CreateClientFor(tenant, "Admin");

        var response = await admin.PostAsJsonAsync(
            ReceiptsUrl, NewReceipt(warehouseId, (itemId, 999_999_999_999_999m), (itemId, 999_999_999_999_999m)), Ct);

        await ShouldBeValidationErrorAsync(response, "lines");
        (await admin.GetFromJsonAsync<BalancePage>(BalancesUrl, Ct))!.Total.ShouldBe(0);
    }

    [Fact]
    public async Task A_receipt_that_would_push_the_balance_past_the_maximum_answers_409_and_changes_nothing()
    {
        var tenant = Guid.NewGuid();
        var warehouseId = await CreateWarehouseAsync(tenant, "MAIN");
        var itemId = await CreateItemAsync(tenant, "BOLT-M8");
        using var admin = api.CreateClientFor(tenant, "Admin");
        await PostAsync(admin, NewReceipt(warehouseId, (itemId, 600_000_000_000_000m)));

        var response = await admin.PostAsJsonAsync(ReceiptsUrl, NewReceipt(warehouseId, (itemId, 600_000_000_000_000m)), Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        problem.GetProperty("code").GetString().ShouldBe("inventory.quantity_out_of_range");
        (await BalanceAsync(admin, warehouseId, itemId)).OnHand.ShouldBe(600_000_000_000_000m);
        await ShouldReconcileAsync(tenant);
    }

    [Fact]
    public async Task A_long_user_name_is_stored_as_posted_by()
    {
        var tenant = Guid.NewGuid();
        var warehouseId = await CreateWarehouseAsync(tenant, "MAIN");
        var itemId = await CreateItemAsync(tenant, "BOLT-M8");
        var userName = new string('u', 255); // Keycloak allows user names up to 255 characters
        using var client = api.CreateClientWithToken(TestTokens.Create(tenant.ToString(), ["Warehouse"], userName: userName));

        var receipt = await PostAsync(client, NewReceipt(warehouseId, (itemId, 1m)));

        receipt.PostedBy.ShouldBe(userName);
    }

    [Fact]
    public async Task Unknown_warehouse_or_item_answers_400_naming_the_field()
    {
        var tenant = Guid.NewGuid();
        var warehouseId = await CreateWarehouseAsync(tenant, "MAIN");
        var itemId = await CreateItemAsync(tenant, "BOLT-M8");
        using var admin = api.CreateClientFor(tenant, "Admin");

        await ShouldBeValidationErrorAsync(
            await admin.PostAsJsonAsync(ReceiptsUrl, NewReceipt(Guid.NewGuid(), (itemId, 1m)), Ct), "warehouseId");
        await ShouldBeValidationErrorAsync(
            await admin.PostAsJsonAsync(ReceiptsUrl, NewReceipt(warehouseId, (itemId, 1m), (Guid.NewGuid(), 1m)), Ct), "lines[1].itemId");
    }

    [Fact]
    public async Task BR13_another_tenants_warehouse_or_item_answers_400_like_an_unknown_one()
    {
        var other = Guid.NewGuid();
        var foreignWarehouse = await CreateWarehouseAsync(other, "MAIN");
        var foreignItem = await CreateItemAsync(other, "BOLT-M8");

        var tenant = Guid.NewGuid();
        var warehouseId = await CreateWarehouseAsync(tenant, "MAIN");
        var itemId = await CreateItemAsync(tenant, "BOLT-M8");
        using var admin = api.CreateClientFor(tenant, "Admin");

        await ShouldBeValidationErrorAsync(
            await admin.PostAsJsonAsync(ReceiptsUrl, NewReceipt(foreignWarehouse, (itemId, 1m)), Ct), "warehouseId");
        await ShouldBeValidationErrorAsync(
            await admin.PostAsJsonAsync(ReceiptsUrl, NewReceipt(warehouseId, (foreignItem, 1m)), Ct), "lines[0].itemId");

        using var owner = api.CreateClientFor(other, "Admin");
        (await owner.GetFromJsonAsync<BalancePage>(BalancesUrl, Ct))!.Total.ShouldBe(0);
    }

    [Fact]
    public async Task BR13_another_tenants_receipt_and_stock_are_not_visible()
    {
        var owner = Guid.NewGuid();
        var (receipt, warehouseId, itemId) = await PostSampleReceiptAsync(owner);
        using var intruder = api.CreateClientFor(Guid.NewGuid(), "Admin");

        (await intruder.GetAsync($"{ReceiptsUrl}/{receipt.Id}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        var balances = await intruder.GetFromJsonAsync<BalancePage>($"{BalancesUrl}?warehouseId={warehouseId}&itemId={itemId}", Ct);
        balances!.Balances.ShouldBeEmpty();
        balances.Total.ShouldBe(0);
    }

    [Fact]
    public async Task Posted_receipts_cannot_be_changed_or_deleted()
    {
        var tenant = Guid.NewGuid();
        var (receipt, _, _) = await PostSampleReceiptAsync(tenant);
        using var admin = api.CreateClientFor(tenant, "Admin");

        (await admin.PutAsJsonAsync($"{ReceiptsUrl}/{receipt.Id}", new { }, Ct)).StatusCode.ShouldBe(HttpStatusCode.MethodNotAllowed);
        (await admin.DeleteAsync($"{ReceiptsUrl}/{receipt.Id}", Ct)).StatusCode.ShouldBe(HttpStatusCode.MethodNotAllowed);
    }

    [Fact]
    public async Task Parallel_receipts_for_the_same_item_add_up_exactly()
    {
        const int receipts = 20;
        var tenant = Guid.NewGuid();
        var warehouseId = await CreateWarehouseAsync(tenant, "MAIN");
        var itemId = await CreateItemAsync(tenant, "BOLT-M8");

        // Each request has its own client and server-side scope, like 20 users posting at once.
        // They race for the same balance row, which does not exist before the first one commits.
        var statuses = await Task.WhenAll(Enumerable.Range(0, receipts).Select(async _ =>
        {
            using var client = api.CreateClientFor(tenant, "Warehouse");
            var response = await client.PostAsJsonAsync(ReceiptsUrl, NewReceipt(warehouseId, (itemId, 1m)), Ct);
            return response.StatusCode;
        }));

        statuses.ShouldAllBe(status => status == HttpStatusCode.Created);
        using var reader = api.CreateClientFor(tenant, "Warehouse");
        (await BalanceAsync(reader, warehouseId, itemId)).OnHand.ShouldBe(receipts);
        await ShouldReconcileAsync(tenant);
    }

    [Fact]
    public async Task Ledger_and_balances_reconcile()
    {
        var tenant = Guid.NewGuid();
        var main = await CreateWarehouseAsync(tenant, "MAIN");
        var north = await CreateWarehouseAsync(tenant, "NORTH");
        var bolt = await CreateItemAsync(tenant, "BOLT-M8");
        var nut = await CreateItemAsync(tenant, "NUT-M8");
        using var warehouse = api.CreateClientFor(tenant, "Warehouse");

        await PostAsync(warehouse, NewReceipt(main, (bolt, 10.125m), (nut, 3m), (bolt, 0.875m)));
        await PostAsync(warehouse, NewReceipt(north, (nut, 7m)));
        await PostAsync(warehouse, NewReceipt(main, (nut, 0.5m)));

        await ShouldReconcileAsync(tenant);
    }

    /// <summary>
    /// The balance projection equals the sum of the ledger for every item and warehouse (ADR-0004),
    /// in both directions: no balance without entries and no entries without a balance (full join).
    /// The test reads both tables with SQL, because the module's types are internal; raw SQL bypasses
    /// the tenant filter, so the statement filters by tenant itself.
    /// </summary>
    private async Task ShouldReconcileAsync(Guid tenant)
    {
        const string sql = """
            WITH ledger AS (
                SELECT item_id, warehouse_id, SUM(quantity) AS total
                FROM inventory.inventory_ledger_entries
                WHERE tenant_id = @tenant
                GROUP BY item_id, warehouse_id),
            balances AS (
                SELECT item_id, warehouse_id, on_hand
                FROM inventory.inventory_balances
                WHERE tenant_id = @tenant)
            SELECT COALESCE(l.item_id, b.item_id), COALESCE(l.warehouse_id, b.warehouse_id),
                   b.on_hand, l.total
            FROM ledger l
            FULL OUTER JOIN balances b ON b.item_id = l.item_id AND b.warehouse_id = l.warehouse_id
            """;

        var dataSource = api.Services.GetRequiredService<NpgsqlDataSource>();
        await using var command = dataSource.CreateCommand(sql);
        command.Parameters.AddWithValue("tenant", tenant);
        await using var reader = await command.ExecuteReaderAsync(Ct);

        var rows = 0;
        while (await reader.ReadAsync(Ct))
        {
            rows++;
            var where = $"item {reader.GetGuid(0)} in warehouse {reader.GetGuid(1)}";

            // NULL marks the missing side: a balance without entries, or entries without a balance.
            reader.IsDBNull(2).ShouldBeFalse($"ledger entries without a balance for {where}");
            reader.IsDBNull(3).ShouldBeFalse($"a balance without ledger entries for {where}");
            reader.GetDecimal(2).ShouldBe(reader.GetDecimal(3), $"balance against ledger for {where}");
        }

        rows.ShouldBeGreaterThan(0);
    }

    private async Task<(Receipt Receipt, Guid WarehouseId, Guid ItemId)> PostSampleReceiptAsync(Guid tenant)
    {
        var warehouseId = await CreateWarehouseAsync(tenant, "MAIN");
        var itemId = await CreateItemAsync(tenant, "BOLT-M8");
        using var admin = api.CreateClientFor(tenant, "Admin");
        var receipt = await PostAsync(admin, NewReceipt(warehouseId, (itemId, 5m)));
        return (receipt, warehouseId, itemId);
    }

    private static async Task ShouldBeValidationErrorAsync(HttpResponseMessage response, string field)
    {
        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        problem.GetProperty("errors").TryGetProperty(field, out _).ShouldBeTrue($"expected an error for '{field}'");
    }

    private static object NewReceipt(Guid warehouseId, params (Guid ItemId, decimal Quantity)[] lines) =>
        new { warehouseId, lines = lines.Select(line => new { itemId = line.ItemId, quantity = line.Quantity }).ToArray() };

    private static async Task<Receipt> PostAsync(HttpClient client, object receipt)
    {
        var response = await client.PostAsJsonAsync(ReceiptsUrl, receipt, Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.Created);
        return (await response.Content.ReadFromJsonAsync<Receipt>(Ct))!;
    }

    private static async Task<Balance> BalanceAsync(HttpClient client, Guid warehouseId, Guid itemId)
    {
        var page = await client.GetFromJsonAsync<BalancePage>($"{BalancesUrl}?warehouseId={warehouseId}&itemId={itemId}", Ct);
        return page!.Balances.ShouldHaveSingleItem();
    }

    private async Task<Guid> CreateWarehouseAsync(Guid tenant, string code)
    {
        using var admin = api.CreateClientFor(tenant, "Admin");
        var response = await admin.PostAsJsonAsync("/api/inventory/warehouses", new { code, name = code }, Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.Created);
        return (await response.Content.ReadFromJsonAsync<IdOnly>(Ct))!.Id;
    }

    private async Task<Guid> CreateItemAsync(Guid tenant, string sku, string name = "Item")
    {
        using var admin = api.CreateClientFor(tenant, "Admin");
        var response = await admin.PostAsJsonAsync("/api/catalog/items", new { sku, name, unitPrice = 1m, vatRate = "Standard" }, Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.Created);
        return (await response.Content.ReadFromJsonAsync<IdOnly>(Ct))!.Id;
    }

    private sealed record IdOnly(Guid Id);
}
