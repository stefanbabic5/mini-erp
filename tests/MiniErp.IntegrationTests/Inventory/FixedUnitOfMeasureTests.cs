using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MiniErp.IntegrationTests.Catalog;
using MiniErp.IntegrationTests.Sales;
using Npgsql;
using Shouldly;
using static MiniErp.IntegrationTests.Inventory.StockTestData;
using static MiniErp.IntegrationTests.Sales.SalesOrderTestData;

namespace MiniErp.IntegrationTests.Inventory;

/// <summary>
/// An item keeps its unit of measure from its first ledger entry on (BR-28, ADR-0022): the entries hold only quantities.
/// Before that the unit can change, and an order line that has the old one is not released.
/// </summary>
public class FixedUnitOfMeasureTests(ApiFactory api)
{
    private const string ItemsUrl = "/api/catalog/items";
    private const string AdjustmentsUrl = "/api/inventory/adjustments";
    private const string Fixed = "catalog.unit_of_measure_fixed";

    private readonly SalesOrderTestData _orders = new(api);

    private readonly StockTestData _stock = new(api);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task BR28_an_item_keeps_its_unit_from_the_first_receipt_on_also_without_stock()
    {
        var company = await _orders.CreateCompanyAsync();
        using var admin = api.CreateClientFor(company.Tenant, "Admin");
        var item = await _stock.CreateItemAsync(company.Tenant, "BOLT");
        var (piece, kilogram) = await UnitsAsync(admin);
        (await ChangeUnitAsync(admin, item, kilogram)).StatusCode.ShouldBe(HttpStatusCode.OK, "nothing was posted yet");
        (await ChangeUnitAsync(admin, item, piece)).StatusCode.ShouldBe(HttpStatusCode.OK);

        await _stock.ReceiveAsync(company.Tenant, company.WarehouseId, (item, 5m));
        await ShouldBeConflictAsync(await ChangeUnitAsync(admin, item, kilogram), Fixed);
        (await AdjustAsync(admin, company, (item, "NegativeAdjustment", 5m))).StatusCode.ShouldBe(HttpStatusCode.Created);
        await ShouldBeConflictAsync(await ChangeUnitAsync(admin, item, kilogram), Fixed);

        // Everything else about the item can still change.
        (await ChangeUnitAsync(admin, item, piece, name: "Renamed")).StatusCode.ShouldBe(HttpStatusCode.OK);
        var after = await admin.GetFromJsonAsync<JsonElement>($"{ItemsUrl}/{item}", Ct);
        (after.GetProperty("name").GetString(), after.GetProperty("unitOfMeasureId").GetGuid()).ShouldBe(("Renamed", piece));
    }

    [Fact]
    public async Task BR28_a_positive_adjustment_fixes_the_unit_and_a_refused_one_does_not()
    {
        var company = await _orders.CreateCompanyAsync();
        using var admin = api.CreateClientFor(company.Tenant, "Admin");
        var bolt = await _stock.CreateItemAsync(company.Tenant, "BOLT");
        var nut = await _stock.CreateItemAsync(company.Tenant, "NUT");
        var (piece, kilogram) = await UnitsAsync(admin);

        (await AdjustAsync(admin, company, (bolt, "PositiveAdjustment", 1m), (nut, "NegativeAdjustment", 1m))).StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await ChangeUnitAsync(admin, bolt, kilogram)).StatusCode.ShouldBe(HttpStatusCode.OK);

        (await AdjustAsync(admin, company, (bolt, "PositiveAdjustment", 1m))).StatusCode.ShouldBe(HttpStatusCode.Created);
        await ShouldBeConflictAsync(await ChangeUnitAsync(admin, bolt, piece), Fixed);
        (await ChangeUnitAsync(admin, nut, kilogram)).StatusCode.ShouldBe(HttpStatusCode.OK, "another item is not affected");
    }

    /// <summary>An item entered before units existed.</summary>
    [Fact]
    public async Task BR28_an_item_with_ledger_entries_and_no_unit_can_be_given_one_once()
    {
        var company = await _orders.CreateCompanyAsync();
        using var admin = api.CreateClientFor(company.Tenant, "Admin");
        var item = await _stock.CreateItemAsync(company.Tenant, "BOLT");
        var (piece, kilogram) = await UnitsAsync(admin);
        await _stock.ReceiveAsync(company.Tenant, company.WarehouseId, (item, 5m));
        await using (var owner = NpgsqlDataSource.Create(api.OwnerConnectionString))
        {
            await using var command = owner.CreateCommand("UPDATE catalog.items SET unit_of_measure_id = NULL WHERE id = @id AND tenant_id = @tenant");
            command.Parameters.AddWithValue("id", item);
            command.Parameters.AddWithValue("tenant", company.Tenant);
            (await command.ExecuteNonQueryAsync(Ct)).ShouldBe(1);
        }

        (await ChangeUnitAsync(admin, item, kilogram)).StatusCode.ShouldBe(HttpStatusCode.OK);
        await ShouldBeConflictAsync(await ChangeUnitAsync(admin, item, piece), Fixed);
    }

    /// <summary>The user has read the item before the first posting of it commits.</summary>
    [Fact]
    public async Task BR28_a_change_of_the_unit_waits_for_the_first_posting_in_progress_and_then_answers_412()
    {
        var company = await _orders.CreateCompanyAsync();
        using var admin = api.CreateClientFor(company.Tenant, "Admin");
        var item = await _stock.CreateItemAsync(company.Tenant, "BOLT");
        var (piece, kilogram) = await UnitsAsync(admin);

        await using var posting = await _orders.OpenTransactionAsync("UPDATE catalog.items SET has_ledger_entries = true WHERE id = @id AND tenant_id = @tenant", item, company.Tenant);
        var change = ChangeUnitAsync(admin, item, kilogram);
        await _orders.WaitUntilBlockedByAsync(posting.Connection.ProcessID, change);
        await posting.CommitAsync(Ct);

        (await change).StatusCode.ShouldBe(HttpStatusCode.PreconditionFailed);
        (await admin.GetFromJsonAsync<JsonElement>($"{ItemsUrl}/{item}", Ct)).GetProperty("unitOfMeasureId").GetGuid().ShouldBe(piece);
    }

    /// <summary>
    /// A posting and a release that lock the same items in different orders could deadlock. While someone holds the item
    /// with the lower id, each of them must wait for it without having locked the other one. Catches another order, not a missing one:
    /// PostgreSQL then happens to read a few items by their primary key, which is the same order.
    /// </summary>
    [Theory]
    [InlineData("posting")]
    [InlineData("release")]
    public async Task BR28_items_are_locked_in_the_order_of_their_ids(string operation)
    {
        var company = await _orders.CreateCompanyAsync();
        using var admin = api.CreateClientFor(company.Tenant, "Admin");
        var ids = new[] { await _stock.CreateItemAsync(company.Tenant, "BOLT"), await _stock.CreateItemAsync(company.Tenant, "NUT") };

        // PostgreSQL compares a uuid byte by byte, which is the order of its text.
        var (lower, higher) = string.CompareOrdinal(ids[0].ToString(), ids[1].ToString()) < 0 ? (ids[0], ids[1]) : (ids[1], ids[0]);
        var order = (Id: Guid.Empty, ETag: string.Empty);
        if (operation == "release")
        {
            await _stock.ReceiveAsync(company.Tenant, company.WarehouseId, (higher, 5m), (lower, 5m));
            order = await _orders.CreateOrderAsync(company, (higher, 1m), (lower, 1m));
        }

        await using var holder = await _orders.OpenTransactionAsync("SELECT 1 FROM catalog.items WHERE id = @id AND tenant_id = @tenant FOR UPDATE", lower, company.Tenant);
        var request = operation == "release"
            ? ReleaseAsync(admin, order.Id, order.ETag)
            : admin.PostAsJsonAsync(ReceiptsUrl, NewReceipt(company.WarehouseId, (higher, 1m), (lower, 1m)), Ct);
        (await _orders.WaitUntilBlockedByAsync(holder.Connection.ProcessID, request)).ShouldNotBeNull();

        // NOWAIT: throws when the request has locked this item already.
        await using (await _orders.OpenTransactionAsync("SELECT 1 FROM catalog.items WHERE id = @id AND tenant_id = @tenant FOR UPDATE NOWAIT", higher, company.Tenant))
        {
        }

        await holder.RollbackAsync(Ct);
        (await request).IsSuccessStatusCode.ShouldBeTrue();
    }

    /// <summary>A posting names no unit, so it counts in the one the item has when it is posted (ADR-0022).</summary>
    [Fact]
    public async Task BR28_the_first_posting_waits_for_a_change_of_the_item_in_progress()
    {
        var company = await _orders.CreateCompanyAsync();
        using var admin = api.CreateClientFor(company.Tenant, "Admin");
        var item = await _stock.CreateItemAsync(company.Tenant, "BOLT");
        var (piece, _) = await UnitsAsync(admin);

        await using var change = await _orders.OpenTransactionAsync(
            "UPDATE catalog.items SET unit_of_measure_id = (SELECT id FROM catalog.units_of_measure WHERE code = 'kg' AND tenant_id = @tenant) WHERE id = @id AND tenant_id = @tenant",
            item, company.Tenant);
        var receipt = admin.PostAsJsonAsync(ReceiptsUrl, NewReceipt(company.WarehouseId, (item, 5m)), Ct);
        await _orders.WaitUntilBlockedByAsync(change.Connection.ProcessID, receipt);
        await change.CommitAsync(Ct);

        (await receipt).StatusCode.ShouldBe(HttpStatusCode.Created);
        await ShouldBeConflictAsync(await ChangeUnitAsync(admin, item, piece), Fixed);
    }

    /// <summary>The items are listed in opposite orders, and the second posting finds them marked by the first one.</summary>
    [Fact]
    public async Task BR28_parallel_first_receipts_of_the_same_items_are_all_posted()
    {
        var company = await _orders.CreateCompanyAsync();
        using var admin = api.CreateClientFor(company.Tenant, "Admin");
        var bolt = await _stock.CreateItemAsync(company.Tenant, "BOLT");
        var nut = await _stock.CreateItemAsync(company.Tenant, "NUT");

        var answers = await Task.WhenAll(Enumerable.Range(0, 8).Select(i => admin.PostAsJsonAsync(
            ReceiptsUrl, i % 2 == 0 ? NewReceipt(company.WarehouseId, (bolt, 1m), (nut, 1m)) : NewReceipt(company.WarehouseId, (nut, 1m), (bolt, 1m)), Ct)));

        answers.ShouldAllBe(answer => answer.StatusCode == HttpStatusCode.Created);
        await ShouldHaveStockAsync(admin, company, bolt, onHand: 8m, reserved: 0m);
    }

    /// <summary>10 pieces were ordered, then the item was changed to kilograms and 10 kg arrived.</summary>
    [Fact]
    public async Task BR28_an_order_with_the_old_unit_of_an_item_is_released_only_after_the_line_is_added_again()
    {
        var company = await _orders.CreateCompanyAsync();
        using var admin = api.CreateClientFor(company.Tenant, "Admin");
        var bolt = await _stock.CreateItemAsync(company.Tenant, "BOLT");
        var nut = await _orders.CreateItemWithStockAsync(company, "NUT", 10m);
        var (orderId, etag) = await _orders.CreateOrderAsync(company, (nut, 1m), (bolt, 10m));
        var (_, kilogram) = await UnitsAsync(admin);
        (await ChangeUnitAsync(admin, bolt, kilogram)).StatusCode.ShouldBe(HttpStatusCode.OK);
        await _stock.ReceiveAsync(company.Tenant, company.WarehouseId, (bolt, 10m));

        var refused = await ReleaseAsync(admin, orderId, etag);

        refused.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        var problem = await refused.Content.ReadFromJsonAsync<JsonElement>(Ct);
        problem.GetProperty("code").GetString().ShouldBe("sales.unit_of_measure_changed");
        problem.GetProperty("detail").GetString()!.ShouldContain("BOLT (kom, now kg)");
        problem.GetProperty("detail").GetString()!.ShouldNotContain("NUT");
        await ShouldStillBeDraftAsync(admin, orderId, etag);
        await ShouldHaveStockAsync(admin, company, bolt, onHand: 10m, reserved: 0m);

        var line = (await _orders.ReadOrderAsync(company, orderId)).Lines.Single(l => l.ItemId == bolt);
        var removed = await SendAsync(admin, HttpMethod.Delete, $"{OrdersUrl}/{orderId}/lines/{line.Id}", etag, null);
        removed.IsSuccessStatusCode.ShouldBeTrue();
        var added = await SendAsync(admin, HttpMethod.Post, $"{OrdersUrl}/{orderId}/lines", (await admin.GetAsync($"{OrdersUrl}/{orderId}", Ct)).Headers.ETag!.Tag, new { itemId = bolt, quantity = 2m });
        added.StatusCode.ShouldBe(HttpStatusCode.Created);
        (await ReleaseAsync(admin, orderId, added.Headers.ETag!.Tag)).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    private static async Task<(Guid Piece, Guid Kilogram)> UnitsAsync(HttpClient admin) =>
        (await UnitOfMeasureTests.PieceAsync(admin), await UnitOfMeasureTests.CreateUnitAsync(admin, "kg", "KGM"));

    private static async Task<HttpResponseMessage> ChangeUnitAsync(HttpClient admin, Guid itemId, Guid unitOfMeasureId, string name = "Item")
    {
        var etag = (await admin.GetAsync($"{ItemsUrl}/{itemId}", Ct)).Headers.ETag!.Tag;
        return await SendAsync(admin, HttpMethod.Put, $"{ItemsUrl}/{itemId}", etag, new { name, unitPrice = 1m, vatRate = "Standard", unitOfMeasureId });
    }

    private static Task<HttpResponseMessage> AdjustAsync(HttpClient admin, Company company, params (Guid ItemId, string EntryType, decimal Quantity)[] lines) =>
        admin.PostAsJsonAsync(AdjustmentsUrl, new
        {
            warehouseId = company.WarehouseId,
            reason = "Count",
            lines = lines.Select(line => new { itemId = line.ItemId, entryType = line.EntryType, quantity = line.Quantity }),
        }, Ct);
}
