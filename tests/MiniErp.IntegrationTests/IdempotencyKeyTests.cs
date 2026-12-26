using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using MiniErp.IntegrationTests.Inventory;
using MiniErp.IntegrationTests.Sales;
using MiniErp.Platform;
using MiniErp.Platform.Database;
using MiniErp.Platform.Idempotency;
using Shouldly;

namespace MiniErp.IntegrationTests;

/// <summary>
/// The <c>Idempotency-Key</c> header (BR-14, ADR-0015): a client that got no answer sends the same request
/// again under the same key, and the work is done once. Every test uses a fresh tenant.
/// </summary>
public class IdempotencyKeyTests(ApiFactory api)
{
    private const string AdjustmentsUrl = "/api/inventory/adjustments";

    private readonly StockTestData _stock = new(api);

    private readonly SalesOrderTestData _database = new(api);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(StockTestData.ReceiptsUrl, 12)]
    [InlineData(AdjustmentsUrl, 8)]
    public async Task BR14_repeating_a_posting_returns_the_original_response_and_posts_once(string url, int expectedOnHand)
    {
        var (tenant, warehouseId, itemId) = await CreateStockAsync(10m);
        using var client = api.CreateClientFor(tenant, "Warehouse");
        var key = NewKey();

        using var first = await PostAsync(client, url, key, BodyFor(url, warehouseId, itemId, 2m));
        using var second = await PostAsync(client, url, key, BodyFor(url, warehouseId, itemId, 2m));

        first.StatusCode.ShouldBe(HttpStatusCode.Created);
        second.StatusCode.ShouldBe(HttpStatusCode.Created);
        second.Headers.Location.ShouldBe(first.Headers.Location);
        second.Content.Headers.ContentType.ShouldBe(first.Content.Headers.ContentType);
        JsonNode.DeepEquals(await JsonAsync(second), await JsonAsync(first)).ShouldBeTrue();
        await ShouldHaveOnHandAsync(client, warehouseId, itemId, expectedOnHand);
        await _stock.ShouldReconcileAsync(tenant);
    }

    [Fact]
    public async Task Without_a_key_every_request_posts()
    {
        var (tenant, warehouseId, itemId) = await CreateStockAsync(10m);
        using var client = api.CreateClientFor(tenant, "Warehouse");

        await PostAsync(client, StockTestData.ReceiptsUrl, null, StockTestData.NewReceipt(warehouseId, (itemId, 2m)));
        await PostAsync(client, StockTestData.ReceiptsUrl, null, StockTestData.NewReceipt(warehouseId, (itemId, 2m)));

        await ShouldHaveOnHandAsync(client, warehouseId, itemId, 14m);
    }

    [Fact]
    public async Task BR14_the_same_key_with_another_request_answers_422_and_posts_nothing()
    {
        var (tenant, warehouseId, itemId) = await CreateStockAsync(10m);
        using var client = api.CreateClientFor(tenant, "Warehouse");
        var key = NewKey();
        (await PostAsync(client, StockTestData.ReceiptsUrl, key, StockTestData.NewReceipt(warehouseId, (itemId, 2m)))).StatusCode.ShouldBe(HttpStatusCode.Created);

        // Another body, and the same body sent to another endpoint.
        foreach (var (url, body) in new[]
        {
            (StockTestData.ReceiptsUrl, StockTestData.NewReceipt(warehouseId, (itemId, 3m))),
            (AdjustmentsUrl, StockTestData.NewReceipt(warehouseId, (itemId, 2m))),
        })
        {
            using var response = await PostAsync(client, url, key, body);
            // The adjustment endpoint never gets to validate the body: the key is checked first.
            response.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);
            (await JsonAsync(response))!["code"]!.GetValue<string>().ShouldBe("platform.idempotency_key_reused");
        }

        await ShouldHaveOnHandAsync(client, warehouseId, itemId, 12m);
    }

    [Fact]
    public async Task BR14_a_refused_request_is_not_remembered_and_can_succeed_later_under_the_same_key()
    {
        var (tenant, warehouseId, itemId) = await CreateStockAsync(1m);
        using var client = api.CreateClientFor(tenant, "Warehouse");
        var key = NewKey();
        var body = BodyFor(AdjustmentsUrl, warehouseId, itemId, 5m);

        (await PostAsync(client, AdjustmentsUrl, key, body)).StatusCode.ShouldBe(HttpStatusCode.Conflict);
        await _stock.ReceiveAsync(tenant, warehouseId, (itemId, 9m));

        (await PostAsync(client, AdjustmentsUrl, key, body)).StatusCode.ShouldBe(HttpStatusCode.Created);
        await ShouldHaveOnHandAsync(client, warehouseId, itemId, 5m);
    }

    [Fact]
    public async Task BR14_parallel_requests_with_one_key_post_once_and_all_get_the_same_answer()
    {
        // No stock yet: the requests also race to create the first balance row.
        var tenant = Guid.NewGuid();
        var warehouseId = await _stock.CreateWarehouseAsync(tenant, "MAIN");
        var itemId = await _stock.CreateItemAsync(tenant, "BOLT");
        using var client = api.CreateClientFor(tenant, "Warehouse");
        var key = NewKey();

        var answers = await Task.WhenAll(Enumerable.Range(0, 10).Select(async _ =>
        {
            using var response = await PostAsync(client, StockTestData.ReceiptsUrl, key, StockTestData.NewReceipt(warehouseId, (itemId, 2m)));
            return (response.StatusCode, Id: (await JsonAsync(response))!["id"]?.GetValue<Guid>());
        }));

        answers.ShouldAllBe(answer => answer.StatusCode == HttpStatusCode.Created);
        answers.Select(answer => answer.Id).Distinct().ShouldHaveSingleItem().ShouldNotBeNull();
        await ShouldHaveOnHandAsync(client, warehouseId, itemId, 2m);
        await _stock.ShouldReconcileAsync(tenant);
    }

    [Fact]
    public async Task BR14_a_repeat_that_finds_the_stock_already_taken_by_its_twin_gets_the_twins_answer()
    {
        var (tenant, warehouseId, itemId) = await CreateStockAsync(10m);
        using var client = api.CreateClientFor(tenant, "Warehouse");
        var key = NewKey();
        Task<HttpResponseMessage> TakeAllAsync() => PostAsync(client, AdjustmentsUrl, key, BodyFor(AdjustmentsUrl, warehouseId, itemId, 10m));

        // Holding the balance lets both requests read 10 in stock before either of them writes. The second then
        // starts again, finds nothing left and is refused, although its own work has been done.
        await using var balance = await _database.OpenTransactionAsync(
            "SELECT 1 FROM inventory.inventory_balances WHERE item_id = @id AND tenant_id = @tenant FOR UPDATE", itemId, tenant);
        var first = TakeAllAsync();
        var firstPid = await _database.WaitUntilBlockedByAsync(balance.Connection.ProcessID, first);
        firstPid.ShouldNotBeNull("the first request should be waiting for the balance");
        var second = TakeAllAsync();
        (await _database.WaitUntilBlockedByAsync(firstPid.Value, second)).ShouldNotBeNull("the second request should be waiting for the first");
        await balance.RollbackAsync(Ct);

        (await first).StatusCode.ShouldBe(HttpStatusCode.Created);
        (await second).StatusCode.ShouldBe(HttpStatusCode.Created);
        (await second).Headers.Location.ShouldBe((await first).Headers.Location);
        await ShouldHaveOnHandAsync(client, warehouseId, itemId, 0m);
        await _stock.ShouldReconcileAsync(tenant);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("")]
    [InlineData("{bad")]
    public async Task A_body_that_cannot_be_read_answers_400_with_a_key_too(string body)
    {
        // Outside Development ASP.NET Core answers such a body with 400 itself. For a missing body ("null" or
        // empty) it still runs the filters; malformed JSON is refused before them.
        await using var production = api.WithWebHostBuilder(host => host.ConfigureServices(services =>
            services.Configure<RouteHandlerOptions>(options => options.ThrowOnBadRequest = false)));
        using var client = production.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", TestTokens.For(Guid.NewGuid(), "Warehouse"));
        using var request = new HttpRequestMessage(HttpMethod.Post, StockTestData.ReceiptsUrl)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        request.Headers.Add("Idempotency-Key", NewKey());

        (await client.SendAsync(request, Ct)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task BR14_the_key_and_the_posting_are_saved_together_or_not_at_all()
    {
        var (tenant, warehouseId, itemId) = await CreateStockAsync(10m);
        using var client = api.CreateClientFor(tenant, "Warehouse");
        var key = NewKey();

        // Another transaction has written the same key and has not committed yet, so the posting stops at
        // its own key. Then that transaction commits: the posting must disappear with its key.
        await using var other = await _database.OpenTransactionAsync(
            $$"""
            INSERT INTO platform.idempotency_records (tenant_id, key, request_hash, response_status, response_body, created_at)
            VALUES (@tenant, '{{key}}', 'another request', 201, '{}', now()) RETURNING @id
            """,
            itemId,
            tenant);
        var posting = PostAsync(client, StockTestData.ReceiptsUrl, key, StockTestData.NewReceipt(warehouseId, (itemId, 2m)));
        (await _database.WaitUntilBlockedByAsync(other.Connection.ProcessID, posting)).ShouldNotBeNull("the posting should be waiting for the key");
        await other.CommitAsync(Ct);

        (await posting).StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);
        await ShouldHaveOnHandAsync(client, warehouseId, itemId, 10m);
        await _stock.ShouldReconcileAsync(tenant);
    }

    [Fact]
    public async Task BR14_work_that_fails_after_its_response_was_stored_leaves_no_key()
    {
        await using var scope = TenantScope.For(api, Guid.NewGuid());
        var responses = scope.Get<IdempotentResponse>();
        responses.Begin("key", "hash", new DefaultHttpContext().Response);

        await Should.ThrowAsync<TimeoutException>(() => scope.Get<CrossModuleTransaction>().RunAsync(
            async () =>
            {
                await responses.StoreAsync(TypedResults.Created("/somewhere", new { }), Ct);
                (await scope.Get<PlatformDbContext>().IdempotencyRecords.CountAsync(Ct)).ShouldBe(1);
                throw new TimeoutException("The connection was lost before the commit.");
            },
            Ct));

        (await responses.FindAsync("key", Ct)).ShouldBeNull();
    }

    [Fact]
    public async Task BR13_BR14_a_key_belongs_to_one_tenant()
    {
        var key = NewKey();
        foreach (var _ in new[] { "first tenant", "second tenant" })
        {
            var (tenant, warehouseId, itemId) = await CreateStockAsync(10m);
            using var client = api.CreateClientFor(tenant, "Warehouse");

            (await PostAsync(client, StockTestData.ReceiptsUrl, key, StockTestData.NewReceipt(warehouseId, (itemId, 2m)))).StatusCode.ShouldBe(HttpStatusCode.Created);

            await ShouldHaveOnHandAsync(client, warehouseId, itemId, 12m);
        }
    }

    [Fact]
    public async Task A_stored_response_is_given_only_to_a_role_that_may_post()
    {
        var (tenant, warehouseId, itemId) = await CreateStockAsync(10m);
        var key = NewKey();
        var body = StockTestData.NewReceipt(warehouseId, (itemId, 2m));
        using var warehouse = api.CreateClientFor(tenant, "Warehouse");
        (await PostAsync(warehouse, StockTestData.ReceiptsUrl, key, body)).StatusCode.ShouldBe(HttpStatusCode.Created);
        using var finance = api.CreateClientFor(tenant, "Finance");

        (await PostAsync(finance, StockTestData.ReceiptsUrl, key, body)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    [Theory]
    [InlineData(1, 101)]
    [InlineData(2, 10)]
    public async Task BR14_a_too_long_key_or_two_keys_answer_400_and_post_nothing(int count, int length)
    {
        var (tenant, warehouseId, itemId) = await CreateStockAsync(10m);
        using var client = api.CreateClientFor(tenant, "Warehouse");

        using var request = new HttpRequestMessage(HttpMethod.Post, StockTestData.ReceiptsUrl)
        {
            Content = JsonContent.Create(StockTestData.NewReceipt(warehouseId, (itemId, 2m))),
        };
        request.Headers.Add("Idempotency-Key", Enumerable.Range(0, count).Select(i => new string((char)('a' + i), length)));

        using var response = await client.SendAsync(request, Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await JsonAsync(response))!["errors"]!["Idempotency-Key"].ShouldNotBeNull();
        await ShouldHaveOnHandAsync(client, warehouseId, itemId, 10m);
    }

    private static string NewKey() => Guid.NewGuid().ToString();

    private async Task<(Guid Tenant, Guid WarehouseId, Guid ItemId)> CreateStockAsync(decimal quantity)
    {
        var tenant = Guid.NewGuid();
        var warehouseId = await _stock.CreateWarehouseAsync(tenant, "MAIN");
        var itemId = await _stock.CreateItemAsync(tenant, "BOLT");
        await _stock.ReceiveAsync(tenant, warehouseId, (itemId, quantity));
        return (tenant, warehouseId, itemId);
    }

    /// <summary>A receipt, or an adjustment that takes the quantity away.</summary>
    private static object BodyFor(string url, Guid warehouseId, Guid itemId, decimal quantity) =>
        url == AdjustmentsUrl
            ? new { warehouseId, reason = "Damaged", lines = new[] { new { itemId, entryType = "NegativeAdjustment", quantity } } }
            : StockTestData.NewReceipt(warehouseId, (itemId, quantity));

    private static async Task<HttpResponseMessage> PostAsync(HttpClient client, string url, string? key, object body)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = JsonContent.Create(body) };
        if (key is not null)
        {
            request.Headers.TryAddWithoutValidation("Idempotency-Key", key).ShouldBeTrue();
        }

        return await client.SendAsync(request, Ct);
    }

    private static async Task<JsonNode?> JsonAsync(HttpResponseMessage response) =>
        JsonNode.Parse(await response.Content.ReadAsStringAsync(Ct));

    private static async Task ShouldHaveOnHandAsync(HttpClient client, Guid warehouseId, Guid itemId, decimal onHand) =>
        (await StockTestData.BalanceAsync(client, warehouseId, itemId)).OnHand.ShouldBe(onHand);
}
