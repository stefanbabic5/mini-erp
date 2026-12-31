using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Shouldly;

namespace MiniErp.IntegrationTests.Inventory;

internal sealed record Balance(Guid ItemId, Guid WarehouseId, decimal OnHand, decimal Reserved, decimal Available);

internal sealed record BalancePage(Balance[] Balances, int Skip, int Take, int Total);

/// <summary>
/// Steps the stock tests share: master data and stock receipts through the API, reading a balance,
/// and the check that the balances equal the ledger (ADR-0004).
/// </summary>
internal sealed class StockTestData(ApiFactory api)
{
    public const string ReceiptsUrl = "/api/inventory/receipts";
    public const string BalancesUrl = "/api/inventory/balances";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async Task<Guid> CreateWarehouseAsync(Guid tenant, string code)
    {
        using var admin = api.CreateClientFor(tenant, "Admin");
        var response = await admin.PostAsJsonAsync("/api/inventory/warehouses", new { code, name = code }, Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.Created);
        return (await response.Content.ReadFromJsonAsync<IdOnly>(Ct))!.Id;
    }

    public async Task<Guid> CreateItemAsync(Guid tenant, string sku, string name = "Item")
    {
        using var admin = api.CreateClientFor(tenant, "Admin");
        var response = await admin.PostAsJsonAsync("/api/catalog/items", new { sku, name, unitPrice = 1m, vatRate = "Standard", unitOfMeasureId = await Catalog.UnitOfMeasureTests.PieceAsync(admin) }, Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.Created);
        return (await response.Content.ReadFromJsonAsync<IdOnly>(Ct))!.Id;
    }

    /// <summary>Blocks (true) or unblocks (false) a warehouse as an Admin (BR-17).</summary>
    public async Task SetWarehouseBlockedAsync(Guid tenant, Guid warehouseId, bool blocked)
    {
        using var admin = api.CreateClientFor(tenant, "Admin");
        var action = blocked ? "block" : "unblock";
        var response = await admin.PostAsync($"/api/inventory/warehouses/{warehouseId}/{action}", null, Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.NoContent);
    }

    /// <summary>Posts a stock receipt as an Admin, so a test starts with stock on hand.</summary>
    public async Task ReceiveAsync(Guid tenant, Guid warehouseId, params (Guid ItemId, decimal Quantity)[] lines)
    {
        using var admin = api.CreateClientFor(tenant, "Admin");
        var response = await admin.PostAsJsonAsync(ReceiptsUrl, NewReceipt(warehouseId, lines), Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.Created);
    }

    public static object NewReceipt(Guid warehouseId, params (Guid ItemId, decimal Quantity)[] lines) =>
        new { warehouseId, lines = lines.Select(line => new { itemId = line.ItemId, quantity = line.Quantity }).ToArray() };

    public static async Task<Balance> BalanceAsync(HttpClient client, Guid warehouseId, Guid itemId)
    {
        var page = await client.GetFromJsonAsync<BalancePage>($"{BalancesUrl}?warehouseId={warehouseId}&itemId={itemId}", Ct);
        return page!.Balances.ShouldHaveSingleItem();
    }

    /// <summary>
    /// The balance projection equals the sum of the ledger for every item and warehouse (ADR-0004),
    /// in both directions: no balance without entries and no entries without a balance (full join).
    /// The test reads both tables with SQL, because the module's types are internal; raw SQL bypasses
    /// the tenant filter, so the statement filters by tenant itself.
    /// </summary>
    public async Task ShouldReconcileAsync(Guid tenant)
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

        await using var connection = await api.OpenConnectionForAsync(tenant, Ct);
        await using var command = new NpgsqlCommand(sql, connection);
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

    private sealed record IdOnly(Guid Id);
}
