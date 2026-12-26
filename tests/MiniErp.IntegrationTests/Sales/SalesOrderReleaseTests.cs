using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using MiniErp.IntegrationTests.Inventory;
using Npgsql;
using Shouldly;
using static MiniErp.IntegrationTests.Sales.SalesOrderTestData;

namespace MiniErp.IntegrationTests.Sales;

/// <summary>
/// <c>POST /api/sales/orders/{id}/release</c>: a draft becomes released and its whole quantity is
/// reserved in Inventory, in one transaction across the two modules (BR-02, ADR-0008, ADR-0013).
/// Every test uses a fresh tenant.
/// </summary>
public class SalesOrderReleaseTests(ApiFactory api)
{
    private readonly StockTestData _stock = new(api);

    private readonly SalesOrderTestData _orders = new(api);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Release_reserves_every_line_and_changes_the_status()
    {
        var company = await _orders.CreateCompanyAsync();
        var bolt = await _orders.CreateItemWithStockAsync(company, "BOLT", 10m);
        var nut = await _orders.CreateItemWithStockAsync(company, "NUT", 5m);
        var (orderId, etag) = await _orders.CreateOrderAsync(company, (bolt, 4m), (nut, 5m));
        using var sales = api.CreateClientFor(company.Tenant, "Sales");

        var response = await ReleaseAsync(sales, orderId, etag);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        response.Headers.ETag!.Tag.ShouldNotBe(etag);
        var order = (await response.Content.ReadFromJsonAsync<Order>(Ct))!;
        order.Status.ShouldBe("Released");
        order.Lines.Length.ShouldBe(2);

        // Reading it back gives the same status under the same ETag.
        var read = await sales.GetAsync($"{OrdersUrl}/{orderId}", Ct);
        read.Headers.ETag.ShouldBe(response.Headers.ETag);
        (await read.Content.ReadFromJsonAsync<Order>(Ct))!.Status.ShouldBe("Released");

        await ShouldHaveStockAsync(sales, company, bolt, onHand: 10m, reserved: 4m);
        await ShouldHaveStockAsync(sales, company, nut, onHand: 5m, reserved: 5m);
        (await _orders.ReservationsAsync(company.Tenant)).ShouldBe(
            order.Lines.Select(line => (line.Id, line.ItemId, company.WarehouseId, line.Quantity)), ignoreOrder: true);
        await _orders.ReservationsShouldReconcileAsync(company.Tenant);
    }

    [Fact]
    public async Task BR02_a_release_that_lacks_stock_on_any_line_reserves_nothing_and_names_the_short_lines()
    {
        var company = await _orders.CreateCompanyAsync();
        var enough = await _orders.CreateItemWithStockAsync(company, "ENOUGH", 10m);
        var little = await _orders.CreateItemWithStockAsync(company, "LITTLE", 2m);
        var never = await _stock.CreateItemAsync(company.Tenant, "NEVER");
        var (orderId, etag) = await _orders.CreateOrderAsync(company, (enough, 10m), (little, 2.001m), (never, 1m));
        using var sales = api.CreateClientFor(company.Tenant, "Sales");

        var response = await ReleaseAsync(sales, orderId, etag);

        await ShouldBeInsufficientStockAsync(response, (little, 2m, 2.001m), (never, 0m, 1m));
        await ShouldHaveStockAsync(sales, company, enough, onHand: 10m, reserved: 0m);
        await ShouldHaveStockAsync(sales, company, little, onHand: 2m, reserved: 0m);
        (await _orders.ReservationsAsync(company.Tenant)).ShouldBeEmpty();
        await ShouldStillBeDraftAsync(sales, orderId, etag);
    }

    [Fact]
    public async Task BR02_stock_reserved_by_one_order_is_not_available_to_another()
    {
        var company = await _orders.CreateCompanyAsync();
        var bolt = await _orders.CreateItemWithStockAsync(company, "BOLT", 10m);
        var (first, firstETag) = await _orders.CreateOrderAsync(company, (bolt, 7m));
        var (second, secondETag) = await _orders.CreateOrderAsync(company, (bolt, 4m));
        using var sales = api.CreateClientFor(company.Tenant, "Sales");

        (await ReleaseAsync(sales, first, firstETag)).StatusCode.ShouldBe(HttpStatusCode.OK);

        await ShouldBeInsufficientStockAsync(await ReleaseAsync(sales, second, secondETag), (bolt, 3m, 4m));

        // The missing unit arrives; the same request, with the same ETag, now succeeds.
        await _stock.ReceiveAsync(company.Tenant, company.WarehouseId, (bolt, 1m));
        (await ReleaseAsync(sales, second, secondETag)).StatusCode.ShouldBe(HttpStatusCode.OK);
        await ShouldHaveStockAsync(sales, company, bolt, onHand: 11m, reserved: 11m);
    }

    [Fact]
    public async Task BR02_stock_in_another_warehouse_does_not_count()
    {
        var company = await _orders.CreateCompanyAsync();
        var bolt = await _stock.CreateItemAsync(company.Tenant, "BOLT");
        var north = company with { WarehouseId = await _stock.CreateWarehouseAsync(company.Tenant, "NORTH") };
        await _stock.ReceiveAsync(company.Tenant, north.WarehouseId, (bolt, 10m));
        var (orderId, etag) = await _orders.CreateOrderAsync(company, (bolt, 1m));
        using var sales = api.CreateClientFor(company.Tenant, "Sales");

        await ShouldBeInsufficientStockAsync(await ReleaseAsync(sales, orderId, etag), (bolt, 0m, 1m));

        await ShouldHaveStockAsync(sales, north, bolt, onHand: 10m, reserved: 0m);
    }

    [Fact]
    public async Task BR02_parallel_releases_never_make_available_negative()
    {
        const int orders = 20;
        const int covered = 8;
        var company = await _orders.CreateCompanyAsync();

        // Two items on every order, added in opposite order on every other one: a release that locked the
        // balances in line order could deadlock with its neighbour.
        var bolt = await _orders.CreateItemWithStockAsync(company, "BOLT", covered * 3m);
        var nut = await _orders.CreateItemWithStockAsync(company, "NUT", 1000m);
        var drafts = new List<(Guid Id, string ETag)>();
        for (var i = 0; i < orders; i++)
        {
            drafts.Add(i % 2 == 0
                ? await _orders.CreateOrderAsync(company, (bolt, 3m), (nut, 1m))
                : await _orders.CreateOrderAsync(company, (nut, 1m), (bolt, 3m)));
        }

        var responses = await Task.WhenAll(drafts.Select(async draft =>
        {
            using var client = api.CreateClientFor(company.Tenant, "Sales");
            return await ReleaseAsync(client, draft.Id, draft.ETag);
        }));

        responses.Count(response => response.StatusCode == HttpStatusCode.OK).ShouldBe(covered);
        foreach (var refused in responses.Where(response => response.StatusCode != HttpStatusCode.OK))
        {
            await ShouldBeConflictAsync(refused, "inventory.insufficient_stock");
        }

        using var sales = api.CreateClientFor(company.Tenant, "Sales");
        await ShouldHaveStockAsync(sales, company, bolt, onHand: covered * 3m, reserved: covered * 3m);
        await ShouldHaveStockAsync(sales, company, nut, onHand: 1000m, reserved: covered);
        await _stock.ShouldReconcileAsync(company.Tenant);
        await _orders.ReservationsShouldReconcileAsync(company.Tenant);
        (await _orders.ReleasedOrdersAsync(company.Tenant)).ShouldBe(covered);
    }

    [Fact]
    public async Task BR02_parallel_releases_of_one_order_reserve_it_once()
    {
        var company = await _orders.CreateCompanyAsync();
        var bolt = await _orders.CreateItemWithStockAsync(company, "BOLT", 100m);
        var (orderId, etag) = await _orders.CreateOrderAsync(company, (bolt, 1m));

        var responses = await Task.WhenAll(Enumerable.Range(0, 10).Select(async _ =>
        {
            using var client = api.CreateClientFor(company.Tenant, "Sales");
            return (await ReleaseAsync(client, orderId, etag)).StatusCode;
        }));

        responses.Count(status => status == HttpStatusCode.OK).ShouldBe(1);
        responses.Count(status => status == HttpStatusCode.PreconditionFailed).ShouldBe(9);
        using var sales = api.CreateClientFor(company.Tenant, "Sales");
        await ShouldHaveStockAsync(sales, company, bolt, onHand: 100m, reserved: 1m);
        await _orders.ReservationsShouldReconcileAsync(company.Tenant);
    }

    [Fact]
    public async Task BR03_reserved_stock_cannot_be_adjusted_away()
    {
        var company = await _orders.CreateCompanyAsync();
        var bolt = await _orders.CreateItemWithStockAsync(company, "BOLT", 10m);
        var (orderId, etag) = await _orders.CreateOrderAsync(company, (bolt, 7m));
        using var admin = api.CreateClientFor(company.Tenant, "Admin");
        (await ReleaseAsync(admin, orderId, etag)).StatusCode.ShouldBe(HttpStatusCode.OK);

        var response = await admin.PostAsJsonAsync(
            "/api/inventory/adjustments",
            new { company.WarehouseId, reason = "Damaged", lines = new[] { new { itemId = bolt, entryType = "NegativeAdjustment", quantity = 4m } } },
            Ct);

        await ShouldBeInsufficientStockAsync(response, (bolt, 3m, 4m));
        await ShouldHaveStockAsync(admin, company, bolt, onHand: 10m, reserved: 7m);
    }

    [Theory]
    [InlineData("reserved = on_hand + 1")]
    [InlineData("reserved = -1")]
    public async Task BR02_the_database_refuses_to_reserve_more_than_is_on_hand_or_less_than_nothing(string change)
    {
        var company = await _orders.CreateCompanyAsync();
        await _orders.CreateItemWithStockAsync(company, "BOLT", 1m);

        // The application role may update balances, so only the check constraint stops this.
        await using var command = DataSource.CreateCommand($"UPDATE inventory.inventory_balances SET {change} WHERE tenant_id = @tenant");
        command.Parameters.AddWithValue("tenant", company.Tenant);

        (await Should.ThrowAsync<PostgresException>(() => command.ExecuteNonQueryAsync(Ct)))
            .SqlState.ShouldBe(PostgresErrorCodes.CheckViolation);
    }

    [Fact]
    public async Task BR07_a_released_order_cannot_be_changed_or_released_again()
    {
        var company = await _orders.CreateCompanyAsync();
        var bolt = await _orders.CreateItemWithStockAsync(company, "BOLT", 10m);
        var nut = await _orders.CreateItemWithStockAsync(company, "NUT", 10m);
        var (orderId, draftETag) = await _orders.CreateOrderAsync(company, (bolt, 4m));
        using var sales = api.CreateClientFor(company.Tenant, "Sales");
        var released = await ReleaseAsync(sales, orderId, draftETag);
        released.StatusCode.ShouldBe(HttpStatusCode.OK);
        var etag = released.Headers.ETag!.Tag;
        var before = await sales.GetStringAsync($"{OrdersUrl}/{orderId}", Ct);
        var lineId = JsonSerializer.Deserialize<Order>(before, JsonSerializerOptions.Web)!.Lines[0].Id;

        // The ETag is current, so only the status refuses these.
        HttpResponseMessage[] refused =
        [
            await SendAsync(sales, HttpMethod.Post, $"{OrdersUrl}/{orderId}/lines", etag, new { itemId = nut, quantity = 1m }),
            await SendAsync(sales, HttpMethod.Put, $"{OrdersUrl}/{orderId}/lines/{lineId}", etag, new { quantity = 1m, unitPrice = 1m }),
            await SendAsync(sales, HttpMethod.Delete, $"{OrdersUrl}/{orderId}/lines/{lineId}", etag, null),
            await SendAsync(sales, HttpMethod.Put, $"{OrdersUrl}/{orderId}", etag, new { orderDate = "2027-01-15" }),
            await ReleaseAsync(sales, orderId, etag),
        ];

        foreach (var response in refused)
        {
            await ShouldBeConflictAsync(response, "sales.order_not_draft");
        }

        (await sales.GetStringAsync($"{OrdersUrl}/{orderId}", Ct)).ShouldBe(before);
        await ShouldHaveStockAsync(sales, company, bolt, onHand: 10m, reserved: 4m);
    }

    [Fact]
    public async Task An_order_without_lines_cannot_be_released()
    {
        var company = await _orders.CreateCompanyAsync();
        var (orderId, etag) = await _orders.CreateOrderAsync(company);
        using var sales = api.CreateClientFor(company.Tenant, "Sales");

        await ShouldBeConflictAsync(await ReleaseAsync(sales, orderId, etag), "sales.order_has_no_lines");

        await ShouldStillBeDraftAsync(sales, orderId, etag);
    }

    [Theory]
    [InlineData("customer", "sales.customer_blocked")] // BR-11
    [InlineData("item", "catalog.item_blocked")] // BR-11
    [InlineData("warehouse", "inventory.warehouse_blocked")] // BR-17
    public async Task BR11_BR17_a_draft_with_something_blocked_is_released_only_after_unblocking(string blocked, string code)
    {
        var company = await _orders.CreateCompanyAsync();
        var bolt = await _orders.CreateItemWithStockAsync(company, "BOLT", 10m);
        var nut = await _orders.CreateItemWithStockAsync(company, "NUT", 10m);
        var (orderId, etag) = await _orders.CreateOrderAsync(company, (nut, 1m), (bolt, 4m));
        using var admin = api.CreateClientFor(company.Tenant, "Admin");
        var url = blocked switch
        {
            "customer" => $"/api/sales/customers/{company.CustomerId}",
            "item" => $"/api/catalog/items/{bolt}",
            _ => $"/api/inventory/warehouses/{company.WarehouseId}",
        };
        (await admin.PostAsync($"{url}/block", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        await ShouldBeConflictAsync(await ReleaseAsync(admin, orderId, etag), code);
        await ShouldStillBeDraftAsync(admin, orderId, etag);
        await ShouldHaveStockAsync(admin, company, bolt, onHand: 10m, reserved: 0m);

        (await admin.PostAsync($"{url}/unblock", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await ReleaseAsync(admin, orderId, etag)).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Theory]
    [InlineData("customer", "sales.customer_blocked")] // BR-11
    [InlineData("item", "catalog.item_blocked")] // BR-11
    [InlineData("warehouse", "inventory.warehouse_blocked")] // BR-17
    public async Task BR11_BR17_a_release_waits_for_a_block_in_progress_and_then_refuses(string blocked, string code)
    {
        var company = await _orders.CreateCompanyAsync();
        var bolt = await _orders.CreateItemWithStockAsync(company, "BOLT", 10m);
        var (orderId, etag) = await _orders.CreateOrderAsync(company, (bolt, 4m));
        using var admin = api.CreateClientFor(company.Tenant, "Admin");
        var (table, id, _) = MasterData(blocked, company, bolt);

        // The block has changed the row but has not committed yet.
        await using var block = await OpenTransactionAsync($"UPDATE {table} SET is_blocked = true WHERE id = @id AND tenant_id = @tenant", id, company.Tenant);
        var release = ReleaseAsync(admin, orderId, etag);
        await WaitUntilBlockedByAsync(block.Connection.ProcessID, release);
        await block.CommitAsync(Ct);

        await ShouldBeConflictAsync(await release, code);
        await ShouldStillBeDraftAsync(admin, orderId, etag);
        await ShouldHaveStockAsync(admin, company, bolt, onHand: 10m, reserved: 0m);
    }

    [Theory]
    [InlineData("customer")] // BR-11
    [InlineData("item")] // BR-11
    [InlineData("warehouse")] // BR-17
    public async Task BR11_BR17_a_block_waits_for_a_release_in_progress(string blocked)
    {
        var company = await _orders.CreateCompanyAsync();
        var bolt = await _orders.CreateItemWithStockAsync(company, "BOLT", 10m);
        var (orderId, etag) = await _orders.CreateOrderAsync(company, (bolt, 4m));
        using var admin = api.CreateClientFor(company.Tenant, "Admin");
        var (_, _, url) = MasterData(blocked, company, bolt);

        // Holding the balance stops the release at its last step, after it has checked what is blocked.
        await using var balance = await OpenTransactionAsync(
            "SELECT 1 FROM inventory.inventory_balances WHERE item_id = @id AND tenant_id = @tenant FOR UPDATE", bolt, company.Tenant);
        var release = ReleaseAsync(admin, orderId, etag);
        var releasePid = await WaitUntilBlockedByAsync(balance.Connection.ProcessID, release);
        releasePid.ShouldNotBeNull("the release should be waiting for the balance");

        var block = admin.PostAsync($"{url}/block", null, Ct);
        (await WaitUntilBlockedByAsync(releasePid.Value, block)).ShouldNotBeNull("the block should be waiting for the release");
        await balance.RollbackAsync(Ct);

        (await release).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await block).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        await ShouldHaveStockAsync(admin, company, bolt, onHand: 10m, reserved: 4m);
    }

    [Fact]
    public async Task A_release_does_not_wait_for_another_release_of_the_same_customer_item_and_warehouse()
    {
        var company = await _orders.CreateCompanyAsync();
        var bolt = await _orders.CreateItemWithStockAsync(company, "BOLT", 10m);
        var (orderId, etag) = await _orders.CreateOrderAsync(company, (bolt, 4m));
        using var sales = api.CreateClientFor(company.Tenant, "Sales");

        // The locks another release in progress would hold.
        await using var other = await OpenTransactionAsync("SELECT 1 FROM catalog.items WHERE id = @id AND tenant_id = @tenant FOR SHARE", bolt, company.Tenant);
        await ExecuteAsync(other, "SELECT 1 FROM sales.customers WHERE id = @id AND tenant_id = @tenant FOR SHARE", company.CustomerId, company.Tenant);
        await ExecuteAsync(other, "SELECT 1 FROM inventory.warehouses WHERE id = @id AND tenant_id = @tenant FOR SHARE", company.WarehouseId, company.Tenant);

        var release = ReleaseAsync(sales, orderId, etag);
        (await WaitUntilBlockedByAsync(other.Connection.ProcessID, release)).ShouldBeNull("the release should not wait");
        (await release).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Release_with_a_stale_etag_answers_412_and_without_one_428()
    {
        var company = await _orders.CreateCompanyAsync();
        var bolt = await _orders.CreateItemWithStockAsync(company, "BOLT", 10m);
        var (orderId, staleETag) = await _orders.CreateOrderAsync(company, (bolt, 4m));
        using var sales = api.CreateClientFor(company.Tenant, "Sales");
        var changed = await SendAsync(sales, HttpMethod.Put, $"{OrdersUrl}/{orderId}", staleETag, new { orderDate = "2027-01-15" });

        (await ReleaseAsync(sales, orderId, staleETag)).StatusCode.ShouldBe(HttpStatusCode.PreconditionFailed);
        (await ReleaseAsync(sales, orderId, null)).StatusCode.ShouldBe(HttpStatusCode.PreconditionRequired);

        await ShouldStillBeDraftAsync(sales, orderId, changed.Headers.ETag!.Tag);
        await ShouldHaveStockAsync(sales, company, bolt, onHand: 10m, reserved: 0m);
    }

    [Theory]
    [InlineData("Warehouse")]
    [InlineData("Finance")]
    public async Task Roles_without_orders_write_cannot_release(string role)
    {
        var company = await _orders.CreateCompanyAsync();
        var bolt = await _orders.CreateItemWithStockAsync(company, "BOLT", 10m);
        var (orderId, etag) = await _orders.CreateOrderAsync(company, (bolt, 4m));
        using var client = api.CreateClientFor(company.Tenant, role);

        (await ReleaseAsync(client, orderId, etag)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);

        await ShouldStillBeDraftAsync(client, orderId, etag);
    }

    [Fact]
    public async Task BR13_another_tenants_order_cannot_be_released()
    {
        var company = await _orders.CreateCompanyAsync();
        var bolt = await _orders.CreateItemWithStockAsync(company, "BOLT", 10m);
        var (orderId, etag) = await _orders.CreateOrderAsync(company, (bolt, 4m));
        using var intruder = api.CreateClientFor(Guid.NewGuid(), "Admin");

        (await ReleaseAsync(intruder, orderId, etag)).StatusCode.ShouldBe(HttpStatusCode.NotFound);

        using var owner = api.CreateClientFor(company.Tenant, "Admin");
        await ShouldStillBeDraftAsync(owner, orderId, etag);
        await ShouldHaveStockAsync(owner, company, bolt, onHand: 10m, reserved: 0m);
    }

    private NpgsqlDataSource DataSource => api.Services.GetRequiredService<NpgsqlDataSource>();

    private static (string Table, Guid Id, string Url) MasterData(string kind, Company company, Guid itemId) => kind switch
    {
        "customer" => ("sales.customers", company.CustomerId, $"/api/sales/customers/{company.CustomerId}"),
        "item" => ("catalog.items", itemId, $"/api/catalog/items/{itemId}"),
        _ => ("inventory.warehouses", company.WarehouseId, $"/api/inventory/warehouses/{company.WarehouseId}"),
    };

    /// <summary>Another user's transaction, left open after its first statement. Disposing it rolls it back.</summary>
    private async Task<OpenTransaction> OpenTransactionAsync(string sql, Guid id, Guid tenant)
    {
        var connection = await DataSource.OpenConnectionAsync(Ct);
        var open = new OpenTransaction(connection, await connection.BeginTransactionAsync(Ct));
        await ExecuteAsync(open, sql, id, tenant);
        return open;
    }

    private static async Task ExecuteAsync(OpenTransaction open, string sql, Guid id, Guid tenant)
    {
        await using var command = new NpgsqlCommand(sql, open.Connection);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("tenant", tenant);
        await command.ExecuteNonQueryAsync(Ct);
    }

    private sealed class OpenTransaction(NpgsqlConnection connection, NpgsqlTransaction transaction) : IAsyncDisposable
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
    private async Task<int?> WaitUntilBlockedByAsync(int pid, Task request)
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
