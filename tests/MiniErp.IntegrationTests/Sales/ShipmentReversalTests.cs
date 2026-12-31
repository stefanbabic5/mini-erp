using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using MiniErp.IntegrationTests.Inventory;
using MiniErp.IntegrationTests.Invoicing;
using Npgsql;
using Shouldly;
using static MiniErp.IntegrationTests.Sales.SalesOrderTestData;

namespace MiniErp.IntegrationTests.Sales;

/// <summary>
/// <c>POST /api/sales/shipments/{id}/reversals</c>: goods of a posted shipment come back (BR-35, ADR-0027). Every test
/// uses fresh tenants.
/// </summary>
public class ShipmentReversalTests(ApiFactory api)
{
    private readonly SalesOrderTestData _orders = new(api);

    private readonly StockTestData _stock = new(api);

    private readonly InvoiceTestData _invoices = new(api);

    private sealed record ReversalLine(int LineNo, int ShipmentLineNo, Guid SalesOrderLineId, Guid ItemId, string Sku, string ItemName, decimal Quantity);

    private sealed record Reversal(
        Guid Id, string No, Guid ShipmentId, string ShipmentNo, Guid SalesOrderId, string SalesOrderNo, Guid WarehouseId,
        string Reason, DateTimeOffset PostedAt, string PostedBy, ReversalLine[] Lines);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Url(Guid shipmentId) => $"/api/sales/shipments/{shipmentId}/reversals";

    [Fact]
    public async Task BR35_a_part_of_a_shipment_comes_back_and_is_reserved_for_the_order_again()
    {
        var company = await _orders.CreateCompanyAsync();
        var bolt = await _orders.CreateItemWithStockAsync(company, "BOLT", 10m);
        var order = await _orders.CreateReleasedOrderAsync(company, (bolt, 6m));
        var shipmentId = await ShipOkAsync(company, order, 6m);
        using var warehouse = api.CreateClientFor(company.Tenant, "Warehouse");

        var response = await ReverseAsync(company, order.Id, shipmentId, 2.5m);

        response.StatusCode.ShouldBe(HttpStatusCode.Created);
        var reversal = (await response.Content.ReadFromJsonAsync<Reversal>(Ct))!;
        (reversal.No, reversal.ShipmentId, reversal.ShipmentNo, reversal.SalesOrderId, reversal.SalesOrderNo, reversal.WarehouseId, reversal.Reason)
            .ShouldBe(("SHIPR-00001", shipmentId, "SHIP-00001", order.Id, "SO-00001", company.WarehouseId, "Returned"));
        reversal.PostedBy.ShouldNotBeNullOrEmpty();
        reversal.Lines.ShouldBe([new ReversalLine(1, 1, order.Lines[0].Id, bolt, "BOLT", "Item", 2.5m)]);
        var read = (await warehouse.GetFromJsonAsync<Reversal>(response.Headers.Location, Ct))!;
        (read.Id, read.No, read.Lines.Single()).ShouldBe((reversal.Id, reversal.No, reversal.Lines.Single()));

        await ShouldHaveStockAsync(warehouse, company, bolt, onHand: 6.5m, reserved: 2.5m);
        (await _orders.ReservationsAsync(company.Tenant)).ShouldBe([(order.Lines[0].Id, bolt, company.WarehouseId, 2.5m)]);
        (await ReversalEntriesAsync(company.Tenant)).ShouldBe([(bolt, 2.5m, "SHIPR-00001")]);
        var now = await _orders.ReadOrderAsync(company, order.Id);
        now.Status.ShouldBe("PartiallyShipped");
        (now.Lines[0].QuantityShipped, now.Lines[0].QuantityClosed, now.Lines[0].QuantityOutstanding).ShouldBe((3.5m, 0m, 2.5m));
        (await QuantitiesAsync(warehouse, shipmentId)).ShouldBe([(6m, 2.5m)]);
        await ShouldReconcileAsync(company);
    }

    /// <summary>Two shipments and a rest that is still reserved: the returned quantity is added to the same reservation, and can be shipped again.</summary>
    [Fact]
    public async Task BR16_BR35_what_came_back_joins_the_back_order_and_is_shipped_again()
    {
        var company = await _orders.CreateCompanyAsync();
        var bolt = await _orders.CreateItemWithStockAsync(company, "BOLT", 10m);
        var order = await _orders.CreateReleasedOrderAsync(company, (bolt, 10m));
        var shipmentId = await ShipOkAsync(company, order, 6m);

        (await ReverseAsync(company, order.Id, shipmentId, 1m)).StatusCode.ShouldBe(HttpStatusCode.Created);

        (await _orders.ReservationsAsync(company.Tenant)).ShouldHaveSingleItem().Quantity.ShouldBe(5m);
        await ShipOkAsync(company, await _orders.ReadOrderAsync(company, order.Id), 5m);
        (await _orders.ReadOrderAsync(company, order.Id)).Status.ShouldBe("Shipped");
        using var warehouse = api.CreateClientFor(company.Tenant, "Warehouse");
        await ShouldHaveStockAsync(warehouse, company, bolt, onHand: 0m, reserved: 0m);
        await ShouldReconcileAsync(company);
    }

    /// <summary>Nobody waits for the rest any more, so what comes back is free for other orders.</summary>
    [Fact]
    public async Task BR16_BR35_what_comes_back_after_the_remainder_was_closed_is_closed_too()
    {
        var company = await _orders.CreateCompanyAsync();
        var bolt = await _orders.CreateItemWithStockAsync(company, "BOLT", 10m);
        var nut = await _orders.CreateItemWithStockAsync(company, "NUT", 10m);
        var order = await _orders.CreateReleasedOrderAsync(company, (bolt, 6m), (nut, 2m));
        using var admin = api.CreateClientFor(company.Tenant, "Admin");
        var bolts = order.Lines.Single(line => line.ItemId == bolt);
        var nuts = order.Lines.Single(line => line.ItemId == nut);
        // The nuts are shipped whole, so nothing of their line was closed: the order decides, not the line.
        var shipmentId = await IdAsync(await ShipAsync(admin, order, (bolts.Id, 4m), (nuts.Id, 2m)));
        (await ActAsync(admin, await _orders.ReadOrderAsync(company, order.Id), "close-remainder")).StatusCode.ShouldBe(HttpStatusCode.OK);

        (await ReverseAsync(company, order.Id, shipmentId, (1, 1m), (2, 2m))).StatusCode.ShouldBe(HttpStatusCode.Created);

        var now = await _orders.ReadOrderAsync(company, order.Id);
        now.Status.ShouldBe("Shipped");
        now.Lines.OrderBy(line => line.Quantity).Select(line => (line.QuantityShipped, line.QuantityClosed, line.QuantityOutstanding))
            .ShouldBe([(0m, 2m, 0m), (3m, 3m, 0m)]);
        await ShouldHaveStockAsync(admin, company, bolt, onHand: 7m, reserved: 0m);
        await ShouldHaveStockAsync(admin, company, nut, onHand: 10m, reserved: 0m);

        // The rest too: nothing is delivered and nobody waits for anything, so the order has ended without a shipment.
        (await ReverseAsync(company, order.Id, shipmentId, 3m)).StatusCode.ShouldBe(HttpStatusCode.Created);
        (await _orders.ReadOrderAsync(company, order.Id)).Status.ShouldBe("Cancelled");
        await ShouldReconcileAsync(company);
    }

    /// <summary>As if it had never been shipped: it can be cancelled, or reopened and changed. Only its shipped line stays, because the shipment names it.</summary>
    [Fact]
    public async Task BR07_BR35_an_order_whose_goods_all_came_back_is_released_again()
    {
        var company = await _orders.CreateCompanyAsync();
        var bolt = await _orders.CreateItemWithStockAsync(company, "BOLT", 10m);
        var order = await _orders.CreateReleasedOrderAsync(company, (bolt, 4m));
        var shipmentId = await ShipOkAsync(company, order, 4m);
        using var admin = api.CreateClientFor(company.Tenant, "Admin");

        (await ReverseAsync(company, order.Id, shipmentId, 4m)).StatusCode.ShouldBe(HttpStatusCode.Created);

        var released = await _orders.ReadOrderAsync(company, order.Id);
        released.Status.ShouldBe("Released");
        (await ActAsync(admin, released, "reopen")).StatusCode.ShouldBe(HttpStatusCode.OK);
        var draft = await _orders.ReadOrderAsync(company, order.Id);
        var lineUrl = $"{OrdersUrl}/{order.Id}/lines/{order.Lines[0].Id}";
        await ShouldBeConflictAsync(await SendAsync(admin, HttpMethod.Delete, lineUrl, draft.ETag, null), "sales.order_line_was_shipped");
        await _orders.ShouldBeUnchangedAsync(company, draft);
        (await SendAsync(admin, HttpMethod.Put, lineUrl, draft.ETag, new { quantity = 3m, unitPrice = 5m })).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await ActAsync(admin, await _orders.ReadOrderAsync(company, order.Id), "release")).StatusCode.ShouldBe(HttpStatusCode.OK);
        await ShouldHaveStockAsync(admin, company, bolt, onHand: 10m, reserved: 3m);
        (await ActAsync(admin, await _orders.ReadOrderAsync(company, order.Id), "cancel")).StatusCode.ShouldBe(HttpStatusCode.OK);
        await ShouldHaveStockAsync(admin, company, bolt, onHand: 10m, reserved: 0m);
        await ShouldReconcileAsync(company);
    }

    [Fact]
    public async Task BR35_no_more_comes_back_than_the_shipment_took_over_all_of_its_reversals()
    {
        var company = await _orders.CreateCompanyAsync();
        var bolt = await _orders.CreateItemWithStockAsync(company, "BOLT", 20m);
        var order = await _orders.CreateReleasedOrderAsync(company, (bolt, 10m));
        var shipmentId = await ShipOkAsync(company, order, 6m);
        await ShipOkAsync(company, await _orders.ReadOrderAsync(company, order.Id), 4m);
        (await ReverseAsync(company, order.Id, shipmentId, 4m)).StatusCode.ShouldBe(HttpStatusCode.Created);
        var before = await _orders.ReadOrderAsync(company, order.Id);

        // The order still has 6 shipped, of which only 2 are from this shipment.
        var refused = await ReverseAsync(company, order.Id, shipmentId, 2.001m);

        await ShouldBeRefusedLineAsync(refused, "sales.reversal_exceeds_shipment", (1, 2m, 2.001m));
        await _orders.ShouldBeUnchangedAsync(company, before);
        (await ReverseAsync(company, order.Id, shipmentId, 2m)).StatusCode.ShouldBe(HttpStatusCode.Created);
        await ShouldReconcileAsync(company);
    }

    /// <summary>The invoice charges the older shipment, so only the newer one can come back until a credit memo says otherwise.</summary>
    [Fact]
    public async Task BR05_BR35_an_invoiced_shipment_comes_back_only_after_a_credit_memo()
    {
        var company = await _invoices.CreateSellerAsync();
        var bolt = await _invoices.CreateItemAsync(company, "BOLT", 100m, "Standard");
        var order = await _orders.CreateReleasedOrderAsync(company, (bolt, 10m));
        var first = await ShipOkAsync(company, order, 6m);
        var second = await ShipOkAsync(company, await _orders.ReadOrderAsync(company, order.Id), 4m);
        using var finance = api.CreateClientFor(company.Tenant, "Finance");
        var invoiced = await InvoiceTestData.InvoiceAsync(finance, await _orders.ReadOrderAsync(company, order.Id), null, (order.Lines[0].Id, 5m));
        var invoiceId = await IdAsync(invoiced);
        var before = await _orders.ReadOrderAsync(company, order.Id);

        // 5 of the order are not invoiced, but only 1 of them is from the first shipment.
        await ShouldBeRefusedLineAsync(await ReverseAsync(company, order.Id, first, 2m), "sales.shipment_is_invoiced", (1, 1m, 2m));
        await _orders.ShouldBeUnchangedAsync(company, before);
        (await ReverseAsync(company, order.Id, second, 4m)).StatusCode.ShouldBe(HttpStatusCode.Created);
        (await ReverseAsync(company, order.Id, first, 1m)).StatusCode.ShouldBe(HttpStatusCode.Created);
        await ShouldBeRefusedLineAsync(await ReverseAsync(company, order.Id, first, 1m), "sales.shipment_is_invoiced", (1, 0m, 1m));

        await CreditAsync(company, order.Id, invoiceId, 3m);

        await ShouldBeRefusedLineAsync(await ReverseAsync(company, order.Id, first, 4m), "sales.shipment_is_invoiced", (1, 3m, 4m));
        (await ReverseAsync(company, order.Id, first, 3m)).StatusCode.ShouldBe(HttpStatusCode.Created);
        (await _orders.ReadOrderAsync(company, order.Id)).Lines[0].QuantityShipped.ShouldBe(2m);
        await ShouldReconcileAsync(company);
    }

    /// <summary>Goods that came back are not charged: the next invoice takes them from the shipment that is still delivered.</summary>
    [Fact]
    public async Task BR05_BR35_an_invoice_does_not_charge_what_came_back()
    {
        var company = await _invoices.CreateSellerAsync();
        var bolt = await _invoices.CreateItemAsync(company, "BOLT", 100m, "Standard");
        var order = await _orders.CreateReleasedOrderAsync(company, (bolt, 10m));
        var first = await ShipOkAsync(company, order, 6m);
        await ShipOkAsync(company, await _orders.ReadOrderAsync(company, order.Id), 4m);
        (await ReverseAsync(company, order.Id, first, 5m)).StatusCode.ShouldBe(HttpStatusCode.Created);
        using var finance = api.CreateClientFor(company.Tenant, "Finance");
        var now = await _orders.ReadOrderAsync(company, order.Id);

        await ShouldBeConflictAsync(await InvoiceTestData.InvoiceAsync(finance, now, null, (order.Lines[0].Id, 5.001m)), "invoicing.quantity_exceeds_shipped");
        var invoiced = await InvoiceTestData.InvoiceAsync(finance, now, null, (order.Lines[0].Id, 5m));

        invoiced.StatusCode.ShouldBe(HttpStatusCode.Created);
        (await invoiced.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("lines")[0].GetProperty("shipments").EnumerateArray()
            .Select(shipment => (shipment.GetProperty("shipmentNo").GetString(), shipment.GetProperty("quantity").GetDecimal()))
            .ShouldBe([("SHIP-00001", 1m), ("SHIP-00002", 4m)]);
    }

    /// <summary>The old invoice still counts at SEF, so what was shipped instead of the returned goods waits for its correction. Goods shipped on top do not.</summary>
    [Theory]
    [InlineData(10)]
    [InlineData(4)]
    public async Task BR34_BR35_goods_shipped_instead_of_returned_ones_are_invoiced_only_when_SEF_has_the_correction(int returned)
    {
        var company = await _invoices.CreateSellerAsync();
        var bolt = await _invoices.CreateItemAsync(company, "BOLT", 100m, "Standard");
        var order = await _orders.CreateReleasedOrderAsync(company, (bolt, 15m));
        var first = await ShipOkAsync(company, order, 10m);
        using var finance = api.CreateClientFor(company.Tenant, "Finance");
        var invoiceId = await IdAsync(await InvoiceTestData.InvoiceAsync(finance, await _orders.ReadOrderAsync(company, order.Id), null, (order.Lines[0].Id, 10m)));
        await CreditAsync(company, order.Id, invoiceId, returned);
        (await ReverseAsync(company, order.Id, first, returned)).StatusCode.ShouldBe(HttpStatusCode.Created);
        await ShipOkAsync(company, await _orders.ReadOrderAsync(company, order.Id), returned + 5m);
        var now = await _orders.ReadOrderAsync(company, order.Id);

        var refused = await InvoiceTestData.InvoiceAsync(finance, now, null, (order.Lines[0].Id, 5.001m));

        refused.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        var problem = await refused.Content.ReadFromJsonAsync<JsonElement>(Ct);
        problem.GetProperty("code").GetString().ShouldBe("invoicing.correction_not_confirmed");
        problem.GetProperty("lines")[0].GetProperty("quantity").GetDecimal().ShouldBe(5m);
        (await InvoiceTestData.InvoiceAsync(finance, now, null, (order.Lines[0].Id, 5m))).StatusCode.ShouldBe(HttpStatusCode.Created);

        await _invoices.ExecuteAsOwnerAsync(
            "UPDATE invoicing.e_invoice_submissions SET status = CASE kind WHEN 'Cancellation' THEN 'Cancelled' ELSE 'Sent' END WHERE credit_memo_id IS NOT NULL AND invoice_id = @id AND tenant_id = @tenant",
            invoiceId, company);
        (await InvoiceTestData.InvoiceAsync(finance, await _orders.ReadOrderAsync(company, order.Id), null, (order.Lines[0].Id, returned))).StatusCode.ShouldBe(HttpStatusCode.Created);
    }

    /// <summary>
    /// The replacement is invoiced, and only then the buyer rejects the credit note: SEF charges 14 of the 15 that are
    /// delivered. Until a person settles the case, no more than the difference is invoiced.
    /// </summary>
    [Fact]
    public async Task BR34_BR35_after_a_late_rejection_new_goods_wait_until_the_case_is_settled()
    {
        var company = await _invoices.CreateSellerAsync();
        var bolt = await _invoices.CreateItemAsync(company, "BOLT", 100m, "Standard");
        var order = await _orders.CreateReleasedOrderAsync(company, (bolt, 15m));
        var first = await ShipOkAsync(company, order, 10m);
        using var finance = api.CreateClientFor(company.Tenant, "Finance");
        var invoiceId = await IdAsync(await InvoiceTestData.InvoiceAsync(finance, await _orders.ReadOrderAsync(company, order.Id), null, (order.Lines[0].Id, 10m)));
        var creditMemoId = await CreditAsync(company, order.Id, invoiceId, 4m);
        const string setStatus = "UPDATE invoicing.e_invoice_submissions SET status = '{0}' WHERE credit_memo_id = @id AND tenant_id = @tenant";
        await _invoices.ExecuteAsOwnerAsync(string.Format(setStatus, "Sent"), creditMemoId, company);
        (await ReverseAsync(company, order.Id, first, 4m)).StatusCode.ShouldBe(HttpStatusCode.Created);
        await ShipOkAsync(company, await _orders.ReadOrderAsync(company, order.Id), 4m);
        (await InvoiceTestData.InvoiceAsync(finance, await _orders.ReadOrderAsync(company, order.Id), null, (order.Lines[0].Id, 4m))).StatusCode.ShouldBe(HttpStatusCode.Created);
        await _invoices.ExecuteAsOwnerAsync(string.Format(setStatus, "Rejected"), creditMemoId, company);
        await ShipOkAsync(company, await _orders.ReadOrderAsync(company, order.Id), 5m);
        var now = await _orders.ReadOrderAsync(company, order.Id);

        var refused = await InvoiceTestData.InvoiceAsync(finance, now, null, (order.Lines[0].Id, 5m));

        refused.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        var problem = await refused.Content.ReadFromJsonAsync<JsonElement>(Ct);
        problem.GetProperty("code").GetString().ShouldBe("invoicing.correction_not_confirmed");
        problem.GetProperty("lines")[0].GetProperty("quantity").GetDecimal().ShouldBe(1m);
        (await finance.PostAsync($"/api/invoicing/credit-memos/{creditMemoId}/e-invoice/settle", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await InvoiceTestData.InvoiceAsync(finance, now, null, (order.Lines[0].Id, 5m))).StatusCode.ShouldBe(HttpStatusCode.Created);
    }

    /// <summary>While SEF still charges 6 of the 8 that are delivered, only 2 more can be invoiced, although 4 are on no invoice here.</summary>
    [Fact]
    public async Task BR34_BR35_no_more_is_invoiced_than_what_is_delivered_beyond_the_uncorrected_invoice()
    {
        var company = await _invoices.CreateSellerAsync();
        var bolt = await _invoices.CreateItemAsync(company, "BOLT", 100m, "Standard");
        var order = await _orders.CreateReleasedOrderAsync(company, (bolt, 10m));
        var shipmentId = await ShipOkAsync(company, order, 10m);
        using var finance = api.CreateClientFor(company.Tenant, "Finance");
        var invoiceId = await IdAsync(await InvoiceTestData.InvoiceAsync(finance, await _orders.ReadOrderAsync(company, order.Id), null, (order.Lines[0].Id, 6m)));
        await CreditAsync(company, order.Id, invoiceId, 2m);
        (await ReverseAsync(company, order.Id, shipmentId, 2m)).StatusCode.ShouldBe(HttpStatusCode.Created);
        var now = await _orders.ReadOrderAsync(company, order.Id);

        await ShouldBeConflictAsync(await InvoiceTestData.InvoiceAsync(finance, now, null, (order.Lines[0].Id, 4m)), "invoicing.correction_not_confirmed");

        (await InvoiceTestData.InvoiceAsync(finance, now, null, (order.Lines[0].Id, 2m))).StatusCode.ShouldBe(HttpStatusCode.Created);
    }

    [Fact]
    public async Task A_reversal_whose_balance_would_be_too_large_answers_409_and_takes_nothing_back()
    {
        var company = await _orders.CreateCompanyAsync();
        var bolt = await _orders.CreateItemWithStockAsync(company, "BOLT", 10m);
        var order = await _orders.CreateReleasedOrderAsync(company, (bolt, 1m));
        var shipmentId = await ShipOkAsync(company, order, 1m);
        await _stock.ReceiveAsync(company.Tenant, company.WarehouseId, (bolt, 999_999_999_999_990.999m)); // with the 9 left, the largest balance
        var before = await _orders.ReadOrderAsync(company, order.Id);

        await ShouldBeConflictAsync(await ReverseAsync(company, order.Id, shipmentId, 1m), "inventory.quantity_out_of_range");

        await _orders.ShouldBeUnchangedAsync(company, before);
        (await ReversalEntriesAsync(company.Tenant)).ShouldBeEmpty();
    }

    /// <summary>The order was finished, a credit memo opened it, and with the goods back and closed everything delivered is invoiced again.</summary>
    [Fact]
    public async Task BR31_BR35_a_closed_order_is_invoiced_again_when_the_credited_goods_are_back()
    {
        var company = await _invoices.CreateSellerAsync();
        var bolt = await _invoices.CreateItemAsync(company, "BOLT", 100m, "Standard");
        var order = await _orders.CreateReleasedOrderAsync(company, (bolt, 10m));
        var shipmentId = await ShipOkAsync(company, order, 6m);
        using var admin = api.CreateClientFor(company.Tenant, "Admin");
        var invoiceId = await IdAsync(await InvoiceTestData.InvoiceAsync(admin, await _orders.ReadOrderAsync(company, order.Id), null, (order.Lines[0].Id, 6m)));
        (await ActAsync(admin, await _orders.ReadOrderAsync(company, order.Id), "close-remainder")).StatusCode.ShouldBe(HttpStatusCode.OK);
        await CreditAsync(company, order.Id, invoiceId, 2m);
        (await _orders.ReadOrderAsync(company, order.Id)).Status.ShouldBe("Shipped");

        (await ReverseAsync(company, order.Id, shipmentId, 2m)).StatusCode.ShouldBe(HttpStatusCode.Created);

        var now = await _orders.ReadOrderAsync(company, order.Id);
        now.Status.ShouldBe("Invoiced");
        (now.Lines[0].QuantityShipped, now.Lines[0].QuantityClosed).ShouldBe((4m, 6m));
    }

    [Fact]
    public async Task BR11_BR17_BR35_nothing_blocked_stops_goods_from_coming_back()
    {
        var company = await _orders.CreateCompanyAsync();
        var bolt = await _orders.CreateItemWithStockAsync(company, "BOLT", 10m);
        var order = await _orders.CreateReleasedOrderAsync(company, (bolt, 4m));
        var shipmentId = await ShipOkAsync(company, order, 4m);
        using var admin = api.CreateClientFor(company.Tenant, "Admin");
        foreach (var url in new[] { $"/api/sales/customers/{company.CustomerId}", $"/api/catalog/items/{bolt}", $"/api/inventory/warehouses/{company.WarehouseId}" })
        {
            (await admin.PostAsync($"{url}/block", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        }

        (await ReverseAsync(company, order.Id, shipmentId, 4m)).StatusCode.ShouldBe(HttpStatusCode.Created);

        await ShouldHaveStockAsync(admin, company, bolt, onHand: 10m, reserved: 4m);
    }

    public static TheoryData<string, string> InvalidReversals => new()
    {
        { "reason", """{"lines":[{"shipmentLineNo":1,"quantity":1}]}""" },
        { "reason", """{"reason":"  ","lines":[{"shipmentLineNo":1,"quantity":1}]}""" },
        { "reason", $$"""{"reason":"{{new string('x', 201)}}","lines":[{"shipmentLineNo":1,"quantity":1}]}""" },
        { "lines", """{"reason":"r"}""" },
        { "lines", """{"reason":"r","lines":[]}""" },
        { "lines", """{"reason":"r","lines":[{"shipmentLineNo":1,"quantity":1},{"shipmentLineNo":1,"quantity":1},{"shipmentLineNo":1,"quantity":1}]}""" },
        { "lines[0].shipmentLineNo", """{"reason":"r","lines":[null]}""" },
        { "lines[0].shipmentLineNo", """{"reason":"r","lines":[{"quantity":1}]}""" },
        { "lines[0].shipmentLineNo", """{"reason":"r","lines":[{"shipmentLineNo":3,"quantity":1}]}""" },
        { "lines[1].shipmentLineNo", """{"reason":"r","lines":[{"shipmentLineNo":1,"quantity":1},{"shipmentLineNo":1,"quantity":1}]}""" },
        { "lines[0].quantity", """{"reason":"r","lines":[{"shipmentLineNo":1}]}""" },
        { "lines[0].quantity", """{"reason":"r","lines":[{"shipmentLineNo":1,"quantity":0}]}""" },
        { "lines[0].quantity", """{"reason":"r","lines":[{"shipmentLineNo":1,"quantity":-1}]}""" },
        { "lines[0].quantity", """{"reason":"r","lines":[{"shipmentLineNo":1,"quantity":1.0001}]}""" },
    };

    [Theory]
    [MemberData(nameof(InvalidReversals))]
    public async Task An_invalid_reversal_answers_400_naming_the_field(string field, string body)
    {
        var company = await _orders.CreateCompanyAsync();
        var bolt = await _orders.CreateItemWithStockAsync(company, "BOLT", 10m);
        var nut = await _orders.CreateItemWithStockAsync(company, "NUT", 10m);
        var order = await _orders.CreateReleasedOrderAsync(company, (bolt, 4m), (nut, 4m));
        using var admin = api.CreateClientFor(company.Tenant, "Admin");
        var shipmentId = await IdAsync(await ShipAsync(admin, order, order.Lines.Select(line => (line.Id, line.Quantity)).ToArray()));
        var shipped = await _orders.ReadOrderAsync(company, order.Id);

        var response = await SendAsync(admin, HttpMethod.Post, Url(shipmentId), shipped.ETag, JsonSerializer.Deserialize<JsonElement>(body));

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("errors").EnumerateObject().Select(error => error.Name).ShouldContain(field);
        await _orders.ShouldBeUnchangedAsync(company, shipped);
    }

    [Fact]
    public async Task A_stale_etag_answers_412_and_a_missing_one_428()
    {
        var company = await _orders.CreateCompanyAsync();
        var bolt = await _orders.CreateItemWithStockAsync(company, "BOLT", 10m);
        var order = await _orders.CreateReleasedOrderAsync(company, (bolt, 4m));
        var shipmentId = await ShipOkAsync(company, order, 1m);
        using var admin = api.CreateClientFor(company.Tenant, "Admin");

        (await SendAsync(admin, HttpMethod.Post, Url(shipmentId), order.ETag, Body((1, 1m)))).StatusCode.ShouldBe(HttpStatusCode.PreconditionFailed);
        (await SendAsync(admin, HttpMethod.Post, Url(shipmentId), null, Body((1, 1m)))).StatusCode.ShouldBe(HttpStatusCode.PreconditionRequired);

        (await ReversalEntriesAsync(company.Tenant)).ShouldBeEmpty();
    }

    [Fact]
    public async Task BR35_parallel_reversals_of_one_shipment_bring_the_goods_back_once()
    {
        var company = await _orders.CreateCompanyAsync();
        var bolt = await _orders.CreateItemWithStockAsync(company, "BOLT", 100m);
        var order = await _orders.CreateReleasedOrderAsync(company, (bolt, 20m));
        var shipmentId = await ShipOkAsync(company, order, 20m);
        var shipped = await _orders.ReadOrderAsync(company, order.Id);

        // All of them together would still fit the shipment, so only the version of the order stops the others.
        var responses = await Task.WhenAll(Enumerable.Range(0, 10).Select(async _ =>
        {
            using var client = api.CreateClientFor(company.Tenant, "Warehouse");
            return (await SendAsync(client, HttpMethod.Post, Url(shipmentId), shipped.ETag, Body((1, 2m)))).StatusCode;
        }));

        responses.Count(status => status == HttpStatusCode.Created).ShouldBe(1);
        responses.Count(status => status == HttpStatusCode.PreconditionFailed).ShouldBe(9);
        (await ReversalEntriesAsync(company.Tenant)).ShouldHaveSingleItem().Quantity.ShouldBe(2m);
        await ShouldReconcileAsync(company);
    }

    /// <summary>An invoice and a reversal want the same goods at the same moment: one of them gets them, never both.</summary>
    [Fact]
    public async Task BR05_BR35_a_parallel_invoice_and_reversal_never_take_the_same_goods()
    {
        for (var round = 0; round < 5; round++)
        {
            var company = await _invoices.CreateSellerAsync();
            var bolt = await _invoices.CreateItemAsync(company, "BOLT", 100m, "Standard");
            var order = await _orders.CreateReleasedOrderAsync(company, (bolt, 4m));
            var shipmentId = await ShipOkAsync(company, order, 4m);
            var shipped = await _orders.ReadOrderAsync(company, order.Id);
            using var admin = api.CreateClientFor(company.Tenant, "Admin");

            var statuses = await Task.WhenAll(
                StatusOf(InvoiceTestData.InvoiceAsync(admin, shipped, null, (order.Lines[0].Id, 4m))),
                StatusOf(SendAsync(admin, HttpMethod.Post, Url(shipmentId), shipped.ETag, Body((1, 4m)))));

            statuses.ShouldBe([HttpStatusCode.Created, HttpStatusCode.PreconditionFailed], ignoreOrder: true);
        }

        static async Task<HttpStatusCode> StatusOf(Task<HttpResponseMessage> response) => (await response).StatusCode;
    }

    /// <summary>Different orders of the same items, with their lines in opposite order: they meet only at the balances.</summary>
    [Fact]
    public async Task BR02_BR35_parallel_reversals_and_shipments_of_the_same_items_keep_the_balances_exact()
    {
        const int pairs = 6;
        var company = await _orders.CreateCompanyAsync();
        var bolt = await _orders.CreateItemWithStockAsync(company, "BOLT", 1000m);
        var nut = await _orders.CreateItemWithStockAsync(company, "NUT", 1000m);
        using var admin = api.CreateClientFor(company.Tenant, "Admin");
        var requests = new List<Func<HttpClient, Task<HttpResponseMessage>>>();
        for (var i = 0; i < pairs; i++)
        {
            (Guid, decimal)[] lines = i % 2 == 0 ? [(bolt, 3m), (nut, 3m)] : [(nut, 3m), (bolt, 3m)];
            var shipped = await _orders.CreateReleasedOrderAsync(company, lines);
            var shipmentId = await IdAsync(await ShipAsync(admin, shipped, shipped.Lines.Select(line => (line.Id, line.Quantity)).ToArray()));
            var etag = (await _orders.ReadOrderAsync(company, shipped.Id)).ETag;
            requests.Add(client => SendAsync(client, HttpMethod.Post, Url(shipmentId), etag, Body((1, 2m), (2, 2m))));
            var waiting = await _orders.CreateReleasedOrderAsync(company, lines);
            requests.Add(client => ShipAsync(client, waiting, waiting.Lines.Select(line => (line.Id, line.Quantity)).ToArray()));
        }

        var statuses = await Task.WhenAll(requests.Select(async send =>
        {
            using var client = api.CreateClientFor(company.Tenant, "Warehouse");
            return (await send(client)).StatusCode;
        }));

        statuses.ShouldAllBe(status => status == HttpStatusCode.Created);
        foreach (var item in new[] { bolt, nut })
        {
            await ShouldHaveStockAsync(admin, company, item, onHand: 1000m - (pairs * 4m), reserved: pairs * 2m);
        }

        await ShouldReconcileAsync(company);
    }

    [Theory]
    [InlineData("Sales")]
    [InlineData("Finance")]
    public async Task Roles_without_shipments_write_can_read_a_reversal_but_not_post_one(string role)
    {
        var company = await _orders.CreateCompanyAsync();
        var bolt = await _orders.CreateItemWithStockAsync(company, "BOLT", 10m);
        var order = await _orders.CreateReleasedOrderAsync(company, (bolt, 4m));
        var shipmentId = await ShipOkAsync(company, order, 4m);
        var posted = await ReverseAsync(company, order.Id, shipmentId, 1m);
        var before = await _orders.ReadOrderAsync(company, order.Id);
        using var client = api.CreateClientFor(company.Tenant, role);

        (await SendAsync(client, HttpMethod.Post, Url(shipmentId), before.ETag, Body((1, 1m)))).StatusCode.ShouldBe(HttpStatusCode.Forbidden);

        (await client.GetAsync(posted.Headers.Location, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        await _orders.ShouldBeUnchangedAsync(company, before);
    }

    [Fact]
    public async Task BR13_another_tenants_shipment_and_reversal_are_not_found()
    {
        var company = await _orders.CreateCompanyAsync();
        var bolt = await _orders.CreateItemWithStockAsync(company, "BOLT", 10m);
        var order = await _orders.CreateReleasedOrderAsync(company, (bolt, 4m));
        var shipmentId = await ShipOkAsync(company, order, 4m);
        var posted = await ReverseAsync(company, order.Id, shipmentId, 1m);
        posted.StatusCode.ShouldBe(HttpStatusCode.Created);
        var before = await _orders.ReadOrderAsync(company, order.Id);
        using var intruder = api.CreateClientFor(Guid.NewGuid(), "Admin");

        (await SendAsync(intruder, HttpMethod.Post, Url(shipmentId), before.ETag, Body((1, 1m)))).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await intruder.GetAsync(posted.Headers.Location, Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);

        await _orders.ShouldBeUnchangedAsync(company, before);
    }

    private static object Body(params (int LineNo, decimal Quantity)[] lines) =>
        new { reason = " Returned ", lines = lines.Select(line => new { shipmentLineNo = line.LineNo, quantity = line.Quantity }).ToArray() };

    private Task<HttpResponseMessage> ReverseAsync(Company company, Guid orderId, Guid shipmentId, decimal quantity) =>
        ReverseAsync(company, orderId, shipmentId, (1, quantity));

    /// <summary>With the ETag the order has now.</summary>
    private async Task<HttpResponseMessage> ReverseAsync(Company company, Guid orderId, Guid shipmentId, params (int LineNo, decimal Quantity)[] lines)
    {
        using var warehouse = api.CreateClientFor(company.Tenant, "Warehouse");
        return await SendAsync(warehouse, HttpMethod.Post, Url(shipmentId), (await _orders.ReadOrderAsync(company, orderId)).ETag, Body(lines));
    }

    /// <summary>Ships the order's first line and returns the shipment's id.</summary>
    private async Task<Guid> ShipOkAsync(Company company, ReadOrder order, decimal quantity)
    {
        using var warehouse = api.CreateClientFor(company.Tenant, "Warehouse");
        return await IdAsync(await ShipAsync(warehouse, order, (order.Lines[0].Id, quantity)));
    }

    private static async Task<Guid> IdAsync(HttpResponseMessage response)
    {
        response.StatusCode.ShouldBe(HttpStatusCode.Created);
        return (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetGuid();
    }

    /// <summary>Credits a quantity of the invoice's first line, as if the buyer had accepted the e-invoice before.</summary>
    private async Task<Guid> CreditAsync(Company company, Guid orderId, Guid invoiceId, decimal quantity)
    {
        await _invoices.ExecuteAsOwnerAsync(
            "UPDATE invoicing.e_invoice_submissions SET status = 'Accepted' WHERE invoice_id = @id AND tenant_id = @tenant", invoiceId, company);
        using var finance = api.CreateClientFor(company.Tenant, "Finance");
        return await IdAsync(await SendAsync(
            finance, HttpMethod.Post, $"/api/invoicing/invoices/{invoiceId}/credit-memos", (await _orders.ReadOrderAsync(company, orderId)).ETag,
            new { reason = "Returned", lines = new[] { new { invoiceLineNo = 1, quantity } } }));
    }

    private static async Task ShouldBeRefusedLineAsync(HttpResponseMessage response, string code, (int LineNo, decimal Reversible, decimal Requested) expected)
    {
        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        problem.GetProperty("code").GetString().ShouldBe(code);
        var line = problem.GetProperty("lines").EnumerateArray().ShouldHaveSingleItem();
        (line.GetProperty("shipmentLineNo").GetInt32(), line.GetProperty("reversible").GetDecimal(), line.GetProperty("requested").GetDecimal()).ShouldBe(expected);
    }

    private static async Task<List<(decimal Quantity, decimal Reversed)>> QuantitiesAsync(HttpClient client, Guid shipmentId) =>
        (await client.GetFromJsonAsync<JsonElement>($"/api/sales/shipments/{shipmentId}", Ct)).GetProperty("lines").EnumerateArray()
            .Select(line => (line.GetProperty("quantity").GetDecimal(), line.GetProperty("quantityReversed").GetDecimal())).ToList();

    private async Task ShouldReconcileAsync(Company company)
    {
        await _orders.ReservationsShouldReconcileAsync(company.Tenant);
        await _stock.ShouldReconcileAsync(company.Tenant);
    }

    /// <summary>Raw SQL, because the modules' types are internal; it filters by tenant itself (ADR-0003).</summary>
    private async Task<List<(Guid ItemId, decimal Quantity, string DocumentNo)>> ReversalEntriesAsync(Guid tenant)
    {
        await using var connection = await api.OpenConnectionForAsync(tenant, Ct);
        await using var command = new NpgsqlCommand("""
            SELECT item_id, quantity, document_no FROM inventory.inventory_ledger_entries
            WHERE tenant_id = @tenant AND entry_type = 'ShipmentReversal' AND document_type = 'ShipmentReversal'
            """, connection);
        command.Parameters.AddWithValue("tenant", tenant);
        await using var reader = await command.ExecuteReaderAsync(Ct);
        var rows = new List<(Guid, decimal, string)>();
        while (await reader.ReadAsync(Ct))
        {
            rows.Add((reader.GetGuid(0), reader.GetDecimal(1), reader.GetString(2)));
        }

        return rows;
    }
}
