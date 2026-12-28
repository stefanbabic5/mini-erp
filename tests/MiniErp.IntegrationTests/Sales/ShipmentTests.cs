using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using MiniErp.IntegrationTests.Inventory;
using MiniErp.Inventory.Contracts;
using MiniErp.Platform.Database;
using Npgsql;
using Shouldly;
using static MiniErp.IntegrationTests.Sales.SalesOrderTestData;

namespace MiniErp.IntegrationTests.Sales;

/// <summary>
/// <c>POST /api/sales/orders/{id}/shipments</c>: goods leave the warehouse. The posted shipment, the order,
/// the ledger, the balance and the reservation change in one transaction (specification §5, ADR-0013).
/// Every test uses a fresh tenant.
/// </summary>
public class ShipmentTests(ApiFactory api)
{
    private readonly StockTestData _stock = new(api);

    private readonly SalesOrderTestData _orders = new(api);

    private sealed record Shipment(
        Guid Id, string No, Guid SalesOrderId, string SalesOrderNo, Guid CustomerId, string CustomerName, string CustomerTaxId,
        string CustomerAddress, string CustomerPostalCode, string CustomerCity, Guid WarehouseId, DateTimeOffset PostedAt, string PostedBy, ShipmentLine[] Lines);

    private sealed record ShipmentLine(int LineNo, Guid SalesOrderLineId, Guid ItemId, string Sku, string ItemName, decimal Quantity);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Shipping_everything_posts_a_shipment_and_takes_the_stock_out()
    {
        var company = await _orders.CreateCompanyAsync();
        var bolt = await _orders.CreateItemWithStockAsync(company, "BOLT", 10m);
        var nut = await _orders.CreateItemWithStockAsync(company, "NUT", 5m);
        var order = await _orders.CreateReleasedOrderAsync(company, (bolt, 4m), (nut, 5m));
        using var warehouse = api.CreateClientFor(company.Tenant, "Warehouse");

        var response = await ShipAsync(warehouse, order, (order.Lines[0].Id, 4m), (order.Lines[1].Id, 5m));

        response.StatusCode.ShouldBe(HttpStatusCode.Created);
        var shipment = (await response.Content.ReadFromJsonAsync<Shipment>(Ct))!;
        shipment.No.ShouldBe("SHIP-00001");
        shipment.SalesOrderId.ShouldBe(order.Id);
        shipment.SalesOrderNo.ShouldBe("SO-00001");
        shipment.CustomerId.ShouldBe(company.CustomerId);
        (shipment.CustomerName, shipment.CustomerTaxId, shipment.CustomerAddress, shipment.CustomerPostalCode, shipment.CustomerCity)
            .ShouldBe(("Alfa d.o.o.", "100002887", "Bulevar 1", "11000", "Beograd"));
        shipment.WarehouseId.ShouldBe(company.WarehouseId);
        shipment.PostedBy.ShouldNotBeEmpty();
        shipment.Lines.ShouldBe(
        [
            new ShipmentLine(1, order.Lines[0].Id, bolt, "BOLT", "Item", 4m),
            new ShipmentLine(2, order.Lines[1].Id, nut, "NUT", "Item", 5m),
        ]);

        // Reading it back at the address the answer gives returns the same document.
        var read = (await warehouse.GetFromJsonAsync<Shipment>(response.Headers.Location, Ct))!;
        read.No.ShouldBe(shipment.No);
        read.Lines.ShouldBe(shipment.Lines);

        var after = await _orders.ReadOrderAsync(company, order.Id);
        after.Status.ShouldBe("Shipped");
        after.ETag.ShouldNotBe(order.ETag);
        after.Lines.Select(line => line.QuantityShipped).ShouldBe([4m, 5m]);

        await ShouldHaveStockAsync(warehouse, company, bolt, onHand: 6m, reserved: 0m);
        await ShouldHaveStockAsync(warehouse, company, nut, onHand: 0m, reserved: 0m);
        (await _orders.ReservationsAsync(company.Tenant)).ShouldBeEmpty();
        (await _orders.ShipmentEntriesAsync(company.Tenant)).ShouldBe(
            [(bolt, company.WarehouseId, -4m, shipment.No), (nut, company.WarehouseId, -5m, shipment.No)], ignoreOrder: true);
        await _orders.ReservationsShouldReconcileAsync(company.Tenant);
        await _stock.ShouldReconcileAsync(company.Tenant);
    }

    [Theory]
    [InlineData("quantity_shipped = quantity + 0.001")]
    [InlineData("quantity_shipped = -0.001")]
    [InlineData("quantity_closed = -0.001")]
    [InlineData("quantity_shipped = 1, quantity_closed = quantity")]
    public async Task BR04_the_database_refuses_to_ship_and_close_more_than_was_ordered_or_less_than_nothing(string change)
    {
        var company = await _orders.CreateCompanyAsync();
        var bolt = await _orders.CreateItemWithStockAsync(company, "BOLT", 10m);
        await _orders.CreateReleasedOrderAsync(company, (bolt, 4m));

        await using var command = DataSource.CreateCommand($"UPDATE sales.sales_order_lines SET {change} WHERE tenant_id = @tenant");
        command.Parameters.AddWithValue("tenant", company.Tenant);

        (await Should.ThrowAsync<PostgresException>(() => command.ExecuteNonQueryAsync(Ct))).SqlState.ShouldBe(PostgresErrorCodes.CheckViolation);
    }

    [Fact]
    public async Task The_database_refuses_to_delete_an_order_line_that_has_been_shipped()
    {
        var company = await _orders.CreateCompanyAsync();
        var bolt = await _orders.CreateItemWithStockAsync(company, "BOLT", 10m);
        var order = await _orders.CreateReleasedOrderAsync(company, (bolt, 4m));
        using var warehouse = api.CreateClientFor(company.Tenant, "Warehouse");
        (await ShipAsync(warehouse, order, (order.Lines[0].Id, 4m))).StatusCode.ShouldBe(HttpStatusCode.Created);

        await using var command = DataSource.CreateCommand("DELETE FROM sales.sales_order_lines WHERE tenant_id = @tenant");
        command.Parameters.AddWithValue("tenant", company.Tenant);

        var error = await Should.ThrowAsync<PostgresException>(() => command.ExecuteNonQueryAsync(Ct));
        new[] { PostgresErrorCodes.ForeignKeyViolation, PostgresErrorCodes.RestrictViolation }.ShouldContain(error.SqlState);
    }

    [Fact]
    public async Task BR16_a_partial_shipment_keeps_the_rest_reserved_until_it_is_shipped()
    {
        var company = await _orders.CreateCompanyAsync();
        var bolt = await _orders.CreateItemWithStockAsync(company, "BOLT", 10m);
        var nut = await _orders.CreateItemWithStockAsync(company, "NUT", 5m);
        var order = await _orders.CreateReleasedOrderAsync(company, (bolt, 4m), (nut, 5m));
        using var warehouse = api.CreateClientFor(company.Tenant, "Warehouse");

        var first = await ShipAsync(warehouse, order, (order.Lines[0].Id, 1.5m));

        first.StatusCode.ShouldBe(HttpStatusCode.Created);
        (await first.Content.ReadFromJsonAsync<Shipment>(Ct))!.Lines.ShouldHaveSingleItem().Quantity.ShouldBe(1.5m);
        var partly = await _orders.ReadOrderAsync(company, order.Id);
        partly.Status.ShouldBe("PartiallyShipped");
        partly.Lines.Select(line => (line.QuantityShipped, line.QuantityOutstanding)).ShouldBe([(1.5m, 2.5m), (0m, 5m)]);
        await ShouldHaveStockAsync(warehouse, company, bolt, onHand: 8.5m, reserved: 2.5m);
        await ShouldHaveStockAsync(warehouse, company, nut, onHand: 5m, reserved: 5m);
        (await _orders.ReservationsAsync(company.Tenant)).Select(r => (r.LineId, r.Quantity)).ShouldBe(
            [(order.Lines[0].Id, 2.5m), (order.Lines[1].Id, 5m)], ignoreOrder: true);

        // One line finished, the other not: still partially shipped.
        (await ShipAsync(warehouse, partly, (order.Lines[0].Id, 2.5m))).StatusCode.ShouldBe(HttpStatusCode.Created);
        var almost = await _orders.ReadOrderAsync(company, order.Id);
        almost.Status.ShouldBe("PartiallyShipped");

        var last = await ShipAsync(warehouse, almost, (order.Lines[1].Id, 5m));

        (await last.Content.ReadFromJsonAsync<Shipment>(Ct))!.No.ShouldBe("SHIP-00003");
        (await _orders.ReadOrderAsync(company, order.Id)).Status.ShouldBe("Shipped");
        await ShouldHaveStockAsync(warehouse, company, bolt, onHand: 6m, reserved: 0m);
        (await _orders.ReservationsAsync(company.Tenant)).ShouldBeEmpty();
        await _stock.ShouldReconcileAsync(company.Tenant);
    }

    [Fact]
    public async Task BR04_more_than_is_outstanding_answers_409_and_ships_nothing()
    {
        var company = await _orders.CreateCompanyAsync();
        var bolt = await _orders.CreateItemWithStockAsync(company, "BOLT", 100m);
        var nut = await _orders.CreateItemWithStockAsync(company, "NUT", 100m);
        var order = await _orders.CreateReleasedOrderAsync(company, (bolt, 4m), (nut, 5m));
        using var warehouse = api.CreateClientFor(company.Tenant, "Warehouse");
        (await ShipAsync(warehouse, order, (order.Lines[0].Id, 3m))).StatusCode.ShouldBe(HttpStatusCode.Created);
        var partly = await _orders.ReadOrderAsync(company, order.Id);

        // There is plenty in the warehouse; the order line is what limits the shipment.
        var response = await ShipAsync(warehouse, partly, (order.Lines[0].Id, 1.001m), (order.Lines[1].Id, 5m));

        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        problem.GetProperty("code").GetString().ShouldBe("sales.quantity_exceeds_outstanding");
        var line = problem.GetProperty("lines").EnumerateArray().ShouldHaveSingleItem();
        line.GetProperty("salesOrderLineId").GetGuid().ShouldBe(order.Lines[0].Id);
        line.GetProperty("itemId").GetGuid().ShouldBe(bolt);
        line.GetProperty("outstanding").GetDecimal().ShouldBe(1m);
        line.GetProperty("requested").GetDecimal().ShouldBe(1.001m);
        await _orders.ShouldBeUnchangedAsync(company, partly);
        await ShouldHaveStockAsync(warehouse, company, nut, onHand: 100m, reserved: 5m);
    }

    [Fact]
    public async Task Only_a_released_or_partially_shipped_order_can_be_shipped()
    {
        var company = await _orders.CreateCompanyAsync();
        var bolt = await _orders.CreateItemWithStockAsync(company, "BOLT", 10m);
        using var admin = api.CreateClientFor(company.Tenant, "Admin");
        var (draftId, _) = await _orders.CreateOrderAsync(company, (bolt, 1m));
        var cancelled = await _orders.CreateReleasedOrderAsync(company, (bolt, 1m));
        (await ActAsync(admin, cancelled, "cancel")).StatusCode.ShouldBe(HttpStatusCode.OK);
        var shipped = await _orders.CreateReleasedOrderAsync(company, (bolt, 1m));
        (await ShipAsync(admin, shipped, (shipped.Lines[0].Id, 1m))).StatusCode.ShouldBe(HttpStatusCode.Created);

        foreach (var orderId in new[] { draftId, cancelled.Id, shipped.Id })
        {
            var order = await _orders.ReadOrderAsync(company, orderId);
            await ShouldBeConflictAsync(await ShipAsync(admin, order, (order.Lines[0].Id, 1m)), "sales.order_cannot_be_shipped");
            await _orders.ShouldBeUnchangedAsync(company, order);
        }

        await ShouldHaveStockAsync(admin, company, bolt, onHand: 9m, reserved: 0m);
    }

    [Theory]
    [InlineData(1, "PartiallyShipped")]
    [InlineData(4, "Shipped")]
    public async Task BR07_an_order_with_something_shipped_cannot_be_changed_reopened_or_cancelled(int quantity, string status)
    {
        var company = await _orders.CreateCompanyAsync();
        var bolt = await _orders.CreateItemWithStockAsync(company, "BOLT", 10m);
        var released = await _orders.CreateReleasedOrderAsync(company, (bolt, 4m));
        using var admin = api.CreateClientFor(company.Tenant, "Admin");
        (await ShipAsync(admin, released, (released.Lines[0].Id, quantity))).StatusCode.ShouldBe(HttpStatusCode.Created);
        var order = await _orders.ReadOrderAsync(company, released.Id);
        order.Status.ShouldBe(status);

        await ShouldBeConflictAsync(await ActAsync(admin, order, "reopen"), "sales.order_not_released");
        await ShouldBeConflictAsync(await ActAsync(admin, order, "cancel"), "sales.order_cannot_be_cancelled");
        await ShouldBeConflictAsync(await ActAsync(admin, order, "release"), "sales.order_not_draft");
        await ShouldBeConflictAsync(
            await SendAsync(admin, HttpMethod.Delete, $"{OrdersUrl}/{order.Id}/lines/{order.Lines[0].Id}", order.ETag, null), "sales.order_not_draft");

        await _orders.ShouldBeUnchangedAsync(company, order);
        await ShouldHaveStockAsync(admin, company, bolt, onHand: 10m - quantity, reserved: 4m - quantity);
    }

    [Fact]
    public async Task BR11_an_order_of_a_blocked_customer_is_shipped_only_after_unblocking()
    {
        var company = await _orders.CreateCompanyAsync();
        var bolt = await _orders.CreateItemWithStockAsync(company, "BOLT", 10m);
        var order = await _orders.CreateReleasedOrderAsync(company, (bolt, 4m));
        using var admin = api.CreateClientFor(company.Tenant, "Admin");
        var customerUrl = $"/api/sales/customers/{company.CustomerId}";
        (await admin.PostAsync($"{customerUrl}/block", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        await ShouldBeConflictAsync(await ShipAsync(admin, order, (order.Lines[0].Id, 4m)), "sales.customer_blocked");

        await _orders.ShouldBeUnchangedAsync(company, order);
        await ShouldHaveStockAsync(admin, company, bolt, onHand: 10m, reserved: 4m);
        (await admin.PostAsync($"{customerUrl}/unblock", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await ShipAsync(admin, order, (order.Lines[0].Id, 4m))).StatusCode.ShouldBe(HttpStatusCode.Created);
    }

    [Fact]
    public async Task BR11_a_shipment_waits_for_a_block_of_the_customer_in_progress_and_then_refuses()
    {
        var company = await _orders.CreateCompanyAsync();
        var bolt = await _orders.CreateItemWithStockAsync(company, "BOLT", 10m);
        var order = await _orders.CreateReleasedOrderAsync(company, (bolt, 4m));
        using var admin = api.CreateClientFor(company.Tenant, "Admin");

        // The block has changed the row but has not committed yet.
        await using var block = await _orders.OpenTransactionAsync(
            "UPDATE sales.customers SET is_blocked = true WHERE id = @id AND tenant_id = @tenant", company.CustomerId, company.Tenant);
        var shipment = ShipAsync(admin, order, (order.Lines[0].Id, 4m));
        (await _orders.WaitUntilBlockedByAsync(block.Connection.ProcessID, shipment)).ShouldNotBeNull("the shipment should be waiting for the block");
        await block.CommitAsync(Ct);

        await ShouldBeConflictAsync(await shipment, "sales.customer_blocked");
        await _orders.ShouldBeUnchangedAsync(company, order);
    }

    [Fact]
    public async Task BR11_a_block_of_the_customer_waits_for_a_shipment_in_progress()
    {
        var company = await _orders.CreateCompanyAsync();
        var bolt = await _orders.CreateItemWithStockAsync(company, "BOLT", 10m);
        var order = await _orders.CreateReleasedOrderAsync(company, (bolt, 4m));
        using var admin = api.CreateClientFor(company.Tenant, "Admin");

        // Holding the balance stops the shipment at its last step, after it has checked the customer.
        await using var balance = await _orders.OpenTransactionAsync(
            "SELECT 1 FROM inventory.inventory_balances WHERE item_id = @id AND tenant_id = @tenant FOR UPDATE", bolt, company.Tenant);
        var shipment = ShipAsync(admin, order, (order.Lines[0].Id, 4m));
        var shipmentPid = await _orders.WaitUntilBlockedByAsync(balance.Connection.ProcessID, shipment);
        shipmentPid.ShouldNotBeNull("the shipment should be waiting for the balance");

        var block = admin.PostAsync($"/api/sales/customers/{company.CustomerId}/block", null, Ct);
        (await _orders.WaitUntilBlockedByAsync(shipmentPid.Value, block)).ShouldNotBeNull("the block should be waiting for the shipment");
        await balance.RollbackAsync(Ct);

        (await shipment).StatusCode.ShouldBe(HttpStatusCode.Created);
        (await block).StatusCode.ShouldBe(HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task BR11_BR17_a_blocked_item_or_warehouse_does_not_stop_a_shipment()
    {
        var company = await _orders.CreateCompanyAsync();
        var bolt = await _orders.CreateItemWithStockAsync(company, "BOLT", 10m);
        var order = await _orders.CreateReleasedOrderAsync(company, (bolt, 4m));
        using var admin = api.CreateClientFor(company.Tenant, "Admin");
        (await admin.PostAsync($"/api/catalog/items/{bolt}/block", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        await _stock.SetWarehouseBlockedAsync(company.Tenant, company.WarehouseId, blocked: true);

        (await ShipAsync(admin, order, (order.Lines[0].Id, 4m))).StatusCode.ShouldBe(HttpStatusCode.Created);

        await ShouldHaveStockAsync(admin, company, bolt, onHand: 6m, reserved: 0m);
    }

    [Fact]
    public async Task BR08_a_shipment_keeps_its_copies_when_the_customer_and_the_item_change()
    {
        var company = await _orders.CreateCompanyAsync();
        var bolt = await _orders.CreateItemWithStockAsync(company, "BOLT", 10m);
        var order = await _orders.CreateReleasedOrderAsync(company, (bolt, 4m));
        using var admin = api.CreateClientFor(company.Tenant, "Admin");
        var posted = await ShipAsync(admin, order, (order.Lines[0].Id, 4m));
        var before = await admin.GetStringAsync(posted.Headers.Location, Ct);

        await ChangeAsync(admin, $"/api/sales/customers/{company.CustomerId}",
            new { name = "New name", taxId = "100002887", registrationNo = "07023014", address = "New address", postalCode = "21000", city = "Novi Sad" });
        await ChangeAsync(admin, $"/api/catalog/items/{bolt}", new { name = "New name", unitPrice = 2m, vatRate = "Standard", unitOfMeasureId = await Catalog.UnitOfMeasureTests.PieceAsync(admin) });

        (await admin.GetStringAsync(posted.Headers.Location, Ct)).ShouldBe(before);
    }

    [Fact]
    public async Task BR08_a_shipment_copies_the_customer_and_the_items_from_the_order_not_from_the_master_data()
    {
        var company = await _orders.CreateCompanyAsync();
        var bolt = await _orders.CreateItemWithStockAsync(company, "BOLT", 10m);
        var order = await _orders.CreateReleasedOrderAsync(company, (bolt, 4m));
        using var admin = api.CreateClientFor(company.Tenant, "Admin");
        await ChangeAsync(admin, $"/api/sales/customers/{company.CustomerId}",
            new { name = "New name", taxId = "100002887", registrationNo = "07023014", address = "New address", postalCode = "21000", city = "Novi Sad" });
        await ChangeAsync(admin, $"/api/catalog/items/{bolt}", new { name = "New name", unitPrice = 2m, vatRate = "Standard", unitOfMeasureId = await Catalog.UnitOfMeasureTests.PieceAsync(admin) });

        var response = await ShipAsync(admin, order, (order.Lines[0].Id, 4m));

        response.StatusCode.ShouldBe(HttpStatusCode.Created);
        var shipment = (await response.Content.ReadFromJsonAsync<Shipment>(Ct))!;
        (shipment.CustomerName, shipment.CustomerAddress, shipment.CustomerCity).ShouldBe(("Alfa d.o.o.", "Bulevar 1", "Beograd"));
        shipment.Lines.ShouldHaveSingleItem().ItemName.ShouldBe("Item");
    }

    public static TheoryData<string, string> InvalidShipments => new()
    {
        // LINE stands for the id of the order's line.
        { "lines", """{}""" },
        { "lines", """{ "lines": [] }""" },
        { "lines[0].salesOrderLineId", """{ "lines": [null] }""" },
        { "lines[0].salesOrderLineId", """{ "lines": [{ "quantity": 1 }] }""" },
        { "lines[0].salesOrderLineId", """{ "lines": [{ "salesOrderLineId": "00000000-0000-0000-0000-000000000000", "quantity": 1 }] }""" },
        { "lines[0].salesOrderLineId", """{ "lines": [{ "salesOrderLineId": "11111111-1111-1111-1111-111111111111", "quantity": 1 }] }""" },
        { "lines[1].salesOrderLineId", """{ "lines": [{ "salesOrderLineId": "LINE", "quantity": 1 }, { "salesOrderLineId": "LINE", "quantity": 1 }] }""" },
        { "lines[0].quantity", """{ "lines": [{ "salesOrderLineId": "LINE" }] }""" },
        { "lines[0].quantity", """{ "lines": [{ "salesOrderLineId": "LINE", "quantity": 0 }] }""" },
        { "lines[0].quantity", """{ "lines": [{ "salesOrderLineId": "LINE", "quantity": -1 }] }""" },
        { "lines[0].quantity", """{ "lines": [{ "salesOrderLineId": "LINE", "quantity": 1.0001 }] }""" },
    };

    [Theory]
    [MemberData(nameof(InvalidShipments))]
    public async Task An_invalid_shipment_answers_400_naming_the_field(string field, string body)
    {
        var company = await _orders.CreateCompanyAsync();
        var bolt = await _orders.CreateItemWithStockAsync(company, "BOLT", 10m);
        var order = await _orders.CreateReleasedOrderAsync(company, (bolt, 4m));
        using var warehouse = api.CreateClientFor(company.Tenant, "Warehouse");

        var response = await ShipAsync(
            warehouse, order.Id, order.ETag, JsonSerializer.Deserialize<JsonElement>(body.Replace("LINE", order.Lines[0].Id.ToString())));

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        problem.GetProperty("errors").TryGetProperty(field, out _).ShouldBeTrue(problem.ToString());
        await _orders.ShouldBeUnchangedAsync(company, order);
    }

    [Fact]
    public async Task A_shipment_with_more_lines_than_an_order_can_have_answers_400()
    {
        var company = await _orders.CreateCompanyAsync();
        var bolt = await _orders.CreateItemWithStockAsync(company, "BOLT", 10m);
        var order = await _orders.CreateReleasedOrderAsync(company, (bolt, 4m));
        using var warehouse = api.CreateClientFor(company.Tenant, "Warehouse");
        var lines = Enumerable.Range(0, 101).Select(_ => (Guid.NewGuid(), 1m)).ToArray();

        var response = await ShipAsync(warehouse, order, lines);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("errors").TryGetProperty("lines", out _).ShouldBeTrue();
    }

    [Fact]
    public async Task A_stale_etag_answers_412_and_a_missing_one_428()
    {
        var company = await _orders.CreateCompanyAsync();
        var bolt = await _orders.CreateItemWithStockAsync(company, "BOLT", 10m);
        var order = await _orders.CreateReleasedOrderAsync(company, (bolt, 4m));
        using var warehouse = api.CreateClientFor(company.Tenant, "Warehouse");
        (await ShipAsync(warehouse, order, (order.Lines[0].Id, 1m))).StatusCode.ShouldBe(HttpStatusCode.Created);

        // The same request again, as after a double click: it would be valid, but the order has changed.
        (await ShipAsync(warehouse, order, (order.Lines[0].Id, 1m))).StatusCode.ShouldBe(HttpStatusCode.PreconditionFailed);
        (await ShipAsync(warehouse, order.Id, null, ShipmentBody((order.Lines[0].Id, 1m)))).StatusCode.ShouldBe(HttpStatusCode.PreconditionRequired);

        await ShouldHaveStockAsync(warehouse, company, bolt, onHand: 9m, reserved: 3m);
    }

    [Fact]
    public async Task BR04_parallel_shipments_of_one_order_ship_it_once()
    {
        var company = await _orders.CreateCompanyAsync();
        var bolt = await _orders.CreateItemWithStockAsync(company, "BOLT", 100m);
        var order = await _orders.CreateReleasedOrderAsync(company, (bolt, 20m));

        // All of them together would still fit the order, so only the version of the order stops the others.
        var responses = await Task.WhenAll(Enumerable.Range(0, 10).Select(async _ =>
        {
            using var client = api.CreateClientFor(company.Tenant, "Warehouse");
            return (await ShipAsync(client, order, (order.Lines[0].Id, 2m))).StatusCode;
        }));

        responses.Count(status => status == HttpStatusCode.Created).ShouldBe(1);
        responses.Count(status => status == HttpStatusCode.PreconditionFailed).ShouldBe(9);
        using var warehouse = api.CreateClientFor(company.Tenant, "Warehouse");
        await ShouldHaveStockAsync(warehouse, company, bolt, onHand: 98m, reserved: 18m);
        (await _orders.ShipmentEntriesAsync(company.Tenant)).ShouldHaveSingleItem().Quantity.ShouldBe(-2m);
        await _orders.ReservationsShouldReconcileAsync(company.Tenant);
    }

    [Fact]
    public async Task BR02_BR03_parallel_shipments_and_releases_of_the_same_items_keep_the_balances_exact()
    {
        const int pairs = 6;
        var company = await _orders.CreateCompanyAsync();
        var bolt = await _orders.CreateItemWithStockAsync(company, "BOLT", 1000m);
        var nut = await _orders.CreateItemWithStockAsync(company, "NUT", 1000m);

        // Lines in opposite order on every other order: changing the balances in line order could deadlock.
        var requests = new List<Func<HttpClient, Task<HttpResponseMessage>>>();
        for (var i = 0; i < pairs; i++)
        {
            (Guid, decimal)[] lines = i % 2 == 0 ? [(bolt, 3m), (nut, 1m)] : [(nut, 1m), (bolt, 3m)];
            var order = await _orders.CreateReleasedOrderAsync(company, lines);
            requests.Add(client => ShipAsync(client, order, order.Lines.Select(line => (line.Id, line.Quantity)).ToArray()));
            var draft = await _orders.CreateOrderAsync(company, lines);
            requests.Add(client => ReleaseAsync(client, draft.Id, draft.ETag));
        }

        var responses = await Task.WhenAll(requests.Select(async send =>
        {
            using var client = api.CreateClientFor(company.Tenant, "Admin");
            return (await send(client)).StatusCode;
        }));

        responses.Count(status => status == HttpStatusCode.Created).ShouldBe(pairs);
        responses.Count(status => status == HttpStatusCode.OK).ShouldBe(pairs);
        using var admin = api.CreateClientFor(company.Tenant, "Admin");
        await ShouldHaveStockAsync(admin, company, bolt, onHand: 1000m - (pairs * 3m), reserved: pairs * 3m);
        await ShouldHaveStockAsync(admin, company, nut, onHand: 1000m - pairs, reserved: pairs);
        await _orders.ReservationsShouldReconcileAsync(company.Tenant);
        await _stock.ShouldReconcileAsync(company.Tenant);
    }

    [Theory]
    [InlineData("Sales")]
    [InlineData("Finance")]
    public async Task Roles_without_shipments_write_can_read_a_shipment_but_not_post_one(string role)
    {
        var company = await _orders.CreateCompanyAsync();
        var bolt = await _orders.CreateItemWithStockAsync(company, "BOLT", 10m);
        var order = await _orders.CreateReleasedOrderAsync(company, (bolt, 4m));
        using var warehouse = api.CreateClientFor(company.Tenant, "Warehouse");
        var posted = await ShipAsync(warehouse, order, (order.Lines[0].Id, 1m));
        var partly = await _orders.ReadOrderAsync(company, order.Id);
        using var client = api.CreateClientFor(company.Tenant, role);

        (await ShipAsync(client, partly, (order.Lines[0].Id, 1m))).StatusCode.ShouldBe(HttpStatusCode.Forbidden);

        (await client.GetAsync(posted.Headers.Location, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        await _orders.ShouldBeUnchangedAsync(company, partly);
    }

    [Fact]
    public async Task BR13_another_tenants_order_and_shipment_are_not_found()
    {
        var company = await _orders.CreateCompanyAsync();
        var bolt = await _orders.CreateItemWithStockAsync(company, "BOLT", 10m);
        var order = await _orders.CreateReleasedOrderAsync(company, (bolt, 4m));
        using var owner = api.CreateClientFor(company.Tenant, "Admin");
        var posted = await ShipAsync(owner, order, (order.Lines[0].Id, 1m));
        var partly = await _orders.ReadOrderAsync(company, order.Id);
        using var intruder = api.CreateClientFor(Guid.NewGuid(), "Admin");

        var refused = await ShipAsync(intruder, partly, (order.Lines[0].Id, 1m));

        // An unknown route answers 404 too; the owner's requests here show that both exist.
        refused.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await intruder.GetAsync(posted.Headers.Location, Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await owner.GetAsync(posted.Headers.Location, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        await _orders.ShouldBeUnchangedAsync(company, partly);
    }

    [Fact]
    public async Task BR13_another_tenants_order_line_answers_400_like_an_unknown_one()
    {
        var other = await _orders.CreateCompanyAsync();
        var theirItem = await _orders.CreateItemWithStockAsync(other, "BOLT", 10m);
        var theirs = await _orders.CreateReleasedOrderAsync(other, (theirItem, 4m));
        var company = await _orders.CreateCompanyAsync();
        var bolt = await _orders.CreateItemWithStockAsync(company, "BOLT", 10m);
        var order = await _orders.CreateReleasedOrderAsync(company, (bolt, 4m));
        using var admin = api.CreateClientFor(company.Tenant, "Admin");

        var foreign = await ShipAsync(admin, order, (theirs.Lines[0].Id, 1m));
        var unknown = await ShipAsync(admin, order, (Guid.NewGuid(), 1m));

        foreign.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        var errors = (await foreign.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("errors").ToString();
        errors.ShouldBe((await unknown.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("errors").ToString());
        await _orders.ShouldBeUnchangedAsync(other, theirs);
    }

    [Fact]
    public async Task BR04_inventory_refuses_to_ship_more_than_is_reserved()
    {
        var company = await _orders.CreateCompanyAsync();
        var bolt = await _orders.CreateItemWithStockAsync(company, "BOLT", 10m);
        var order = await _orders.CreateReleasedOrderAsync(company, (bolt, 4m));
        await using var scope = TenantScope.For(api, company.Tenant);
        var stock = scope.Get<IStockShipments>();

        // Past the check in Sales, straight to the contract: a line with too little and one with nothing reserved.
        foreach (var line in new[] { new StockShipmentLine(order.Lines[0].Id, 4.001m), new StockShipmentLine(Guid.NewGuid(), 1m) })
        {
            await Should.ThrowAsync<InvalidOperationException>(() => scope.Get<CrossModuleTransaction>().RunAsync(async () =>
            {
                await stock.PostAsync(new StockShipment("SHIP-X", DateTimeOffset.UtcNow, "test", [line]), Ct);
                return true;
            }, Ct));
        }

        using var admin = api.CreateClientFor(company.Tenant, "Admin");
        await ShouldHaveStockAsync(admin, company, bolt, onHand: 10m, reserved: 4m);
        (await _orders.ShipmentEntriesAsync(company.Tenant)).ShouldBeEmpty();
    }

    private static async Task ChangeAsync(HttpClient client, string url, object body)
    {
        var current = await client.GetAsync(url, Ct);
        (await SendAsync(client, HttpMethod.Put, url, current.Headers.ETag!.Tag, body)).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    // The tests' own SQL filters by tenant itself, because raw SQL bypasses the tenant filter (ADR-0003).
    private NpgsqlDataSource DataSource => api.Services.GetRequiredService<NpgsqlDataSource>();
}
