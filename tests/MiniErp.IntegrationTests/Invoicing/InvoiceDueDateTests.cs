using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MiniErp.Platform.Time;
using Shouldly;
using static MiniErp.IntegrationTests.Invoicing.InvoiceTestData;
using static MiniErp.IntegrationTests.Sales.SalesOrderTestData;

namespace MiniErp.IntegrationTests.Invoicing;

/// <summary>The due date of an invoice: its posting date and the days of its order's payment terms (BR-20).</summary>
public class InvoiceDueDateTests(ApiFactory api)
{
    private readonly InvoiceTestData _invoices = new(api);

    private readonly Sales.SalesOrderTestData _orders = new(api);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static DateOnly Today => BusinessCalendar.Today(TimeProvider.System);

    [Fact]
    public async Task BR20_without_payment_terms_an_invoice_is_due_on_its_posting_date()
    {
        var company = await _invoices.CreateSellerAsync();
        var bolt = await _invoices.CreateItemAsync(company, "BOLT", 1m, "Standard");
        var order = await _invoices.ShippedOrderAsync(company, (bolt, 1m));
        using var admin = api.CreateClientFor(company.Tenant, "Admin");

        (await DueAsync(await InvoiceAsync(admin, order, null, (order.Lines[0].Id, 1m)))).ShouldBe((null, Today));
    }

    /// <summary>Changed terms count for the invoices posted after the change; a posted one keeps its date (BR-06).</summary>
    [Fact]
    public async Task BR20_the_due_date_is_the_posting_date_and_the_days_the_order_has_at_that_moment()
    {
        var company = await _invoices.CreateSellerAsync();
        var bolt = await _invoices.CreateItemAsync(company, "BOLT", 1m, "Standard");
        var order = await _invoices.ShippedOrderAsync(company, (bolt, 2m));
        await _invoices.MoveShipmentAsync(company, "SHIP-00001", new DateTimeOffset(2026, 1, 10, 10, 0, 0, TimeSpan.Zero));
        using var admin = api.CreateClientFor(company.Tenant, "Admin");

        order = await SetTermsAsync(admin, company, order, "NET30", 30);
        var first = await InvoiceAsync(admin, order, new DateOnly(2026, 1, 31), (order.Lines[0].Id, 1m));
        order = await SetTermsAsync(admin, company, await _orders.ReadOrderAsync(company, order.Id), "NET60", 60);
        var second = await InvoiceAsync(admin, order, new DateOnly(2026, 1, 31), (order.Lines[0].Id, 1m));

        (await DueAsync(second)).ShouldBe(("NET60", new DateOnly(2026, 4, 1)));
        (await DueAsync(await admin.GetAsync(first.Headers.Location, Ct))).ShouldBe(("NET30", new DateOnly(2026, 3, 2)));

        // The order is finished now: nothing is left to invoice, so there is nothing the terms could change.
        order = await _orders.ReadOrderAsync(company, order.Id);
        order.Status.ShouldBe("Invoiced");
        var late = await SendAsync(admin, HttpMethod.Put, $"{OrdersUrl}/{order.Id}/payment-terms", order.ETag, new { paymentTermsId = (Guid?)null });
        late.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await late.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("code").GetString().ShouldBe("sales.order_finished");
    }

    private async Task<ReadOrder> SetTermsAsync(HttpClient admin, Company company, ReadOrder order, string code, int dueDays)
    {
        var terms = await admin.PostAsJsonAsync("/api/sales/payment-terms", new { code, name = code, dueDays }, Ct);
        terms.StatusCode.ShouldBe(HttpStatusCode.Created);
        var paymentTermsId = (await terms.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetGuid();
        (await SendAsync(admin, HttpMethod.Put, $"{OrdersUrl}/{order.Id}/payment-terms", order.ETag, new { paymentTermsId })).StatusCode.ShouldBe(HttpStatusCode.OK);
        return await _orders.ReadOrderAsync(company, order.Id);
    }

    private static async Task<(string? Terms, DateOnly DueDate)> DueAsync(HttpResponseMessage response)
    {
        response.IsSuccessStatusCode.ShouldBeTrue();
        var invoice = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        return (invoice.GetProperty("paymentTermsCode").GetString(), DateOnly.Parse(invoice.GetProperty("dueDate").GetString()!));
    }
}
