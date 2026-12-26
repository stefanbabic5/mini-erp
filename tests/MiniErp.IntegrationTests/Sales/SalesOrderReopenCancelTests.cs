using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MiniErp.IntegrationTests.Inventory;
using Shouldly;
using static MiniErp.IntegrationTests.Sales.SalesOrderTestData;

namespace MiniErp.IntegrationTests.Sales;

/// <summary>
/// <c>POST /api/sales/orders/{id}/reopen</c> and <c>/cancel</c>: a released order goes back to draft, or an
/// order ends, and its reservations are removed in the same transaction (specification §5, BR-02, ADR-0013).
/// Every test uses a fresh tenant.
/// </summary>
public class SalesOrderReopenCancelTests(ApiFactory api)
{
    private readonly StockTestData _stock = new(api);

    private readonly SalesOrderTestData _orders = new(api);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("reopen", "Draft")]
    [InlineData("cancel", "Cancelled")]
    public async Task A_released_order_changes_its_status_and_gives_back_only_its_own_stock(string action, string status)
    {
        var company = await _orders.CreateCompanyAsync();
        var bolt = await _orders.CreateItemWithStockAsync(company, "BOLT", 10m);
        var nut = await _orders.CreateItemWithStockAsync(company, "NUT", 5m);
        var (orderId, etag) = await CreateReleasedOrderAsync(company, (bolt, 4m), (nut, 5m));
        await CreateReleasedOrderAsync(company, (bolt, 3m));
        using var sales = api.CreateClientFor(company.Tenant, "Sales");

        var response = await ActAsync(sales, orderId, action, etag);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        response.Headers.ETag!.Tag.ShouldNotBe(etag);
        var order = (await response.Content.ReadFromJsonAsync<Order>(Ct))!;
        order.Status.ShouldBe(status);

        order.Lines.Length.ShouldBe(2);

        // Reading it back gives the same status under the same ETag.
        var read = await sales.GetAsync($"{OrdersUrl}/{orderId}", Ct);
        read.Headers.ETag.ShouldBe(response.Headers.ETag);
        (await read.Content.ReadFromJsonAsync<Order>(Ct))!.Status.ShouldBe(status);

        // The other order keeps its reservation.
        await ShouldHaveStockAsync(sales, company, bolt, onHand: 10m, reserved: 3m);
        await ShouldHaveStockAsync(sales, company, nut, onHand: 5m, reserved: 0m);
        (await _orders.ReservationsAsync(company.Tenant)).ShouldHaveSingleItem().Quantity.ShouldBe(3m);
        await _orders.ReservationsShouldReconcileAsync(company.Tenant);
    }

    [Fact]
    public async Task BR07_a_reopened_order_can_be_changed_and_released_again()
    {
        var company = await _orders.CreateCompanyAsync();
        var bolt = await _orders.CreateItemWithStockAsync(company, "BOLT", 10m);
        var (orderId, etag) = await CreateReleasedOrderAsync(company, (bolt, 4m));
        using var sales = api.CreateClientFor(company.Tenant, "Sales");

        var reopened = await ActAsync(sales, orderId, "reopen", etag);
        reopened.StatusCode.ShouldBe(HttpStatusCode.OK);
        var lineId = (await reopened.Content.ReadFromJsonAsync<Order>(Ct))!.Lines[0].Id;
        var changed = await SendAsync(
            sales, HttpMethod.Put, $"{OrdersUrl}/{orderId}/lines/{lineId}", reopened.Headers.ETag!.Tag, new { quantity = 10m, unitPrice = 1m });
        changed.StatusCode.ShouldBe(HttpStatusCode.OK);

        (await ReleaseAsync(sales, orderId, changed.Headers.ETag!.Tag)).StatusCode.ShouldBe(HttpStatusCode.OK);
        await ShouldHaveStockAsync(sales, company, bolt, onHand: 10m, reserved: 10m);
        await _orders.ReservationsShouldReconcileAsync(company.Tenant);
    }

    [Fact]
    public async Task BR16_a_cancelled_order_has_nothing_outstanding_and_a_reopened_one_has_everything()
    {
        var company = await _orders.CreateCompanyAsync();
        var bolt = await _orders.CreateItemWithStockAsync(company, "BOLT", 20m);
        var nut = await _orders.CreateItemWithStockAsync(company, "NUT", 20m);
        var draft = await _orders.CreateOrderAsync(company, (bolt, 4m), (nut, 5m));
        var released = await CreateReleasedOrderAsync(company, (bolt, 4m), (nut, 5m));
        var reopened = await CreateReleasedOrderAsync(company, (bolt, 4m), (nut, 5m));
        using var sales = api.CreateClientFor(company.Tenant, "Sales");

        async Task<IEnumerable<(decimal, decimal, decimal)>> LinesAfterAsync((Guid Id, string ETag) order, string action)
        {
            (await ActAsync(sales, order.Id, action, order.ETag)).StatusCode.ShouldBe(HttpStatusCode.OK);
            return (await _orders.ReadOrderAsync(company, order.Id)).Lines
                .Select(line => (line.Quantity, line.QuantityClosed, line.QuantityOutstanding));
        }

        (await LinesAfterAsync(draft, "cancel")).ShouldBe([(4m, 4m, 0m), (5m, 5m, 0m)]);
        (await LinesAfterAsync(released, "cancel")).ShouldBe([(4m, 4m, 0m), (5m, 5m, 0m)]);
        (await LinesAfterAsync(reopened, "reopen")).ShouldBe([(4m, 0m, 4m), (5m, 0m, 5m)]);
    }

    [Fact]
    public async Task A_draft_is_cancelled_also_without_lines()
    {
        var company = await _orders.CreateCompanyAsync();
        var bolt = await _orders.CreateItemWithStockAsync(company, "BOLT", 10m);
        var (withLine, withLineETag) = await _orders.CreateOrderAsync(company, (bolt, 4m));
        var (empty, emptyETag) = await _orders.CreateOrderAsync(company);
        using var sales = api.CreateClientFor(company.Tenant, "Sales");

        foreach (var (orderId, etag) in new[] { (withLine, withLineETag), (empty, emptyETag) })
        {
            var response = await ActAsync(sales, orderId, "cancel", etag);
            response.StatusCode.ShouldBe(HttpStatusCode.OK);
            (await response.Content.ReadFromJsonAsync<Order>(Ct))!.Status.ShouldBe("Cancelled");
        }

        await ShouldHaveStockAsync(sales, company, bolt, onHand: 10m, reserved: 0m);
    }

    [Fact]
    public async Task A_draft_cannot_be_reopened()
    {
        var company = await _orders.CreateCompanyAsync();
        var (orderId, etag) = await _orders.CreateOrderAsync(company);
        using var sales = api.CreateClientFor(company.Tenant, "Sales");

        await ShouldBeConflictAsync(await ActAsync(sales, orderId, "reopen", etag), "sales.order_not_released");

        await ShouldStillBeDraftAsync(sales, orderId, etag);
    }

    [Fact]
    public async Task BR07_a_cancelled_order_is_final()
    {
        var company = await _orders.CreateCompanyAsync();
        var bolt = await _orders.CreateItemWithStockAsync(company, "BOLT", 10m);
        var nut = await _orders.CreateItemWithStockAsync(company, "NUT", 10m);
        var (orderId, releasedETag) = await CreateReleasedOrderAsync(company, (bolt, 4m));
        using var sales = api.CreateClientFor(company.Tenant, "Sales");
        var cancelled = await ActAsync(sales, orderId, "cancel", releasedETag);
        cancelled.StatusCode.ShouldBe(HttpStatusCode.OK);
        var etag = cancelled.Headers.ETag!.Tag;
        var before = await sales.GetStringAsync($"{OrdersUrl}/{orderId}", Ct);
        var lineId = JsonSerializer.Deserialize<Order>(before, JsonSerializerOptions.Web)!.Lines[0].Id;

        // The ETag is current, so only the status refuses these.
        (HttpResponseMessage Response, string Code)[] refused =
        [
            (await SendAsync(sales, HttpMethod.Post, $"{OrdersUrl}/{orderId}/lines", etag, new { itemId = nut, quantity = 1m }), "sales.order_not_draft"),
            (await SendAsync(sales, HttpMethod.Put, $"{OrdersUrl}/{orderId}/lines/{lineId}", etag, new { quantity = 1m, unitPrice = 1m }), "sales.order_not_draft"),
            (await SendAsync(sales, HttpMethod.Delete, $"{OrdersUrl}/{orderId}/lines/{lineId}", etag, null), "sales.order_not_draft"),
            (await SendAsync(sales, HttpMethod.Put, $"{OrdersUrl}/{orderId}", etag, new { orderDate = "2027-01-15" }), "sales.order_not_draft"),
            (await ReleaseAsync(sales, orderId, etag), "sales.order_not_draft"),
            (await ActAsync(sales, orderId, "reopen", etag), "sales.order_not_released"),
            (await ActAsync(sales, orderId, "cancel", etag), "sales.order_cannot_be_cancelled"),
        ];

        foreach (var (response, code) in refused)
        {
            await ShouldBeConflictAsync(response, code);
        }

        (await sales.GetStringAsync($"{OrdersUrl}/{orderId}", Ct)).ShouldBe(before);
        await ShouldHaveStockAsync(sales, company, bolt, onHand: 10m, reserved: 0m);
    }

    [Theory]
    [InlineData("reopen")]
    [InlineData("cancel")]
    public async Task BR11_BR17_an_order_with_everything_blocked_can_still_give_its_stock_back(string action)
    {
        var company = await _orders.CreateCompanyAsync();
        var bolt = await _orders.CreateItemWithStockAsync(company, "BOLT", 10m);
        var (orderId, etag) = await CreateReleasedOrderAsync(company, (bolt, 4m));
        using var admin = api.CreateClientFor(company.Tenant, "Admin");
        foreach (var url in new[]
        {
            $"/api/sales/customers/{company.CustomerId}", $"/api/catalog/items/{bolt}", $"/api/inventory/warehouses/{company.WarehouseId}",
        })
        {
            (await admin.PostAsync($"{url}/block", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        }

        (await ActAsync(admin, orderId, action, etag)).StatusCode.ShouldBe(HttpStatusCode.OK);

        await ShouldHaveStockAsync(admin, company, bolt, onHand: 10m, reserved: 0m);
    }

    [Theory]
    [InlineData("reopen")]
    [InlineData("cancel")]
    public async Task A_stale_etag_answers_412_and_a_missing_one_428(string action)
    {
        var company = await _orders.CreateCompanyAsync();
        var bolt = await _orders.CreateItemWithStockAsync(company, "BOLT", 10m);
        var (orderId, draftETag) = await _orders.CreateOrderAsync(company, (bolt, 4m));
        using var sales = api.CreateClientFor(company.Tenant, "Sales");
        (await ReleaseAsync(sales, orderId, draftETag)).StatusCode.ShouldBe(HttpStatusCode.OK);

        (await ActAsync(sales, orderId, action, draftETag)).StatusCode.ShouldBe(HttpStatusCode.PreconditionFailed);
        (await ActAsync(sales, orderId, action, null)).StatusCode.ShouldBe(HttpStatusCode.PreconditionRequired);

        await ShouldHaveStockAsync(sales, company, bolt, onHand: 10m, reserved: 4m);
    }

    [Fact]
    public async Task BR02_parallel_reopens_and_cancels_of_one_order_give_its_stock_back_once()
    {
        var company = await _orders.CreateCompanyAsync();
        var bolt = await _orders.CreateItemWithStockAsync(company, "BOLT", 10m);
        var (orderId, etag) = await CreateReleasedOrderAsync(company, (bolt, 1m));
        await CreateReleasedOrderAsync(company, (bolt, 9m));

        var responses = await Task.WhenAll(Enumerable.Range(0, 10).Select(async i =>
        {
            using var client = api.CreateClientFor(company.Tenant, "Sales");
            return (await ActAsync(client, orderId, i % 2 == 0 ? "reopen" : "cancel", etag)).StatusCode;
        }));

        responses.Count(status => status == HttpStatusCode.OK).ShouldBe(1);
        responses.Count(status => status == HttpStatusCode.PreconditionFailed).ShouldBe(9);
        using var sales = api.CreateClientFor(company.Tenant, "Sales");
        await ShouldHaveStockAsync(sales, company, bolt, onHand: 10m, reserved: 9m);
        await _orders.ReservationsShouldReconcileAsync(company.Tenant);
    }

    [Fact]
    public async Task BR02_parallel_releases_reopens_and_cancels_keep_the_balances_exact()
    {
        const int pairs = 6;
        var company = await _orders.CreateCompanyAsync();
        var bolt = await _orders.CreateItemWithStockAsync(company, "BOLT", 1000m);
        var nut = await _orders.CreateItemWithStockAsync(company, "NUT", 1000m);

        // Lines in opposite order on every other order: changing the balances in line order could deadlock.
        var requests = new List<(Guid Id, string Action, string ETag)>();
        for (var i = 0; i < pairs; i++)
        {
            (Guid, decimal)[] lines = i % 2 == 0 ? [(bolt, 3m), (nut, 1m)] : [(nut, 1m), (bolt, 3m)];
            var released = await CreateReleasedOrderAsync(company, lines);
            requests.Add((released.Id, i % 3 == 0 ? "cancel" : "reopen", released.ETag));
            var draft = await _orders.CreateOrderAsync(company, lines);
            requests.Add((draft.Id, "release", draft.ETag));
        }

        var responses = await Task.WhenAll(requests.Select(async request =>
        {
            using var client = api.CreateClientFor(company.Tenant, "Sales");
            return (await ActAsync(client, request.Id, request.Action, request.ETag)).StatusCode;
        }));

        responses.ShouldAllBe(status => status == HttpStatusCode.OK);
        using var sales = api.CreateClientFor(company.Tenant, "Sales");
        await ShouldHaveStockAsync(sales, company, bolt, onHand: 1000m, reserved: pairs * 3m);
        await ShouldHaveStockAsync(sales, company, nut, onHand: 1000m, reserved: pairs);
        (await _orders.ReleasedOrdersAsync(company.Tenant)).ShouldBe(pairs);
        await _orders.ReservationsShouldReconcileAsync(company.Tenant);
        await _stock.ShouldReconcileAsync(company.Tenant);
    }

    [Theory]
    [InlineData("reopen", "Warehouse")]
    [InlineData("reopen", "Finance")]
    [InlineData("cancel", "Warehouse")]
    [InlineData("cancel", "Finance")]
    public async Task Roles_without_orders_write_cannot_reopen_or_cancel(string action, string role)
    {
        var company = await _orders.CreateCompanyAsync();
        var bolt = await _orders.CreateItemWithStockAsync(company, "BOLT", 10m);
        var (orderId, etag) = await CreateReleasedOrderAsync(company, (bolt, 4m));
        using var client = api.CreateClientFor(company.Tenant, role);

        (await ActAsync(client, orderId, action, etag)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);

        await ShouldHaveStockAsync(client, company, bolt, onHand: 10m, reserved: 4m);
    }

    [Theory]
    [InlineData("reopen")]
    [InlineData("cancel")]
    public async Task BR13_another_tenants_order_cannot_be_reopened_or_cancelled(string action)
    {
        var company = await _orders.CreateCompanyAsync();
        var bolt = await _orders.CreateItemWithStockAsync(company, "BOLT", 10m);
        var (orderId, etag) = await CreateReleasedOrderAsync(company, (bolt, 4m));
        using var intruder = api.CreateClientFor(Guid.NewGuid(), "Admin");

        var response = await ActAsync(intruder, orderId, action, etag);

        // An unknown route answers 404 too; the owner's own request below shows that this one exists.
        response.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        using var owner = api.CreateClientFor(company.Tenant, "Admin");
        await ShouldHaveStockAsync(owner, company, bolt, onHand: 10m, reserved: 4m);
        (await ActAsync(owner, orderId, action, etag)).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    private static Task<HttpResponseMessage> ActAsync(HttpClient client, Guid orderId, string action, string? etag) =>
        SendAsync(client, HttpMethod.Post, $"{OrdersUrl}/{orderId}/{action}", etag, null);

    private async Task<(Guid Id, string ETag)> CreateReleasedOrderAsync(Company company, params (Guid ItemId, decimal Quantity)[] lines)
    {
        var order = await _orders.CreateReleasedOrderAsync(company, lines);
        return (order.Id, order.ETag);
    }
}
