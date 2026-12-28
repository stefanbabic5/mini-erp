using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MiniErp.IntegrationTests.Catalog;
using MiniErp.IntegrationTests.Sales;
using Shouldly;
using static MiniErp.IntegrationTests.Invoicing.InvoiceTestData;
using static MiniErp.IntegrationTests.Sales.SalesOrderTestData;

namespace MiniErp.IntegrationTests.Invoicing;

/// <summary>
/// The unit of measure on its way from the item to the invoice (BR-25): the order line copies it from the item, the
/// invoice line from the order line. An e-invoice has to name it for every line.
/// </summary>
public class UnitOfMeasureOnInvoiceTests(ApiFactory api)
{
    private const string UnitsUrl = "/api/catalog/units-of-measure";
    private const string ItemsUrl = "/api/catalog/items";
    private const string ItemWithoutUnit = "UPDATE catalog.items SET unit_of_measure_id = NULL WHERE id = @id AND tenant_id = @tenant";
    private const string LineWithoutUnit =
        "UPDATE sales.sales_order_lines SET unit_of_measure_code = NULL, unit_of_measure_official_code = NULL WHERE id = @id AND tenant_id = @tenant";

    private readonly SalesOrderTestData _orders = new(api);

    private readonly InvoiceTestData _invoices = new(api);

    private sealed record Unit(string Code, string OfficialCode);

    private sealed record Line(int LineNo, string Sku, Unit? UnitOfMeasure);

    private sealed record Document(Guid Id, string No, Line[] Lines);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task BR25_the_order_and_the_invoice_keep_the_unit_the_item_had_when_the_line_was_added()
    {
        var company = await _invoices.CreateSellerAsync();
        using var admin = api.CreateClientFor(company.Tenant, "Admin");
        var bolt = await _invoices.CreateItemAsync(company, "BOLT", 1m, "Standard");
        var order = await _invoices.ShippedOrderAsync(company, (bolt, 2m));
        var first = await InvoiceAsync(admin, order, null, (order.Lines[0].Id, 1m));

        // The official code is corrected and the item gets another unit; the agreed order and its invoices stay as they were.
        await ChangeAsync(admin, $"{UnitsUrl}/{await UnitOfMeasureTests.PieceAsync(admin)}", new { officialCode = "C62" });
        await GiveUnitAsync(admin, bolt, await UnitOfMeasureTests.CreateUnitAsync(admin, "kg", "KGM"));
        order = await _orders.ReadOrderAsync(company, order.Id);
        var second = await InvoiceAsync(admin, order, null, (order.Lines[0].Id, 1m));

        var expected = new Line(1, "BOLT", new Unit("kom", "H87"));
        second.StatusCode.ShouldBe(HttpStatusCode.Created);
        (await admin.GetFromJsonAsync<Document>($"{OrdersUrl}/{order.Id}", Ct))!.Lines.ShouldBe([expected]);
        (await admin.GetFromJsonAsync<Document>(first.Headers.Location, Ct))!.Lines.ShouldBe([expected]);
        (await second.Content.ReadFromJsonAsync<Document>(Ct))!.Lines.ShouldBe([expected]);
    }

    /// <summary>An item entered before units existed.</summary>
    [Fact]
    public async Task BR25_an_item_without_a_unit_cannot_be_added_to_an_order_until_it_gets_one()
    {
        var company = await _invoices.CreateSellerAsync();
        using var admin = api.CreateClientFor(company.Tenant, "Admin");
        var bolt = await _invoices.CreateItemAsync(company, "BOLT", 1m, "Standard");
        await _invoices.ExecuteAsOwnerAsync(ItemWithoutUnit, bolt, company);
        var (orderId, etag) = await _orders.CreateOrderAsync(company);
        var url = $"{OrdersUrl}/{orderId}/lines";
        var line = new { itemId = bolt, quantity = 1m };

        await ShouldBeConflictAsync(await SendAsync(admin, HttpMethod.Post, url, etag, line), "sales.unit_of_measure_missing");

        await GiveUnitAsync(admin, bolt, await UnitOfMeasureTests.PieceAsync(admin));
        (await SendAsync(admin, HttpMethod.Post, url, etag, line)).StatusCode.ShouldBe(HttpStatusCode.Created);
    }

    /// <summary>
    /// A line added before units existed and already shipped cannot be removed and added again, so the invoice takes
    /// the unit from the item. Without one there either, nothing is invoiced and no number is taken.
    /// </summary>
    [Fact]
    public async Task BR25_an_invoice_takes_a_missing_unit_from_the_item_and_is_refused_when_the_item_has_none()
    {
        var company = await _invoices.CreateSellerAsync();
        using var admin = api.CreateClientFor(company.Tenant, "Admin");
        var bolt = await _invoices.CreateItemAsync(company, "BOLT", 1m, "Standard");
        var nut = await _invoices.CreateItemAsync(company, "NUT", 1m, "Standard");
        var order = await _invoices.ShippedOrderAsync(company, (bolt, 1m), (nut, 1m));
        await _invoices.ExecuteAsOwnerAsync(LineWithoutUnit, order.Lines[0].Id, company);
        await _invoices.ExecuteAsOwnerAsync(ItemWithoutUnit, bolt, company);
        order = await _orders.ReadOrderAsync(company, order.Id);

        var refused = await InvoiceAsync(admin, order, null, (order.Lines[0].Id, 1m), (order.Lines[1].Id, 1m));

        refused.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        var problem = await refused.Content.ReadFromJsonAsync<JsonElement>(Ct);
        problem.GetProperty("code").GetString().ShouldBe("invoicing.unit_of_measure_missing");
        problem.GetProperty("lines").EnumerateArray().Select(line => line.GetProperty("salesOrderLineId").GetGuid()).ShouldBe([order.Lines[0].Id]);

        await GiveUnitAsync(admin, bolt, await UnitOfMeasureTests.CreateUnitAsync(admin, "kg", "KGM"));
        var posted = await InvoiceAsync(admin, order, null, (order.Lines[0].Id, 1m), (order.Lines[1].Id, 1m));
        posted.StatusCode.ShouldBe(HttpStatusCode.Created);
        var invoice = (await posted.Content.ReadFromJsonAsync<Document>(Ct))!;
        invoice.No.ShouldEndWith("-00001");
        invoice.Lines.ShouldBe(
            [new Line(1, "BOLT", new Unit("kg", "KGM")), new Line(2, "NUT", new Unit("kom", "H87"))]);
    }

    [Fact]
    public async Task BR25_the_unit_the_first_invoice_took_from_the_item_stays_on_the_order_line()
    {
        var company = await _invoices.CreateSellerAsync();
        using var admin = api.CreateClientFor(company.Tenant, "Admin");
        var bolt = await _invoices.CreateItemAsync(company, "BOLT", 1m, "Standard");
        var nut = await _invoices.CreateItemAsync(company, "NUT", 1m, "Standard");
        var order = await _invoices.ShippedOrderAsync(company, (bolt, 2m), (nut, 1m));
        await _invoices.ExecuteAsOwnerAsync(LineWithoutUnit, order.Lines[0].Id, company);
        await _invoices.ExecuteAsOwnerAsync(LineWithoutUnit, order.Lines[1].Id, company);
        order = await _orders.ReadOrderAsync(company, order.Id);
        (await InvoiceAsync(admin, order, null, (order.Lines[0].Id, 1m))).StatusCode.ShouldBe(HttpStatusCode.Created);

        await GiveUnitAsync(admin, bolt, await UnitOfMeasureTests.CreateUnitAsync(admin, "kg", "KGM"));
        order = await _orders.ReadOrderAsync(company, order.Id);
        var second = await InvoiceAsync(admin, order, null, (order.Lines[0].Id, 1m));

        var piece = new Unit("kom", "H87");
        (await second.Content.ReadFromJsonAsync<Document>(Ct))!.Lines.ShouldBe([new Line(1, "BOLT", piece)]);

        // The line that was not invoiced can still be given the right unit through its item.
        (await admin.GetFromJsonAsync<JsonElement>($"{OrdersUrl}/{order.Id}", Ct)).GetProperty("lines").EnumerateArray()
            .Select(line => line.GetProperty("unitOfMeasure").Deserialize<Unit>(JsonSerializerOptions.Web)).ShouldBe([piece, null]);
    }

    [Fact]
    public async Task BR25_the_pdf_prints_the_unit_next_to_the_quantity_and_nothing_on_an_invoice_from_before()
    {
        var company = await _invoices.CreateSellerAsync();
        using var admin = api.CreateClientFor(company.Tenant, "Admin");
        var bolt = await _invoices.CreateItemAsync(company, "BOLT", 1m, "Standard");
        var order = await _invoices.ShippedOrderAsync(company, (bolt, 7m));
        var posted = await InvoiceAsync(admin, order, null, (order.Lines[0].Id, 7m));

        (await PrintedTextAsync(admin, posted)).ShouldContain("7 kom");

        await _invoices.ExecuteAsOwnerAsync(
            "UPDATE invoicing.posted_invoice_lines SET unit_of_measure_code = NULL, unit_of_measure_official_code = NULL WHERE invoice_id = @id AND tenant_id = @tenant",
            (await posted.Content.ReadFromJsonAsync<Document>(Ct))!.Id, company);
        (await PrintedTextAsync(admin, posted)).ShouldNotContain("kom");
    }

    private static Task GiveUnitAsync(HttpClient admin, Guid itemId, Guid unitOfMeasureId) =>
        ChangeAsync(admin, $"{ItemsUrl}/{itemId}", new { name = "Bolt", unitPrice = 1m, vatRate = "Standard", unitOfMeasureId });
}
