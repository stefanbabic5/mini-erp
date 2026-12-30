using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using MiniErp.IntegrationTests.Inventory;
using MiniErp.IntegrationTests.Invoicing;
using MiniErp.IntegrationTests.Sales;
using MiniErp.Platform.Idempotency;
using Shouldly;

namespace MiniErp.IntegrationTests;

/// <summary>
/// Every state-changing <c>POST</c> of the API accepts an <c>Idempotency-Key</c> (BR-14). How the key itself
/// works is in <see cref="IdempotencyKeyTests"/>. Every test uses a fresh tenant.
/// </summary>
[Collection(EInvoiceTests.OneAtATime)]
public class IdempotentEndpointsTests(ApiFactory api)
{
    private const string Items = "/api/catalog/items";
    private const string Warehouses = "/api/inventory/warehouses";
    private const string Customers = "/api/sales/customers";
    private const string Orders = SalesOrderTestData.OrdersUrl;

    private static readonly object CustomerBody =
        new { name = "Alfa d.o.o.", taxId = "100002887", registrationNo = "07023014", address = "Bulevar 1", postalCode = "11000", city = "Beograd" };

    private readonly SalesOrderTestData _orders = new(api);

    private readonly HashSet<string> _repeated = [];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private IEnumerable<RouteEndpoint> Posts => api.Services.GetRequiredService<EndpointDataSource>().Endpoints
        .OfType<RouteEndpoint>()
        .Where(endpoint => endpoint.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods.Contains("POST") == true);

    [Fact]
    public void BR14_every_post_accepts_an_idempotency_key() =>
        Posts.Where(endpoint => endpoint.Metadata.GetMetadata<AcceptsIdempotencyKeyMetadata>() is null)
            .Select(endpoint => endpoint.RoutePattern.RawText)
            .ShouldBeEmpty();

    /// <summary>
    /// One order from master data to its closed remainder, with every request sent twice under one key. The
    /// second answer must be the first one, and the work must be done once. A new <c>POST</c> fails this test
    /// until it is repeated here.
    /// </summary>
    [Fact]
    public async Task BR14_every_post_can_be_repeated_and_does_its_work_once()
    {
        var tenant = Guid.NewGuid();
        using var client = api.CreateClientFor(tenant, "Admin");

        var unitId = await RepeatAsync(client, "/api/catalog/units-of-measure/", "/api/catalog/units-of-measure", null, new { code = "kom", officialCode = "H87" });
        var itemId = await RepeatAsync(client, $"{Items}/", Items, null, new { sku = "BOLT", name = "Bolt", unitPrice = 1m, vatRate = "Standard", unitOfMeasureId = unitId });
        var warehouseId = await RepeatAsync(client, $"{Warehouses}/", Warehouses, null, new { code = "MAIN", name = "Main" });
        var customerId = await RepeatAsync(client, $"{Customers}/", Customers, null, CustomerBody);
        await RepeatAsync(client, "/api/sales/payment-terms/", "/api/sales/payment-terms", null, new { code = "NET30", name = "30 days", dueDays = 30 });
        await RepeatAsync(client, "/api/catalog/vat-exemption-reasons/", "/api/catalog/vat-exemption-reasons", null, new { code = "PDV-RS-25-2-2", category = "E", textSr = "Tekst", textEn = "Text" });
        var bankAccountId = await RepeatAsync(client, $"{BankAccountTests.Url}/", BankAccountTests.Url, null, new { bankName = "Bank", accountNo = BankAccountTests.First });
        await RepeatAsync(client, $"{BankAccountTests.Url}/{{id:guid}}/make-main", $"{BankAccountTests.Url}/{bankAccountId}/make-main", null, null);
        foreach (var (url, id) in new[] { (Items, itemId), (Warehouses, warehouseId), (Customers, customerId) })
        {
            await RepeatAsync(client, $"{url}/{{id:guid}}/block", $"{url}/{id}/block", null, null);
            await RepeatAsync(client, $"{url}/{{id:guid}}/unblock", $"{url}/{id}/unblock", null, null);
        }

        await RepeatAsync(client, "/api/inventory/receipts/", "/api/inventory/receipts", null, StockTestData.NewReceipt(warehouseId, (itemId, 10m)));
        await RepeatAsync(client, "/api/inventory/adjustments/", "/api/inventory/adjustments", null,
            new { warehouseId, reason = "Damaged", lines = new[] { new { itemId, entryType = "NegativeAdjustment", quantity = 1m } } });

        var orderId = await RepeatAsync(client, $"{Orders}/", Orders, null, new { customerId, warehouseId });
        await RepeatOnOrderAsync(client, orderId, "/lines/", new { itemId, quantity = 5m });
        await RepeatOnOrderAsync(client, orderId, "/release", null);
        await RepeatOnOrderAsync(client, orderId, "/reopen", null);
        await RepeatOnOrderAsync(client, orderId, "/release", null);
        var lineId = (await JsonAsync(await client.GetAsync($"{Orders}/{orderId}", Ct)))!["lines"]![0]!["id"]!.GetValue<Guid>();
        await RepeatOnOrderAsync(client, orderId, "/shipments", SalesOrderTestData.ShipmentBody((lineId, 2m)));
        (await client.PutAsJsonAsync("/api/platform/company", CustomerBody, Ct)).IsSuccessStatusCode.ShouldBeTrue();
        await RepeatOnOrderAsync(client, orderId, "/invoices", SalesOrderTestData.ShipmentBody((lineId, 1m)));

        // Posted without an API key, so its e-invoice waits. Without the stored key the repeat would answer 409: it is no longer waiting.
        var invoiceId = (await JsonAsync(await client.GetAsync("/api/invoicing/e-invoices", Ct)))!["eInvoices"]![0]!["invoiceId"]!.GetValue<Guid>();
        (await client.PutAsJsonAsync("/api/invoicing/e-invoicing-key", new { apiKey = "key" }, Ct)).IsSuccessStatusCode.ShouldBeTrue();
        await RepeatAsync(client, "/api/invoicing/invoices/{id:guid}/e-invoice/submit", $"/api/invoicing/invoices/{invoiceId}/e-invoice/submit", null, null);

        // As if its attempts had got no answer. The repeat would answer 409: it is no longer unanswered.
        await new InvoiceTestData(api).ExecuteAsOwnerAsync(
            "UPDATE invoicing.e_invoice_submissions SET status = 'Unanswered' WHERE invoice_id = @id AND tenant_id = @tenant", invoiceId, new(tenant, warehouseId, customerId));
        await RepeatAsync(client, "/api/invoicing/invoices/{id:guid}/e-invoice/confirm-not-received", $"/api/invoicing/invoices/{invoiceId}/e-invoice/confirm-not-received", null, null);

        // As if the buyer had decided, so that nobody asks SEF.
        await new InvoiceTestData(api).ExecuteAsOwnerAsync(
            "UPDATE invoicing.e_invoice_submissions SET status = 'Accepted' WHERE invoice_id = @id AND tenant_id = @tenant", invoiceId, new(tenant, warehouseId, customerId));
        await RepeatAsync(client, "/api/invoicing/invoices/{id:guid}/e-invoice/check-status", $"/api/invoicing/invoices/{invoiceId}/e-invoice/check-status", null, null);

        // Without the stored key the repeat would answer 412: the credit memo changed the order.
        using var invoiced = await client.GetAsync($"{Orders}/{orderId}", Ct);
        var creditMemoId = await RepeatAsync(client, "/api/invoicing/invoices/{id:guid}/credit-memos", $"/api/invoicing/invoices/{invoiceId}/credit-memos", invoiced.Headers.ETag!.Tag,
            new { reason = "Returned", lines = new[] { new { invoiceLineNo = 1, quantity = 0.25m } } });

        // The same actions for the credit memo, each from a state that allows it; SEF is not asked about a cancelled one.
        foreach (var (action, status) in new[] { ("submit", "WaitingForApiKey"), ("confirm-not-received", "Unanswered"), ("check-status", "Cancelled"), ("settle", "Rejected") })
        {
            await new InvoiceTestData(api).ExecuteAsOwnerAsync(
                $"UPDATE invoicing.e_invoice_submissions SET status = '{status}' WHERE credit_memo_id = @id AND tenant_id = @tenant", creditMemoId, new(tenant, warehouseId, customerId));
            await RepeatAsync(client, $"/api/invoicing/credit-memos/{{id:guid}}/e-invoice/{action}", $"/api/invoicing/credit-memos/{creditMemoId}/e-invoice/{action}", null, null);
        }

        // Of the 2 shipped, 0.75 are still invoiced.
        var shipmentId = (await JsonAsync(await client.GetAsync($"/api/invoicing/invoices/{invoiceId}", Ct)))!["lines"]![0]!["shipments"]![0]!["shipmentId"]!.GetValue<Guid>();
        using var credited = await client.GetAsync($"{Orders}/{orderId}", Ct);
        await RepeatAsync(client, "/api/sales/shipments/{id:guid}/reversals", $"/api/sales/shipments/{shipmentId}/reversals", credited.Headers.ETag!.Tag,
            new { reason = "Returned", lines = new[] { new { shipmentLineNo = 1, quantity = 0.5m } } });

        await RepeatOnOrderAsync(client, orderId, "/close-remainder", null);
        var cancelledId = await RepeatAsync(client, $"{Orders}/", Orders, null, new { customerId, warehouseId });
        await RepeatOnOrderAsync(client, cancelledId, "/cancel", null);

        // Without the stored key the repeat would answer 409: the message is no longer failed.
        var failedId = await OutboxEndpointTests.AddFailedAsync(api, tenant, "Test");
        await RepeatAsync(client, $"{OutboxEndpointTests.Url}/{{id:guid}}/restart", $"{OutboxEndpointTests.Url}/{failedId}/restart", null, null);

        _repeated.Order(StringComparer.Ordinal).ShouldBe(Posts.Select(endpoint => endpoint.RoutePattern.RawText!).Order(StringComparer.Ordinal));

        // Received 10, 1 written off, 2 shipped and 0.5 of them back, the rest of the order given back.
        var balance = await StockTestData.BalanceAsync(client, warehouseId, itemId);
        (balance.OnHand, balance.Reserved).ShouldBe((7.5m, 0m));
        (await JsonAsync(await client.GetAsync(Orders, Ct)))!["orders"]!.AsArray().Count.ShouldBe(2);
        (await JsonAsync(await client.GetAsync($"{Orders}/{orderId}", Ct)))!["lines"]![0]!["quantityInvoiced"]!.GetValue<decimal>().ShouldBe(0.75m);
    }

    // An empty 204 looks the same whether it was stored or the work was done again, so blocking and
    // unblocking are proven by their effect.
    [Theory]
    [InlineData(Items, "block", "unblock")]
    [InlineData(Items, "unblock", "block")]
    [InlineData(Warehouses, "block", "unblock")]
    [InlineData(Warehouses, "unblock", "block")]
    [InlineData(Customers, "block", "unblock")]
    [InlineData(Customers, "unblock", "block")]
    public async Task BR14_a_late_repeat_of_a_block_or_unblock_does_not_undo_what_came_after_it(string url, string action, string opposite)
    {
        using var client = api.CreateClientFor(Guid.NewGuid(), "Admin");
        var id = await CreateMasterDataAsync(client, url);
        var key = Guid.NewGuid().ToString();
        (await SendAsync(client, $"{url}/{id}/{action}", key, null, null)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await SendAsync(client, $"{url}/{id}/{opposite}", null, null, null)).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        (await SendAsync(client, $"{url}/{id}/{action}", key, null, null)).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        (await IsBlockedAsync(client, url, id)).ShouldBe(opposite == "block");
    }

    [Theory]
    [InlineData(Items, "catalog.items")]
    [InlineData(Warehouses, "inventory.warehouses")]
    [InlineData(Customers, "sales.customers")]
    public async Task A_block_that_meets_a_concurrent_change_is_repeated_and_takes_effect(string url, string table)
    {
        var tenant = Guid.NewGuid();
        using var client = api.CreateClientFor(tenant, "Admin");
        var id = await CreateMasterDataAsync(client, url);

        // The block has read the row and waits to write it; then the row gets a new version.
        await using var change = await _orders.OpenTransactionAsync($"UPDATE {table} SET name = 'Changed' WHERE id = @id AND tenant_id = @tenant", id, tenant);
        var block = SendAsync(client, $"{url}/{id}/block", null, null, null);
        (await _orders.WaitUntilBlockedByAsync(change.Connection.ProcessID, block)).ShouldNotBeNull("the block should be waiting for the row");
        await change.CommitAsync(Ct);

        (await block).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await IsBlockedAsync(client, url, id)).ShouldBeTrue();
    }

    [Theory]
    [InlineData(Items, "catalog.items")]
    [InlineData(Warehouses, "inventory.warehouses")]
    [InlineData(Customers, "sales.customers")]
    public async Task A_block_that_meets_a_concurrent_change_on_every_attempt_answers_409(string url, string table)
    {
        var tenant = Guid.NewGuid();
        using var client = api.CreateClientFor(tenant, "Admin");
        var id = await CreateMasterDataAsync(client, url);
        Task<SalesOrderTestData.OpenTransaction> ChangeAsync() =>
            _orders.OpenTransactionAsync($"UPDATE {table} SET name = 'Changed' WHERE id = @id AND tenant_id = @tenant", id, tenant);

        // The next change queues behind the block before the current one commits, so every attempt of the
        // block finds the row changed again.
        var change = await ChangeAsync();
        var block = SendAsync(client, $"{url}/{id}/block", null, null, null);
        while (await _orders.WaitUntilBlockedByAsync(change.Connection.ProcessID, block) is not null)
        {
            var next = ChangeAsync();
            await change.CommitAsync(Ct);
            await change.DisposeAsync();
            change = await next;
        }

        await change.DisposeAsync();
        using var response = await block;
        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await JsonAsync(response))!["code"]!.GetValue<string>().ShouldBe("platform.concurrent_update");
        (await IsBlockedAsync(client, url, id)).ShouldBeFalse();
    }

    [Fact]
    public async Task BR14_parallel_requests_with_one_key_all_get_the_answer_of_the_one_that_did_the_work()
    {
        var company = await _orders.CreateCompanyAsync();
        var bolt = await _orders.CreateItemWithStockAsync(company, "BOLT", 10m);
        var (orderId, etag) = await _orders.CreateOrderAsync(company);
        using var client = api.CreateClientFor(company.Tenant, "Admin");

        // Without the key all but one would be refused: a duplicate PIB, an old version, a released order.
        await InParallelAsync(client, Customers, null, new { name = "Beta d.o.o.", taxId = "101134702", registrationNo = "17162543", address = "Ulica 2", postalCode = "21000", city = "Novi Sad" });
        etag = await InParallelAsync(client, $"{Orders}/{orderId}/lines", etag, new { itemId = bolt, quantity = 4m });
        etag = await InParallelAsync(client, $"{Orders}/{orderId}/release", etag, null);

        var order = await _orders.ReadOrderAsync(company, orderId);
        order.ETag.ShouldBe(etag);
        order.Lines.ShouldHaveSingleItem();
        await SalesOrderTestData.ShouldHaveStockAsync(client, company, bolt, onHand: 10m, reserved: 4m);
    }

    [Fact]
    public async Task BR14_a_response_that_was_rolled_back_leaves_no_etag_on_the_422()
    {
        var tenant = Guid.NewGuid();
        using var client = api.CreateClientFor(tenant, "Admin");
        var key = Guid.NewGuid().ToString();
        await using var other = await _orders.OpenTransactionAsync(
            $$"""
            INSERT INTO platform.idempotency_records (tenant_id, key, request_hash, response_status, response_body, created_at)
            VALUES (@tenant, '{{key}}', 'another request', 201, '{}', now()) RETURNING @id
            """,
            Guid.NewGuid(),
            tenant);
        var create = SendAsync(client, Customers, key, null, CustomerBody);
        (await _orders.WaitUntilBlockedByAsync(other.Connection.ProcessID, create)).ShouldNotBeNull("the request should be waiting for the key");
        await other.CommitAsync(Ct);

        (await create).StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);
        (await create).Headers.ETag.ShouldBeNull();
        (await JsonAsync(await client.GetAsync(Customers, Ct)))!["total"]!.GetValue<int>().ShouldBe(0);
    }

    /// <summary>Sends the request 8 times at once under one key and returns the ETag they all answer.</summary>
    private static async Task<string> InParallelAsync(HttpClient client, string url, string? etag, object? body)
    {
        var key = Guid.NewGuid().ToString();
        var answers = await Task.WhenAll(Enumerable.Range(0, 8).Select(async _ =>
        {
            using var response = await SendAsync(client, url, key, etag, body);
            response.IsSuccessStatusCode.ShouldBeTrue($"{url} answered {response.StatusCode}");
            return (Id: (await JsonAsync(response))!["id"]!.GetValue<Guid>(), ETag: response.Headers.ETag!.Tag);
        }));

        return answers.Distinct().ShouldHaveSingleItem().ETag;
    }

    private async Task RepeatOnOrderAsync(HttpClient client, Guid orderId, string action, object? body)
    {
        using var order = await client.GetAsync($"{Orders}/{orderId}", Ct);
        await RepeatAsync(client, $"{Orders}/{{id:guid}}{action}", $"{Orders}/{orderId}{action.TrimEnd('/')}", order.Headers.ETag!.Tag, body);
    }

    /// <summary>Sends the request twice under one key, compares the answers and returns the id in them, if any.</summary>
    private async Task<Guid> RepeatAsync(HttpClient client, string route, string url, string? etag, object? body)
    {
        var key = Guid.NewGuid().ToString();
        using var first = await SendAsync(client, url, key, etag, body);
        using var second = await SendAsync(client, url, key, etag, body);

        first.IsSuccessStatusCode.ShouldBeTrue($"{url} answered {first.StatusCode}");
        second.StatusCode.ShouldBe(first.StatusCode, url);
        second.Headers.ETag.ShouldBe(first.Headers.ETag, url);
        second.Headers.Location.ShouldBe(first.Headers.Location, url);
        var json = await JsonAsync(first);
        JsonNode.DeepEquals(await JsonAsync(second), json).ShouldBeTrue(url);
        _repeated.Add(route);
        return json?["id"]?.GetValue<Guid>() ?? Guid.Empty;
    }

    private static async Task<Guid> CreateMasterDataAsync(HttpClient client, string url)
    {
        object body = url switch
        {
            Items => new { sku = "BOLT", name = "Bolt", unitPrice = 1m, vatRate = "Standard", unitOfMeasureId = await Catalog.UnitOfMeasureTests.PieceAsync(client) },
            Warehouses => new { code = "MAIN", name = "Main" },
            _ => CustomerBody,
        };
        using var response = await SendAsync(client, url, null, null, body);
        response.StatusCode.ShouldBe(HttpStatusCode.Created);
        return (await JsonAsync(response))!["id"]!.GetValue<Guid>();
    }

    private static async Task<bool> IsBlockedAsync(HttpClient client, string url, Guid id) =>
        (await JsonAsync(await client.GetAsync($"{url}/{id}", Ct)))!["isBlocked"]!.GetValue<bool>();

    private static async Task<JsonNode?> JsonAsync(HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync(Ct);
        return text.Length == 0 ? null : JsonNode.Parse(text);
    }

    private static Task<HttpResponseMessage> SendAsync(HttpClient client, string url, string? key, string? etag, object? body)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = body is null ? null : JsonContent.Create(body) };
        if (key is not null)
        {
            request.Headers.Add("Idempotency-Key", key);
        }

        if (etag is not null)
        {
            request.Headers.IfMatch.Add(new EntityTagHeaderValue(etag));
        }

        return client.SendAsync(request, Ct);
    }
}
