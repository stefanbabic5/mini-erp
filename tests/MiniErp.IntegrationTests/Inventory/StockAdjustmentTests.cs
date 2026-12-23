using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Shouldly;

namespace MiniErp.IntegrationTests.Inventory;

/// <summary>
/// <c>/api/inventory/adjustments</c>: a posted stock adjustment (D2-15) moves stock up or down per line
/// (D2-23), always with a reason (D2-24), and writes the posted adjustment, one ledger entry per line
/// and the balances in one transaction (ADR-0004). Every test uses fresh tenants.
/// </summary>
public class StockAdjustmentTests(ApiFactory api)
{
    private const string AdjustmentsUrl = "/api/inventory/adjustments";
    private const string BalancesUrl = StockTestData.BalancesUrl;

    private readonly StockTestData _stock = new(api);

    internal sealed record AdjustmentLine(int LineNo, Guid ItemId, string Sku, string ItemName, string EntryType, decimal Quantity);

    internal sealed record Adjustment(Guid Id, string No, Guid WarehouseId, string Reason, string PostedBy, AdjustmentLine[] Lines);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Warehouse_role_posts_an_adjustment_and_the_stock_moves_both_ways()
    {
        var tenant = Guid.NewGuid();
        var warehouseId = await _stock.CreateWarehouseAsync(tenant, "MAIN");
        var bolt = await _stock.CreateItemAsync(tenant, "BOLT-M8", "Bolt M8");
        var nut = await _stock.CreateItemAsync(tenant, "NUT-M8", "Nut M8");
        await _stock.ReceiveAsync(tenant, warehouseId, (bolt, 10m), (nut, 3m));
        using var warehouse = api.CreateClientFor(tenant, "Warehouse");

        var response = await warehouse.PostAsJsonAsync(
            AdjustmentsUrl,
            NewAdjustment(warehouseId, "Stock count", (bolt, "NegativeAdjustment", 2.5m), (nut, "PositiveAdjustment", 4m)),
            Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.Created);
        var adjustment = await response.Content.ReadFromJsonAsync<Adjustment>(Ct);
        adjustment.ShouldNotBeNull();
        response.Headers.Location!.ToString().ShouldBe($"{AdjustmentsUrl}/{adjustment.Id}");
        adjustment.No.ShouldBe("ADJ-00001");
        adjustment.WarehouseId.ShouldBe(warehouseId);
        adjustment.Reason.ShouldBe("Stock count");
        adjustment.PostedBy.ShouldBe("test.user");
        adjustment.Lines.ShouldBe([
            new AdjustmentLine(1, bolt, "BOLT-M8", "Bolt M8", "NegativeAdjustment", 2.5m),
            new AdjustmentLine(2, nut, "NUT-M8", "Nut M8", "PositiveAdjustment", 4m),
        ]);

        (await warehouse.GetFromJsonAsync<Adjustment>($"{AdjustmentsUrl}/{adjustment.Id}", Ct)).ShouldBeEquivalentTo(adjustment);
        (await StockTestData.BalanceAsync(warehouse, warehouseId, bolt)).OnHand.ShouldBe(7.5m);
        (await StockTestData.BalanceAsync(warehouse, warehouseId, nut)).OnHand.ShouldBe(7m);
        await _stock.ShouldReconcileAsync(tenant);
    }

    [Fact]
    public async Task A_positive_adjustment_creates_stock_where_there_was_none()
    {
        var tenant = Guid.NewGuid();
        var warehouseId = await _stock.CreateWarehouseAsync(tenant, "MAIN");
        var bolt = await _stock.CreateItemAsync(tenant, "BOLT-M8");
        using var warehouse = api.CreateClientFor(tenant, "Warehouse");

        await PostAsync(warehouse, NewAdjustment(warehouseId, "Found during count", (bolt, "PositiveAdjustment", 6m)));

        (await StockTestData.BalanceAsync(warehouse, warehouseId, bolt)).OnHand.ShouldBe(6m);
        await _stock.ShouldReconcileAsync(tenant);
    }

    [Fact]
    public async Task BR17_a_blocked_warehouse_still_takes_adjustments_both_ways()
    {
        var tenant = Guid.NewGuid();
        var warehouseId = await _stock.CreateWarehouseAsync(tenant, "CLOSING");
        var bolt = await _stock.CreateItemAsync(tenant, "BOLT-M8");
        var nut = await _stock.CreateItemAsync(tenant, "NUT-M8");
        await _stock.ReceiveAsync(tenant, warehouseId, (bolt, 5m));
        await _stock.SetWarehouseBlockedAsync(tenant, warehouseId, blocked: true);
        using var warehouse = api.CreateClientFor(tenant, "Warehouse");

        // A closing warehouse is emptied and its count corrected: blocking stops new business only.
        await PostAsync(warehouse, NewAdjustment(
            warehouseId, "Closing count", (bolt, "NegativeAdjustment", 5m), (nut, "PositiveAdjustment", 1m)));

        (await StockTestData.BalanceAsync(warehouse, warehouseId, bolt)).OnHand.ShouldBe(0m);
        (await StockTestData.BalanceAsync(warehouse, warehouseId, nut)).OnHand.ShouldBe(1m);
        await _stock.ShouldReconcileAsync(tenant);
    }

    [Theory]
    [InlineData("Admin")]
    [InlineData("Sales")]
    [InlineData("Warehouse")]
    [InlineData("Finance")]
    public async Task Every_role_can_read_adjustments(string role)
    {
        var tenant = Guid.NewGuid();
        var adjustment = await PostSampleAdjustmentAsync(tenant);
        using var client = api.CreateClientFor(tenant, role);

        (await client.GetAsync($"{AdjustmentsUrl}/{adjustment.Id}", Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Theory]
    [InlineData("Sales")]
    [InlineData("Finance")]
    public async Task Roles_without_stock_write_cannot_post_adjustments(string role)
    {
        var tenant = Guid.NewGuid();
        var warehouseId = await _stock.CreateWarehouseAsync(tenant, "MAIN");
        var bolt = await _stock.CreateItemAsync(tenant, "BOLT-M8");
        using var client = api.CreateClientFor(tenant, role);

        var response = await client.PostAsJsonAsync(
            AdjustmentsUrl, NewAdjustment(warehouseId, "Count", (bolt, "PositiveAdjustment", 1m)), Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task A_blocked_item_can_still_be_adjusted()
    {
        var tenant = Guid.NewGuid();
        var warehouseId = await _stock.CreateWarehouseAsync(tenant, "MAIN");
        var item = await _stock.CreateItemAsync(tenant, "OLD-1");
        await _stock.ReceiveAsync(tenant, warehouseId, (item, 4m));
        using var admin = api.CreateClientFor(tenant, "Admin");
        (await admin.PostAsync($"/api/catalog/items/{item}/block", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        var response = await admin.PostAsJsonAsync(
            AdjustmentsUrl, NewAdjustment(warehouseId, "Scrapped", (item, "NegativeAdjustment", 4m)), Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.Created);
    }

    public static TheoryData<string, string> InvalidAdjustments => new()
    {
        { "warehouseId", "{ \"reason\": \"Count\", \"lines\": [ { \"itemId\": \"%ITEM%\", \"entryType\": \"PositiveAdjustment\", \"quantity\": 1 } ] }" },
        { "reason", "{ \"warehouseId\": \"%WAREHOUSE%\", \"lines\": [ { \"itemId\": \"%ITEM%\", \"entryType\": \"PositiveAdjustment\", \"quantity\": 1 } ] }" },
        { "reason", "{ \"warehouseId\": \"%WAREHOUSE%\", \"reason\": \"   \", \"lines\": [ { \"itemId\": \"%ITEM%\", \"entryType\": \"PositiveAdjustment\", \"quantity\": 1 } ] }" },
        { "reason", "{ \"warehouseId\": \"%WAREHOUSE%\", \"reason\": \"" + new string('r', 201) + "\", \"lines\": [ { \"itemId\": \"%ITEM%\", \"entryType\": \"PositiveAdjustment\", \"quantity\": 1 } ] }" },
        { "lines", "{ \"warehouseId\": \"%WAREHOUSE%\", \"reason\": \"Count\" }" },
        { "lines", "{ \"warehouseId\": \"%WAREHOUSE%\", \"reason\": \"Count\", \"lines\": [] }" },
        { "lines[0].itemId", "{ \"warehouseId\": \"%WAREHOUSE%\", \"reason\": \"Count\", \"lines\": [ { \"entryType\": \"PositiveAdjustment\", \"quantity\": 1 } ] }" },
        { "lines[0].entryType", "{ \"warehouseId\": \"%WAREHOUSE%\", \"reason\": \"Count\", \"lines\": [ { \"itemId\": \"%ITEM%\", \"quantity\": 1 } ] }" },
        { "lines[0].quantity", "{ \"warehouseId\": \"%WAREHOUSE%\", \"reason\": \"Count\", \"lines\": [ { \"itemId\": \"%ITEM%\", \"entryType\": \"PositiveAdjustment\" } ] }" },
        { "lines[0].quantity", "{ \"warehouseId\": \"%WAREHOUSE%\", \"reason\": \"Count\", \"lines\": [ { \"itemId\": \"%ITEM%\", \"entryType\": \"PositiveAdjustment\", \"quantity\": 0 } ] }" },
        { "lines[0].quantity", "{ \"warehouseId\": \"%WAREHOUSE%\", \"reason\": \"Count\", \"lines\": [ { \"itemId\": \"%ITEM%\", \"entryType\": \"NegativeAdjustment\", \"quantity\": -2 } ] }" },
        { "lines[0].quantity", "{ \"warehouseId\": \"%WAREHOUSE%\", \"reason\": \"Count\", \"lines\": [ { \"itemId\": \"%ITEM%\", \"entryType\": \"PositiveAdjustment\", \"quantity\": 1.0005 } ] }" },
        { "lines[1].quantity", "{ \"warehouseId\": \"%WAREHOUSE%\", \"reason\": \"Count\", \"lines\": [ { \"itemId\": \"%ITEM%\", \"entryType\": \"PositiveAdjustment\", \"quantity\": 1 }, { \"itemId\": \"%ITEM%\", \"entryType\": \"PositiveAdjustment\", \"quantity\": 1000000000000000 } ] }" },
    };

    [Theory]
    [MemberData(nameof(InvalidAdjustments))]
    public async Task Invalid_adjustment_answers_400_naming_the_field_and_changes_nothing(string field, string bodyTemplate)
    {
        var tenant = Guid.NewGuid();
        var warehouseId = await _stock.CreateWarehouseAsync(tenant, "MAIN");
        var itemId = await _stock.CreateItemAsync(tenant, "BOLT-M8");
        using var admin = api.CreateClientFor(tenant, "Admin");
        var body = bodyTemplate.Replace("%WAREHOUSE%", warehouseId.ToString()).Replace("%ITEM%", itemId.ToString());

        var response = await admin.PostAsync(AdjustmentsUrl, new StringContent(body, System.Text.Encoding.UTF8, "application/json"), Ct);

        await ShouldBeValidationErrorAsync(response, field);
        (await admin.GetFromJsonAsync<BalancePage>(BalancesUrl, Ct))!.Total.ShouldBe(0);
    }

    [Fact]
    public async Task Unknown_warehouse_or_item_answers_400_naming_the_field()
    {
        var tenant = Guid.NewGuid();
        var warehouseId = await _stock.CreateWarehouseAsync(tenant, "MAIN");
        var itemId = await _stock.CreateItemAsync(tenant, "BOLT-M8");
        using var admin = api.CreateClientFor(tenant, "Admin");

        await ShouldBeValidationErrorAsync(
            await admin.PostAsJsonAsync(AdjustmentsUrl, NewAdjustment(Guid.NewGuid(), "Count", (itemId, "PositiveAdjustment", 1m)), Ct),
            "warehouseId");
        await ShouldBeValidationErrorAsync(
            await admin.PostAsJsonAsync(
                AdjustmentsUrl,
                NewAdjustment(warehouseId, "Count", (itemId, "PositiveAdjustment", 1m), (Guid.NewGuid(), "PositiveAdjustment", 1m)),
                Ct),
            "lines[1].itemId");
    }

    [Fact]
    public async Task BR13_another_tenants_warehouse_or_item_answers_400_like_an_unknown_one()
    {
        var other = Guid.NewGuid();
        var foreignWarehouse = await _stock.CreateWarehouseAsync(other, "MAIN");
        var foreignItem = await _stock.CreateItemAsync(other, "BOLT-M8");

        var tenant = Guid.NewGuid();
        var warehouseId = await _stock.CreateWarehouseAsync(tenant, "MAIN");
        var itemId = await _stock.CreateItemAsync(tenant, "BOLT-M8");
        using var admin = api.CreateClientFor(tenant, "Admin");

        await ShouldBeValidationErrorAsync(
            await admin.PostAsJsonAsync(AdjustmentsUrl, NewAdjustment(foreignWarehouse, "Count", (itemId, "PositiveAdjustment", 1m)), Ct),
            "warehouseId");
        await ShouldBeValidationErrorAsync(
            await admin.PostAsJsonAsync(AdjustmentsUrl, NewAdjustment(warehouseId, "Count", (foreignItem, "PositiveAdjustment", 1m)), Ct),
            "lines[0].itemId");

        using var owner = api.CreateClientFor(other, "Admin");
        (await owner.GetFromJsonAsync<BalancePage>(BalancesUrl, Ct))!.Total.ShouldBe(0);
    }

    [Fact]
    public async Task BR13_another_tenants_adjustment_is_not_found()
    {
        var adjustment = await PostSampleAdjustmentAsync(Guid.NewGuid());
        using var intruder = api.CreateClientFor(Guid.NewGuid(), "Admin");

        (await intruder.GetAsync($"{AdjustmentsUrl}/{adjustment.Id}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Posted_adjustments_cannot_be_changed_or_deleted()
    {
        var tenant = Guid.NewGuid();
        var adjustment = await PostSampleAdjustmentAsync(tenant);
        using var admin = api.CreateClientFor(tenant, "Admin");

        (await admin.PutAsJsonAsync($"{AdjustmentsUrl}/{adjustment.Id}", new { }, Ct)).StatusCode.ShouldBe(HttpStatusCode.MethodNotAllowed);
        (await admin.DeleteAsync($"{AdjustmentsUrl}/{adjustment.Id}", Ct)).StatusCode.ShouldBe(HttpStatusCode.MethodNotAllowed);
    }

    [Fact]
    public async Task BR03_a_negative_adjustment_larger_than_the_available_stock_answers_409_and_posts_nothing()
    {
        var tenant = Guid.NewGuid();
        var warehouseId = await _stock.CreateWarehouseAsync(tenant, "MAIN");
        var bolt = await _stock.CreateItemAsync(tenant, "BOLT-M8");
        var nut = await _stock.CreateItemAsync(tenant, "NUT-M8");
        await _stock.ReceiveAsync(tenant, warehouseId, (bolt, 5m), (nut, 3m));
        using var warehouse = api.CreateClientFor(tenant, "Warehouse");

        var response = await warehouse.PostAsJsonAsync(
            AdjustmentsUrl,
            NewAdjustment(warehouseId, "Damaged", (nut, "NegativeAdjustment", 1m), (bolt, "NegativeAdjustment", 6m)),
            Ct);

        await ShouldBeInsufficientStockAsync(response, (bolt, 5m, 6m));
        (await StockTestData.BalanceAsync(warehouse, warehouseId, bolt)).OnHand.ShouldBe(5m);
        (await StockTestData.BalanceAsync(warehouse, warehouseId, nut)).OnHand.ShouldBe(3m);
        await _stock.ShouldReconcileAsync(tenant);
    }

    [Fact]
    public async Task BR03_an_item_that_was_never_received_cannot_be_adjusted_down()
    {
        var tenant = Guid.NewGuid();
        var warehouseId = await _stock.CreateWarehouseAsync(tenant, "MAIN");
        var bolt = await _stock.CreateItemAsync(tenant, "BOLT-M8");
        using var warehouse = api.CreateClientFor(tenant, "Warehouse");

        var response = await warehouse.PostAsJsonAsync(
            AdjustmentsUrl, NewAdjustment(warehouseId, "Lost", (bolt, "NegativeAdjustment", 0.001m)), Ct);

        await ShouldBeInsufficientStockAsync(response, (bolt, 0m, 0.001m));
        (await warehouse.GetFromJsonAsync<BalancePage>(BalancesUrl, Ct))!.Total.ShouldBe(0);
    }

    [Fact]
    public async Task BR03_the_lines_of_one_item_are_checked_together()
    {
        var tenant = Guid.NewGuid();
        var warehouseId = await _stock.CreateWarehouseAsync(tenant, "MAIN");
        var bolt = await _stock.CreateItemAsync(tenant, "BOLT-M8");
        await _stock.ReceiveAsync(tenant, warehouseId, (bolt, 4m));
        using var warehouse = api.CreateClientFor(tenant, "Warehouse");

        // Two negative lines of 3 and 2 take 5 out of 4: refused, although each line alone would fit.
        var refused = await warehouse.PostAsJsonAsync(
            AdjustmentsUrl,
            NewAdjustment(warehouseId, "Count", (bolt, "NegativeAdjustment", 3m), (bolt, "NegativeAdjustment", 2m)),
            Ct);
        await ShouldBeInsufficientStockAsync(refused, (bolt, 4m, 5m));

        // A positive line of the same item counts against the negative ones: 4 + 5 - 8 = 1.
        await PostAsync(warehouse, NewAdjustment(
            warehouseId, "Count", (bolt, "PositiveAdjustment", 5m), (bolt, "NegativeAdjustment", 8m)));
        (await StockTestData.BalanceAsync(warehouse, warehouseId, bolt)).OnHand.ShouldBe(1m);
        await _stock.ShouldReconcileAsync(tenant);
    }

    [Fact]
    public async Task BR03_parallel_negative_adjustments_never_take_the_stock_below_zero()
    {
        const int stock = 10;
        const int adjustments = 20;
        var tenant = Guid.NewGuid();
        var warehouseId = await _stock.CreateWarehouseAsync(tenant, "MAIN");
        var bolt = await _stock.CreateItemAsync(tenant, "BOLT-M8");
        await _stock.ReceiveAsync(tenant, warehouseId, (bolt, stock));

        // Each request has its own client and server-side scope, like 20 users posting at once,
        // all taking one unit of the same item while only 10 are there.
        var statuses = await Task.WhenAll(Enumerable.Range(0, adjustments).Select(async _ =>
        {
            using var client = api.CreateClientFor(tenant, "Warehouse");
            var response = await client.PostAsJsonAsync(
                AdjustmentsUrl, NewAdjustment(warehouseId, "Count", (bolt, "NegativeAdjustment", 1m)), Ct);
            return response.StatusCode;
        }));

        statuses.Count(status => status == HttpStatusCode.Created).ShouldBe(stock);
        statuses.Count(status => status == HttpStatusCode.Conflict).ShouldBe(adjustments - stock);
        using var reader = api.CreateClientFor(tenant, "Warehouse");
        (await StockTestData.BalanceAsync(reader, warehouseId, bolt)).OnHand.ShouldBe(0m);
        await _stock.ShouldReconcileAsync(tenant);
    }

    [Fact]
    public async Task BR03_the_database_refuses_a_negative_balance()
    {
        var tenant = Guid.NewGuid();
        var warehouseId = await _stock.CreateWarehouseAsync(tenant, "MAIN");
        var bolt = await _stock.CreateItemAsync(tenant, "BOLT-M8");
        await _stock.ReceiveAsync(tenant, warehouseId, (bolt, 1m));

        // The application role may update balances, so only the check constraint stops this (D2-26).
        // Raw SQL bypasses the tenant filter, so the statement filters by tenant itself.
        var dataSource = api.Services.GetRequiredService<NpgsqlDataSource>();
        await using var command = dataSource.CreateCommand(
            "UPDATE inventory.inventory_balances SET on_hand = -1 WHERE tenant_id = @tenant");
        command.Parameters.AddWithValue("tenant", tenant);

        var error = await Should.ThrowAsync<PostgresException>(() => command.ExecuteNonQueryAsync(Ct));

        error.SqlState.ShouldBe(PostgresErrorCodes.CheckViolation);
        using var reader = api.CreateClientFor(tenant, "Warehouse");
        (await StockTestData.BalanceAsync(reader, warehouseId, bolt)).OnHand.ShouldBe(1m);
    }

    private static async Task ShouldBeInsufficientStockAsync(
        HttpResponseMessage response, params (Guid ItemId, decimal Available, decimal Requested)[] shortages)
    {
        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        problem.GetProperty("code").GetString().ShouldBe("inventory.insufficient_stock");
        problem.GetProperty("lines").EnumerateArray()
            .Select(line => (line.GetProperty("itemId").GetGuid(), line.GetProperty("available").GetDecimal(), line.GetProperty("requested").GetDecimal()))
            .ShouldBe(shortages);
    }

    private async Task<Adjustment> PostSampleAdjustmentAsync(Guid tenant)
    {
        var warehouseId = await _stock.CreateWarehouseAsync(tenant, "MAIN");
        var itemId = await _stock.CreateItemAsync(tenant, "BOLT-M8");
        using var admin = api.CreateClientFor(tenant, "Admin");
        return await PostAsync(admin, NewAdjustment(warehouseId, "Found during count", (itemId, "PositiveAdjustment", 2m)));
    }

    private static object NewAdjustment(Guid warehouseId, string reason, params (Guid ItemId, string EntryType, decimal Quantity)[] lines) =>
        new
        {
            warehouseId,
            reason,
            lines = lines.Select(line => new { itemId = line.ItemId, entryType = line.EntryType, quantity = line.Quantity }).ToArray(),
        };

    private static async Task<Adjustment> PostAsync(HttpClient client, object adjustment)
    {
        var response = await client.PostAsJsonAsync(AdjustmentsUrl, adjustment, Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.Created);
        return (await response.Content.ReadFromJsonAsync<Adjustment>(Ct))!;
    }

    private static async Task ShouldBeValidationErrorAsync(HttpResponseMessage response, string field)
    {
        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        problem.GetProperty("errors").TryGetProperty(field, out _).ShouldBeTrue($"expected an error for '{field}'");
    }
}
