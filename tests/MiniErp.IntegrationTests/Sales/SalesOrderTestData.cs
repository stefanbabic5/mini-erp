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
/// Orders, stock and reservations for the tests of the order's actions (release, reopen, cancel, ship, close the
/// remainder), with the assertions they share.
/// </summary>
internal sealed class SalesOrderTestData(ApiFactory api)
{
    public const string OrdersUrl = "/api/sales/orders";

    private readonly StockTestData _stock = new(api);

    internal sealed record Line(Guid Id, Guid ItemId, decimal Quantity, decimal QuantityShipped, decimal QuantityClosed, decimal QuantityOutstanding, decimal GrossAmount);

    internal sealed record Order(Guid Id, string Status, decimal NetAmount, decimal VatAmount, decimal GrossAmount, Line[] Lines);

    /// <summary>An order as a client has read it, with the ETag it needs to change it.</summary>
    internal sealed record ReadOrder(Guid Id, string ETag, string Status, Line[] Lines);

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
            new { name = "Alfa d.o.o.", taxId = "100002887", registrationNo = "07023014", address = "Bulevar 1", postalCode = "11000", city = "Beograd" },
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

    /// <summary>A released order: the quantity of every line is reserved.</summary>
    public async Task<ReadOrder> CreateReleasedOrderAsync(Company company, params (Guid ItemId, decimal Quantity)[] lines)
    {
        var (orderId, etag) = await CreateOrderAsync(company, lines);
        using var admin = api.CreateClientFor(company.Tenant, "Admin");
        (await ReleaseAsync(admin, orderId, etag)).StatusCode.ShouldBe(HttpStatusCode.OK);
        return await ReadOrderAsync(company, orderId);
    }

    public async Task<ReadOrder> ReadOrderAsync(Company company, Guid orderId)
    {
        using var admin = api.CreateClientFor(company.Tenant, "Admin");
        var response = await admin.GetAsync($"{OrdersUrl}/{orderId}", Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        var order = (await response.Content.ReadFromJsonAsync<Order>(Ct))!;
        return new ReadOrder(orderId, response.Headers.ETag!.Tag, order.Status, order.Lines);
    }

    public static Task<HttpResponseMessage> ReleaseAsync(HttpClient client, Guid orderId, string? etag) =>
        SendAsync(client, HttpMethod.Post, $"{OrdersUrl}/{orderId}/release", etag, null);

    /// <summary>Posts a shipment of the given order lines under the ETag the client has read.</summary>
    public static Task<HttpResponseMessage> ShipAsync(HttpClient client, ReadOrder order, params (Guid LineId, decimal Quantity)[] lines) =>
        ShipAsync(client, order.Id, order.ETag, ShipmentBody(lines));

    public static Task<HttpResponseMessage> ShipAsync(HttpClient client, Guid orderId, string? etag, object body) =>
        SendAsync(client, HttpMethod.Post, $"{OrdersUrl}/{orderId}/shipments", etag, body);

    /// <summary>An order with 1 of the first line shipped and the rest waiting as a back order.</summary>
    public async Task<ReadOrder> CreatePartiallyShippedOrderAsync(Company company, params (Guid ItemId, decimal Quantity)[] lines)
    {
        var order = await CreateReleasedOrderAsync(company, lines);
        using var admin = api.CreateClientFor(company.Tenant, "Admin");
        (await ShipAsync(admin, order, (order.Lines[0].Id, 1m))).StatusCode.ShouldBe(HttpStatusCode.Created);
        return await ReadOrderAsync(company, order.Id);
    }

    /// <summary>Calls an action of the order (release, reopen, cancel, close-remainder) under the ETag the client has read.</summary>
    public static Task<HttpResponseMessage> ActAsync(HttpClient client, ReadOrder order, string action) =>
        SendAsync(client, HttpMethod.Post, $"{OrdersUrl}/{order.Id}/{action}", order.ETag, null);

    /// <summary>The ETag covers the order with its lines, so the same one means that nothing on it changed.</summary>
    public async Task ShouldBeUnchangedAsync(Company company, ReadOrder order)
    {
        var now = await ReadOrderAsync(company, order.Id);
        now.ETag.ShouldBe(order.ETag);
        now.Status.ShouldBe(order.Status);
    }

    public static object ShipmentBody(params (Guid LineId, decimal Quantity)[] lines) =>
        new { lines = lines.Select(line => new { salesOrderLineId = line.LineId, quantity = line.Quantity }).ToArray() };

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
        await using var connection = await api.OpenConnectionForAsync(tenant, Ct);
        await using var command = new NpgsqlCommand(
            "SELECT sales_order_line_id, item_id, warehouse_id, quantity FROM inventory.reservations WHERE tenant_id = @tenant", connection);
        command.Parameters.AddWithValue("tenant", tenant);
        await using var reader = await command.ExecuteReaderAsync(Ct);
        var rows = new List<(Guid, Guid, Guid, decimal)>();
        while (await reader.ReadAsync(Ct))
        {
            rows.Add((reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(2), reader.GetDecimal(3)));
        }

        return rows;
    }

    /// <summary>The ledger entries of shipments; the sign shows that the stock left.</summary>
    public async Task<List<(Guid ItemId, Guid WarehouseId, decimal Quantity, string DocumentNo)>> ShipmentEntriesAsync(Guid tenant)
    {
        await using var connection = await api.OpenConnectionForAsync(tenant, Ct);
        await using var command = new NpgsqlCommand("""
            SELECT item_id, warehouse_id, quantity, document_no FROM inventory.inventory_ledger_entries
            WHERE tenant_id = @tenant AND entry_type = 'Shipment' AND document_type = 'Shipment'
            """, connection);
        command.Parameters.AddWithValue("tenant", tenant);
        await using var reader = await command.ExecuteReaderAsync(Ct);
        var rows = new List<(Guid, Guid, decimal, string)>();
        while (await reader.ReadAsync(Ct))
        {
            rows.Add((reader.GetGuid(0), reader.GetGuid(1), reader.GetDecimal(2), reader.GetString(3)));
        }

        return rows;
    }

    /// <summary>For every item and warehouse, the balance's Reserved is the sum of its reservations.</summary>
    public async Task ReservationsShouldReconcileAsync(Guid tenant)
    {
        await using var connection = await api.OpenConnectionForAsync(tenant, Ct);
        await using var command = new NpgsqlCommand("""
            SELECT count(*)
            FROM (SELECT item_id, warehouse_id, SUM(quantity) AS total
                  FROM inventory.reservations WHERE tenant_id = @tenant
                  GROUP BY item_id, warehouse_id) r
            FULL OUTER JOIN (SELECT item_id, warehouse_id, reserved
                             FROM inventory.inventory_balances WHERE tenant_id = @tenant) b
                ON b.item_id = r.item_id AND b.warehouse_id = r.warehouse_id
            WHERE COALESCE(r.total, 0) <> COALESCE(b.reserved, 0)
            """, connection);
        command.Parameters.AddWithValue("tenant", tenant);
        ((long)(await command.ExecuteScalarAsync(Ct))!).ShouldBe(0, "balances whose Reserved differs from their reservations");
    }

    public async Task<long> ReleasedOrdersAsync(Guid tenant)
    {
        await using var connection = await api.OpenConnectionForAsync(tenant, Ct);
        await using var command = new NpgsqlCommand(
            "SELECT count(*) FROM sales.sales_orders WHERE tenant_id = @tenant AND status = 'Released'", connection);
        command.Parameters.AddWithValue("tenant", tenant);
        return (long)(await command.ExecuteScalarAsync(Ct))!;
    }

    /// <summary>Another user's transaction, left open after its first statement. Disposing it rolls it back.</summary>
    public async Task<OpenTransaction> OpenTransactionAsync(string sql, Guid id, Guid tenant)
    {
        var connection = await api.OpenConnectionForAsync(tenant, Ct);
        var open = new OpenTransaction(connection, await connection.BeginTransactionAsync(Ct));
        await ExecuteAsync(open, sql, id, tenant);
        return open;
    }

    public static async Task ExecuteAsync(OpenTransaction open, string sql, Guid id, Guid tenant)
    {
        await using var command = new NpgsqlCommand(sql, open.Connection);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("tenant", tenant);
        await command.ExecuteNonQueryAsync(Ct);
    }

    internal sealed class OpenTransaction(NpgsqlConnection connection, NpgsqlTransaction transaction) : IAsyncDisposable
    {
        public NpgsqlConnection Connection => connection;

        public Task CommitAsync(CancellationToken cancellationToken) => transaction.CommitAsync(cancellationToken);

        public Task RollbackAsync(CancellationToken cancellationToken) => transaction.RollbackAsync(cancellationToken);

        public async ValueTask DisposeAsync()
        {
            await transaction.DisposeAsync();
            await connection.DisposeAsync();
        }
    }

    /// <summary>
    /// Waits until PostgreSQL reports a connection waiting for a lock that <paramref name="pid"/> holds, and
    /// returns that connection's process id; or null when <paramref name="request"/> finished without waiting.
    /// </summary>
    public async Task<int?> WaitUntilBlockedByAsync(int pid, Task request)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        while (!request.IsCompleted)
        {
            await using var command = DataSource.CreateCommand("SELECT pid FROM pg_stat_activity WHERE @pid = ANY(pg_blocking_pids(pid)) LIMIT 1");
            command.Parameters.AddWithValue("pid", pid);
            if (await command.ExecuteScalarAsync(timeout.Token) is int waiting)
            {
                return waiting;
            }

            await Task.Delay(20, timeout.Token);
        }

        return null;
    }
}
