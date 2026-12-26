using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using MiniErp.IntegrationTests.Inventory;
using Npgsql;
using Shouldly;

namespace MiniErp.IntegrationTests.Sales;

/// <summary>
/// Orders, stock and reservations for the tests of the order's actions (release, reopen, cancel), with
/// the assertions they share.
/// </summary>
internal sealed class SalesOrderTestData(ApiFactory api)
{
    public const string OrdersUrl = "/api/sales/orders";

    private readonly StockTestData _stock = new(api);

    internal sealed record Line(Guid Id, Guid ItemId, decimal Quantity);

    internal sealed record Order(Guid Id, string Status, Line[] Lines);

    private sealed record IdOnly(Guid Id);

    /// <summary>A tenant with one customer and one warehouse.</summary>
    internal sealed record Company(Guid Tenant, Guid CustomerId, Guid WarehouseId);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private NpgsqlDataSource DataSource => api.Services.GetRequiredService<NpgsqlDataSource>();

    public async Task<Company> CreateCompanyAsync()
    {
        var tenant = Guid.NewGuid();
        using var admin = api.CreateClientFor(tenant, "Admin");
        var customer = await admin.PostAsJsonAsync(
            "/api/sales/customers",
            new { name = "Alfa d.o.o.", taxId = "100002887", registrationNo = "07023014", address = "Bulevar 1, Beograd" },
            Ct);
        customer.StatusCode.ShouldBe(HttpStatusCode.Created);
        var customerId = (await customer.Content.ReadFromJsonAsync<IdOnly>(Ct))!.Id;
        return new Company(tenant, customerId, await _stock.CreateWarehouseAsync(tenant, "MAIN"));
    }

    public async Task<Guid> CreateItemWithStockAsync(Company company, string sku, decimal quantity)
    {
        var itemId = await _stock.CreateItemAsync(company.Tenant, sku);
        await _stock.ReceiveAsync(company.Tenant, company.WarehouseId, (itemId, quantity));
        return itemId;
    }

    public async Task<(Guid Id, string ETag)> CreateOrderAsync(Company company, params (Guid ItemId, decimal Quantity)[] lines)
    {
        using var admin = api.CreateClientFor(company.Tenant, "Admin");
        var response = await admin.PostAsJsonAsync(OrdersUrl, new { company.CustomerId, company.WarehouseId }, Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.Created);
        var orderId = (await response.Content.ReadFromJsonAsync<IdOnly>(Ct))!.Id;
        foreach (var (itemId, quantity) in lines)
        {
            response = await SendAsync(admin, HttpMethod.Post, $"{OrdersUrl}/{orderId}/lines", response.Headers.ETag!.Tag, new { itemId, quantity });
            response.StatusCode.ShouldBe(HttpStatusCode.Created);
        }

        return (orderId, response.Headers.ETag!.Tag);
    }

    public static Task<HttpResponseMessage> ReleaseAsync(HttpClient client, Guid orderId, string? etag) =>
        SendAsync(client, HttpMethod.Post, $"{OrdersUrl}/{orderId}/release", etag, null);

    public static Task<HttpResponseMessage> SendAsync(HttpClient client, HttpMethod method, string url, string? etag, object? body)
    {
        var request = new HttpRequestMessage(method, url);
        if (body is not null)
        {
            request.Content = JsonContent.Create(body);
        }

        if (etag is not null)
        {
            request.Headers.IfMatch.Add(new EntityTagHeaderValue(etag));
        }

        return client.SendAsync(request, Ct);
    }

    public static async Task ShouldStillBeDraftAsync(HttpClient client, Guid orderId, string etag)
    {
        var response = await client.GetAsync($"{OrdersUrl}/{orderId}", Ct);
        response.Headers.ETag!.Tag.ShouldBe(etag);
        (await response.Content.ReadFromJsonAsync<Order>(Ct))!.Status.ShouldBe("Draft");
    }

    public static async Task ShouldHaveStockAsync(HttpClient client, Company company, Guid itemId, decimal onHand, decimal reserved) =>
        (await StockTestData.BalanceAsync(client, company.WarehouseId, itemId))
            .ShouldBe(new Balance(itemId, company.WarehouseId, onHand, reserved, onHand - reserved));

    public static async Task ShouldBeConflictAsync(HttpResponseMessage response, string code)
    {
        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        problem.GetProperty("code").GetString().ShouldBe(code);
    }

    public static async Task ShouldBeInsufficientStockAsync(
        HttpResponseMessage response, params (Guid ItemId, decimal Available, decimal Requested)[] shortages)
    {
        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        problem.GetProperty("code").GetString().ShouldBe("inventory.insufficient_stock");
        problem.GetProperty("lines").EnumerateArray()
            .Select(line => (line.GetProperty("itemId").GetGuid(), line.GetProperty("available").GetDecimal(), line.GetProperty("requested").GetDecimal()))
            .ShouldBe(shortages, ignoreOrder: true);
    }

    // The statements below are raw SQL, because the modules' types are internal. Raw SQL bypasses the
    // tenant filter, so each filters by tenant itself (ADR-0003).

    public async Task<List<(Guid LineId, Guid ItemId, Guid WarehouseId, decimal Quantity)>> ReservationsAsync(Guid tenant)
    {
        await using var command = DataSource.CreateCommand(
            "SELECT sales_order_line_id, item_id, warehouse_id, quantity FROM inventory.reservations WHERE tenant_id = @tenant");
        command.Parameters.AddWithValue("tenant", tenant);
        await using var reader = await command.ExecuteReaderAsync(Ct);
        var rows = new List<(Guid, Guid, Guid, decimal)>();
        while (await reader.ReadAsync(Ct))
        {
            rows.Add((reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(2), reader.GetDecimal(3)));
        }

        return rows;
    }

    /// <summary>For every item and warehouse, the balance's Reserved is the sum of its reservations.</summary>
    public async Task ReservationsShouldReconcileAsync(Guid tenant)
    {
        await using var command = DataSource.CreateCommand("""
            SELECT count(*)
            FROM (SELECT item_id, warehouse_id, SUM(quantity) AS total
                  FROM inventory.reservations WHERE tenant_id = @tenant
                  GROUP BY item_id, warehouse_id) r
            FULL OUTER JOIN (SELECT item_id, warehouse_id, reserved
                             FROM inventory.inventory_balances WHERE tenant_id = @tenant) b
                ON b.item_id = r.item_id AND b.warehouse_id = r.warehouse_id
            WHERE COALESCE(r.total, 0) <> COALESCE(b.reserved, 0)
            """);
        command.Parameters.AddWithValue("tenant", tenant);
        ((long)(await command.ExecuteScalarAsync(Ct))!).ShouldBe(0, "balances whose Reserved differs from their reservations");
    }

    public async Task<long> ReleasedOrdersAsync(Guid tenant)
    {
        await using var command = DataSource.CreateCommand(
            "SELECT count(*) FROM sales.sales_orders WHERE tenant_id = @tenant AND status = 'Released'");
        command.Parameters.AddWithValue("tenant", tenant);
        return (long)(await command.ExecuteScalarAsync(Ct))!;
    }
}
