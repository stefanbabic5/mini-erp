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
/// <c>POST /api/sales/orders/{id}/release</c>: a draft becomes released and its whole quantity is
/// reserved in Inventory, in one transaction across the two modules (BR-02, ADR-0008, ADR-0013).
/// Every test uses a fresh tenant.
/// </summary>
public class SalesOrderReleaseTests(ApiFactory api)
{
    private const string OrdersUrl = "/api/sales/orders";

    private readonly StockTestData _stock = new(api);

    internal sealed record Line(Guid Id, Guid ItemId, decimal Quantity);

    internal sealed record Order(Guid Id, string Status, Line[] Lines);

    private sealed record IdOnly(Guid Id);

    /// <summary>A tenant with one customer and one warehouse.</summary>
    private sealed record Company(Guid Tenant, Guid CustomerId, Guid WarehouseId);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Release_reserves_every_line_and_changes_the_status()
    {
        var company = await CreateCompanyAsync();
        var bolt = await CreateItemWithStockAsync(company, "BOLT", 10m);
        var nut = await CreateItemWithStockAsync(company, "NUT", 5m);
        var (orderId, etag) = await CreateOrderAsync(company, (bolt, 4m), (nut, 5m));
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
        (await ReservationsAsync(company.Tenant)).ShouldBe(
            order.Lines.Select(line => (line.Id, line.ItemId, company.WarehouseId, line.Quantity)), ignoreOrder: true);
        await ReservationsShouldReconcileAsync(company.Tenant);
    }

    [Fact]
    public async Task BR02_a_release_that_lacks_stock_on_any_line_reserves_nothing_and_names_the_short_lines()
    {
        var company = await CreateCompanyAsync();
        var enough = await CreateItemWithStockAsync(company, "ENOUGH", 10m);
        var little = await CreateItemWithStockAsync(company, "LITTLE", 2m);
        var never = await _stock.CreateItemAsync(company.Tenant, "NEVER");
        var (orderId, etag) = await CreateOrderAsync(company, (enough, 10m), (little, 2.001m), (never, 1m));
        using var sales = api.CreateClientFor(company.Tenant, "Sales");

        var response = await ReleaseAsync(sales, orderId, etag);

        await ShouldBeInsufficientStockAsync(response, (little, 2m, 2.001m), (never, 0m, 1m));
        await ShouldHaveStockAsync(sales, company, enough, onHand: 10m, reserved: 0m);
        await ShouldHaveStockAsync(sales, company, little, onHand: 2m, reserved: 0m);
        (await ReservationsAsync(company.Tenant)).ShouldBeEmpty();
        await ShouldStillBeDraftAsync(sales, orderId, etag);
    }

    [Fact]
    public async Task BR02_stock_reserved_by_one_order_is_not_available_to_another()
    {
        var company = await CreateCompanyAsync();
        var bolt = await CreateItemWithStockAsync(company, "BOLT", 10m);
        var (first, firstETag) = await CreateOrderAsync(company, (bolt, 7m));
        var (second, secondETag) = await CreateOrderAsync(company, (bolt, 4m));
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
        var company = await CreateCompanyAsync();
        var bolt = await _stock.CreateItemAsync(company.Tenant, "BOLT");
        var north = company with { WarehouseId = await _stock.CreateWarehouseAsync(company.Tenant, "NORTH") };
        await _stock.ReceiveAsync(company.Tenant, north.WarehouseId, (bolt, 10m));
        var (orderId, etag) = await CreateOrderAsync(company, (bolt, 1m));
        using var sales = api.CreateClientFor(company.Tenant, "Sales");

        await ShouldBeInsufficientStockAsync(await ReleaseAsync(sales, orderId, etag), (bolt, 0m, 1m));

        await ShouldHaveStockAsync(sales, north, bolt, onHand: 10m, reserved: 0m);
    }

    [Fact]
    public async Task BR02_parallel_releases_never_make_available_negative()
    {
        const int orders = 20;
        const int covered = 8;
        var company = await CreateCompanyAsync();

        // Two items on every order, added in opposite order on every other one: a release that locked the
        // balances in line order could deadlock with its neighbour.
        var bolt = await CreateItemWithStockAsync(company, "BOLT", covered * 3m);
        var nut = await CreateItemWithStockAsync(company, "NUT", 1000m);
        var drafts = new List<(Guid Id, string ETag)>();
        for (var i = 0; i < orders; i++)
        {
            drafts.Add(i % 2 == 0
                ? await CreateOrderAsync(company, (bolt, 3m), (nut, 1m))
                : await CreateOrderAsync(company, (nut, 1m), (bolt, 3m)));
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
        await ReservationsShouldReconcileAsync(company.Tenant);
        (await ReleasedOrdersAsync(company.Tenant)).ShouldBe(covered);
    }

    [Fact]
    public async Task BR02_parallel_releases_of_one_order_reserve_it_once()
    {
        var company = await CreateCompanyAsync();
        var bolt = await CreateItemWithStockAsync(company, "BOLT", 100m);
        var (orderId, etag) = await CreateOrderAsync(company, (bolt, 1m));

        var responses = await Task.WhenAll(Enumerable.Range(0, 10).Select(async _ =>
        {
            using var client = api.CreateClientFor(company.Tenant, "Sales");
            return (await ReleaseAsync(client, orderId, etag)).StatusCode;
        }));

        responses.Count(status => status == HttpStatusCode.OK).ShouldBe(1);
        responses.Count(status => status == HttpStatusCode.PreconditionFailed).ShouldBe(9);
        using var sales = api.CreateClientFor(company.Tenant, "Sales");
        await ShouldHaveStockAsync(sales, company, bolt, onHand: 100m, reserved: 1m);
        await ReservationsShouldReconcileAsync(company.Tenant);
    }

    [Fact]
    public async Task BR03_reserved_stock_cannot_be_adjusted_away()
    {
        var company = await CreateCompanyAsync();
        var bolt = await CreateItemWithStockAsync(company, "BOLT", 10m);
        var (orderId, etag) = await CreateOrderAsync(company, (bolt, 7m));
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
        var company = await CreateCompanyAsync();
        await CreateItemWithStockAsync(company, "BOLT", 1m);

        // The application role may update balances, so only the check constraint stops this.
        await using var command = DataSource.CreateCommand($"UPDATE inventory.inventory_balances SET {change} WHERE tenant_id = @tenant");
        command.Parameters.AddWithValue("tenant", company.Tenant);

        (await Should.ThrowAsync<PostgresException>(() => command.ExecuteNonQueryAsync(Ct)))
            .SqlState.ShouldBe(PostgresErrorCodes.CheckViolation);
    }

    [Fact]
    public async Task BR07_a_released_order_cannot_be_changed_or_released_again()
    {
        var company = await CreateCompanyAsync();
        var bolt = await CreateItemWithStockAsync(company, "BOLT", 10m);
        var nut = await CreateItemWithStockAsync(company, "NUT", 10m);
        var (orderId, draftETag) = await CreateOrderAsync(company, (bolt, 4m));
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
        var company = await CreateCompanyAsync();
        var (orderId, etag) = await CreateOrderAsync(company);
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
        var company = await CreateCompanyAsync();
        var bolt = await CreateItemWithStockAsync(company, "BOLT", 10m);
        var nut = await CreateItemWithStockAsync(company, "NUT", 10m);
        var (orderId, etag) = await CreateOrderAsync(company, (nut, 1m), (bolt, 4m));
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
        var company = await CreateCompanyAsync();
        var bolt = await CreateItemWithStockAsync(company, "BOLT", 10m);
        var (orderId, etag) = await CreateOrderAsync(company, (bolt, 4m));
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
        var company = await CreateCompanyAsync();
        var bolt = await CreateItemWithStockAsync(company, "BOLT", 10m);
        var (orderId, etag) = await CreateOrderAsync(company, (bolt, 4m));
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
        var company = await CreateCompanyAsync();
        var bolt = await CreateItemWithStockAsync(company, "BOLT", 10m);
        var (orderId, etag) = await CreateOrderAsync(company, (bolt, 4m));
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
        var company = await CreateCompanyAsync();
        var bolt = await CreateItemWithStockAsync(company, "BOLT", 10m);
        var (orderId, staleETag) = await CreateOrderAsync(company, (bolt, 4m));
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
        var company = await CreateCompanyAsync();
        var bolt = await CreateItemWithStockAsync(company, "BOLT", 10m);
        var (orderId, etag) = await CreateOrderAsync(company, (bolt, 4m));
        using var client = api.CreateClientFor(company.Tenant, role);

        (await ReleaseAsync(client, orderId, etag)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);

        await ShouldStillBeDraftAsync(client, orderId, etag);
    }

    [Fact]
    public async Task BR13_another_tenants_order_cannot_be_released()
    {
        var company = await CreateCompanyAsync();
        var bolt = await CreateItemWithStockAsync(company, "BOLT", 10m);
        var (orderId, etag) = await CreateOrderAsync(company, (bolt, 4m));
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

    private async Task<Company> CreateCompanyAsync()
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

    private async Task<Guid> CreateItemWithStockAsync(Company company, string sku, decimal quantity)
    {
        var itemId = await _stock.CreateItemAsync(company.Tenant, sku);
        await _stock.ReceiveAsync(company.Tenant, company.WarehouseId, (itemId, quantity));
        return itemId;
    }

    private async Task<(Guid Id, string ETag)> CreateOrderAsync(Company company, params (Guid ItemId, decimal Quantity)[] lines)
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

    private static Task<HttpResponseMessage> ReleaseAsync(HttpClient client, Guid orderId, string? etag) =>
        SendAsync(client, HttpMethod.Post, $"{OrdersUrl}/{orderId}/release", etag, null);

    private static Task<HttpResponseMessage> SendAsync(HttpClient client, HttpMethod method, string url, string? etag, object? body)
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

    private static async Task ShouldStillBeDraftAsync(HttpClient client, Guid orderId, string etag)
    {
        var response = await client.GetAsync($"{OrdersUrl}/{orderId}", Ct);
        response.Headers.ETag!.Tag.ShouldBe(etag);
        (await response.Content.ReadFromJsonAsync<Order>(Ct))!.Status.ShouldBe("Draft");
    }

    private static async Task ShouldHaveStockAsync(HttpClient client, Company company, Guid itemId, decimal onHand, decimal reserved) =>
        (await StockTestData.BalanceAsync(client, company.WarehouseId, itemId))
            .ShouldBe(new Balance(itemId, company.WarehouseId, onHand, reserved, onHand - reserved));

    private static async Task ShouldBeConflictAsync(HttpResponseMessage response, string code)
    {
        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        problem.GetProperty("code").GetString().ShouldBe(code);
    }

    private static async Task ShouldBeInsufficientStockAsync(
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

    private async Task<List<(Guid LineId, Guid ItemId, Guid WarehouseId, decimal Quantity)>> ReservationsAsync(Guid tenant)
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
    private async Task ReservationsShouldReconcileAsync(Guid tenant)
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

    private async Task<long> ReleasedOrdersAsync(Guid tenant)
    {
        await using var command = DataSource.CreateCommand(
            "SELECT count(*) FROM sales.sales_orders WHERE tenant_id = @tenant AND status = 'Released'");
        command.Parameters.AddWithValue("tenant", tenant);
        return (long)(await command.ExecuteScalarAsync(Ct))!;
    }
}
