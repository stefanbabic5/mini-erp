using System.Net;
using System.Net.Http.Json;
using MiniErp.IntegrationTests.Inventory;
using Shouldly;
using static MiniErp.IntegrationTests.Sales.SalesOrderTestData;

namespace MiniErp.IntegrationTests.Sales;

/// <summary>
/// <c>POST /api/sales/orders/{id}/close-remainder</c>: ends the back order of a partially shipped order. What
/// was not shipped is given back to the stock in the same transaction (BR-16, ADR-0013). Every test uses a
/// fresh tenant.
/// </summary>
public class SalesOrderCloseRemainderTests(ApiFactory api)
{
    private const string Close = "close-remainder";

    private readonly StockTestData _stock = new(api);

    private readonly SalesOrderTestData _orders = new(api);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task BR16_closing_ends_the_back_order_of_every_line_and_gives_back_only_its_own_stock()
    {
        var company = await _orders.CreateCompanyAsync();
        var bolt = await _orders.CreateItemWithStockAsync(company, "BOLT", 10m);
        var nut = await _orders.CreateItemWithStockAsync(company, "NUT", 5m);
        var order = await _orders.CreatePartiallyShippedOrderAsync(company, (bolt, 4m), (nut, 5m));
        await _orders.CreateReleasedOrderAsync(company, (bolt, 3m));
        using var sales = api.CreateClientFor(company.Tenant, "Sales");

        var response = await ActAsync(sales, order, Close);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        var closed = (await response.Content.ReadFromJsonAsync<Order>(Ct))!;
        closed.Status.ShouldBe("Shipped");
        closed.Lines.Select(line => (line.Quantity, line.QuantityShipped, line.QuantityClosed, line.QuantityOutstanding))
            .ShouldBe([(4m, 1m, 3m, 0m), (5m, 0m, 5m, 0m)]);

        // The amounts stay as ordered: 9 pieces at 1.00 with 20% VAT.
        (closed.NetAmount, closed.VatAmount, closed.GrossAmount).ShouldBe((9m, 1.8m, 10.8m));
        closed.Lines.Select(line => line.GrossAmount).ShouldBe([4.8m, 6m]);

        // Reading it back gives the same under the same, new ETag.
        var read = await _orders.ReadOrderAsync(company, order.Id);
        read.ETag.ShouldBe(response.Headers.ETag!.Tag);
        read.ETag.ShouldNotBe(order.ETag);
        read.Lines.ShouldBe(closed.Lines);

        // Nothing leaves the warehouse, and the other order keeps its reservation.
        await ShouldHaveStockAsync(sales, company, bolt, onHand: 9m, reserved: 3m);
        await ShouldHaveStockAsync(sales, company, nut, onHand: 5m, reserved: 0m);
        (await _orders.ReservationsAsync(company.Tenant)).ShouldHaveSingleItem().Quantity.ShouldBe(3m);
        (await _orders.ShipmentEntriesAsync(company.Tenant)).ShouldHaveSingleItem();
        await _orders.ReservationsShouldReconcileAsync(company.Tenant);
        await _stock.ShouldReconcileAsync(company.Tenant);
    }

    [Fact]
    public async Task BR16_a_closed_remainder_cannot_be_shipped_closed_again_reopened_or_cancelled()
    {
        var company = await _orders.CreateCompanyAsync();
        var bolt = await _orders.CreateItemWithStockAsync(company, "BOLT", 10m);
        var order = await _orders.CreatePartiallyShippedOrderAsync(company, (bolt, 4m));
        using var admin = api.CreateClientFor(company.Tenant, "Admin");
        (await ActAsync(admin, order, Close)).StatusCode.ShouldBe(HttpStatusCode.OK);
        var closed = await _orders.ReadOrderAsync(company, order.Id);

        await ShouldBeConflictAsync(await ShipAsync(admin, closed, (order.Lines[0].Id, 1m)), "sales.order_cannot_be_shipped");
        await ShouldBeConflictAsync(await ActAsync(admin, closed, Close), "sales.order_not_partially_shipped");
        await ShouldBeConflictAsync(await ActAsync(admin, closed, "reopen"), "sales.order_not_released");
        await ShouldBeConflictAsync(await ActAsync(admin, closed, "cancel"), "sales.order_cannot_be_cancelled");

        await _orders.ShouldBeUnchangedAsync(company, closed);
        await ShouldHaveStockAsync(admin, company, bolt, onHand: 9m, reserved: 0m);
    }

    [Fact]
    public async Task Only_a_partially_shipped_order_has_a_remainder_to_close()
    {
        var company = await _orders.CreateCompanyAsync();
        var bolt = await _orders.CreateItemWithStockAsync(company, "BOLT", 10m);
        using var admin = api.CreateClientFor(company.Tenant, "Admin");
        var (draftId, _) = await _orders.CreateOrderAsync(company, (bolt, 1m));
        var released = await _orders.CreateReleasedOrderAsync(company, (bolt, 1m));
        var cancelled = await _orders.CreateReleasedOrderAsync(company, (bolt, 1m));
        (await ActAsync(admin, cancelled, "cancel")).StatusCode.ShouldBe(HttpStatusCode.OK);
        var shipped = await _orders.CreatePartiallyShippedOrderAsync(company, (bolt, 1m));

        foreach (var orderId in new[] { draftId, released.Id, cancelled.Id, shipped.Id })
        {
            var order = await _orders.ReadOrderAsync(company, orderId);
            await ShouldBeConflictAsync(await ActAsync(admin, order, Close), "sales.order_not_partially_shipped");
            await _orders.ShouldBeUnchangedAsync(company, order);
        }

        await ShouldHaveStockAsync(admin, company, bolt, onHand: 9m, reserved: 1m);
    }

    [Fact]
    public async Task BR11_BR17_an_order_with_everything_blocked_can_still_be_closed()
    {
        var company = await _orders.CreateCompanyAsync();
        var bolt = await _orders.CreateItemWithStockAsync(company, "BOLT", 10m);
        var order = await _orders.CreatePartiallyShippedOrderAsync(company, (bolt, 4m));
        using var admin = api.CreateClientFor(company.Tenant, "Admin");
        foreach (var url in new[]
        {
            $"/api/sales/customers/{company.CustomerId}", $"/api/catalog/items/{bolt}", $"/api/inventory/warehouses/{company.WarehouseId}",
        })
        {
            (await admin.PostAsync($"{url}/block", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        }

        (await ActAsync(admin, order, Close)).StatusCode.ShouldBe(HttpStatusCode.OK);

        await ShouldHaveStockAsync(admin, company, bolt, onHand: 9m, reserved: 0m);
    }

    [Fact]
    public async Task A_stale_etag_answers_412_and_a_missing_one_428()
    {
        var company = await _orders.CreateCompanyAsync();
        var bolt = await _orders.CreateItemWithStockAsync(company, "BOLT", 10m);
        var seen = await _orders.CreatePartiallyShippedOrderAsync(company, (bolt, 4m));
        using var admin = api.CreateClientFor(company.Tenant, "Admin");
        (await ShipAsync(admin, seen, (seen.Lines[0].Id, 1m))).StatusCode.ShouldBe(HttpStatusCode.Created);

        // Another shipment went out after the user looked: closing would give up less than they have seen.
        (await ActAsync(admin, seen, Close)).StatusCode.ShouldBe(HttpStatusCode.PreconditionFailed);
        (await SendAsync(admin, HttpMethod.Post, $"{OrdersUrl}/{seen.Id}/{Close}", null, null)).StatusCode.ShouldBe(HttpStatusCode.PreconditionRequired);

        await ShouldHaveStockAsync(admin, company, bolt, onHand: 8m, reserved: 2m);
    }

    [Fact]
    public async Task BR16_a_shipment_and_a_closing_at_the_same_moment_let_exactly_one_through()
    {
        var company = await _orders.CreateCompanyAsync();
        var bolt = await _orders.CreateItemWithStockAsync(company, "BOLT", 100m);
        var order = await _orders.CreatePartiallyShippedOrderAsync(company, (bolt, 5m));

        var responses = await Task.WhenAll(Enumerable.Range(0, 10).Select(async i =>
        {
            using var client = api.CreateClientFor(company.Tenant, "Admin");
            var response = i % 2 == 0 ? await ActAsync(client, order, Close) : await ShipAsync(client, order, (order.Lines[0].Id, 4m));
            return response.StatusCode;
        }));

        responses.Count(status => status is HttpStatusCode.OK or HttpStatusCode.Created).ShouldBe(1);
        responses.Count(status => status == HttpStatusCode.PreconditionFailed).ShouldBe(9);
        var line = (await _orders.ReadOrderAsync(company, order.Id)).Lines.ShouldHaveSingleItem();
        (line.QuantityShipped + line.QuantityClosed).ShouldBe(5m);
        using var admin = api.CreateClientFor(company.Tenant, "Admin");
        await ShouldHaveStockAsync(admin, company, bolt, onHand: 100m - line.QuantityShipped, reserved: 0m);
        await _orders.ReservationsShouldReconcileAsync(company.Tenant);
        await _stock.ShouldReconcileAsync(company.Tenant);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BR16_the_second_of_a_shipment_and_a_closing_waits_for_the_first_and_answers_412(bool closingIsFirst)
    {
        var company = await _orders.CreateCompanyAsync();
        var bolt = await _orders.CreateItemWithStockAsync(company, "BOLT", 10m);
        var order = await _orders.CreatePartiallyShippedOrderAsync(company, (bolt, 5m));
        using var admin = api.CreateClientFor(company.Tenant, "Admin");
        Task<HttpResponseMessage> CloseAsync() => ActAsync(admin, order, Close);
        Task<HttpResponseMessage> ShipRestAsync() => ShipAsync(admin, order, (order.Lines[0].Id, 4m));

        // Holding the balance stops the first request at its last step, after it has written the order.
        await using var balance = await _orders.OpenTransactionAsync(
            "SELECT 1 FROM inventory.inventory_balances WHERE item_id = @id AND tenant_id = @tenant FOR UPDATE", bolt, company.Tenant);
        var first = closingIsFirst ? CloseAsync() : ShipRestAsync();
        var firstPid = await _orders.WaitUntilBlockedByAsync(balance.Connection.ProcessID, first);
        firstPid.ShouldNotBeNull("the first request should be waiting for the balance");
        var second = closingIsFirst ? ShipRestAsync() : CloseAsync();
        (await _orders.WaitUntilBlockedByAsync(firstPid.Value, second)).ShouldNotBeNull("the second request should be waiting for the first");
        await balance.RollbackAsync(Ct);

        (await first).IsSuccessStatusCode.ShouldBeTrue();
        (await second).StatusCode.ShouldBe(HttpStatusCode.PreconditionFailed);
        await ShouldHaveStockAsync(admin, company, bolt, onHand: closingIsFirst ? 9m : 5m, reserved: 0m);
    }

    [Theory]
    [InlineData("Warehouse")]
    [InlineData("Finance")]
    public async Task Roles_without_orders_write_cannot_close(string role)
    {
        var company = await _orders.CreateCompanyAsync();
        var bolt = await _orders.CreateItemWithStockAsync(company, "BOLT", 10m);
        var order = await _orders.CreatePartiallyShippedOrderAsync(company, (bolt, 4m));
        using var client = api.CreateClientFor(company.Tenant, role);

        (await ActAsync(client, order, Close)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);

        await _orders.ShouldBeUnchangedAsync(company, order);
    }

    [Fact]
    public async Task BR13_another_tenants_order_cannot_be_closed()
    {
        var company = await _orders.CreateCompanyAsync();
        var bolt = await _orders.CreateItemWithStockAsync(company, "BOLT", 10m);
        var order = await _orders.CreatePartiallyShippedOrderAsync(company, (bolt, 4m));
        using var intruder = api.CreateClientFor(Guid.NewGuid(), "Admin");

        (await ActAsync(intruder, order, Close)).StatusCode.ShouldBe(HttpStatusCode.NotFound);

        // An unknown route answers 404 too; the owner's own request shows that this one exists.
        await _orders.ShouldBeUnchangedAsync(company, order);
        using var owner = api.CreateClientFor(company.Tenant, "Admin");
        (await ActAsync(owner, order, Close)).StatusCode.ShouldBe(HttpStatusCode.OK);
    }
}
