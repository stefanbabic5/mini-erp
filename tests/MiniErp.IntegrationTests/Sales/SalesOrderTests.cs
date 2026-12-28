using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using MiniErp.IntegrationTests.Inventory;
using Shouldly;

namespace MiniErp.IntegrationTests.Sales;

/// <summary>
/// <c>/api/sales/orders</c>: a draft sales order for a customer and a warehouse, with a copy of the
/// customer's data (BR-08). The order date is today's date in Belgrade unless one is sent, and a
/// draft's date can be changed with If-Match. A blocked customer (BR-11) or warehouse (BR-17) gets no
/// new order. The list pages by cursor, newest first. Every test uses fresh tenants.
/// </summary>
public class SalesOrderTests(ApiFactory api)
{
    private const string OrdersUrl = "/api/sales/orders";
    private const string Pib = "100002887";

    /// <summary>A fixed order date, so the expected values do not depend on the day the tests run.</summary>
    private const string OrderDate = "2026-12-23";

    private readonly StockTestData _stock = new(api);

    internal sealed record Order(
        Guid Id,
        string No,
        Guid CustomerId,
        string CustomerName,
        string CustomerTaxId,
        string CustomerRegistrationNo,
        string CustomerAddress,
        string CustomerPostalCode,
        string CustomerCity,
        Guid WarehouseId,
        string Status,
        DateOnly OrderDate);

    internal sealed record OrderPage(Order[] Orders, Guid? Next);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Sales_role_creates_a_draft_order_with_a_copy_of_the_customer()
    {
        var tenant = Guid.NewGuid();
        var customerId = await CreateCustomerAsync(tenant);
        var warehouseId = await _stock.CreateWarehouseAsync(tenant, "MAIN");
        using var sales = api.CreateClientFor(tenant, "Sales");

        var response = await sales.PostAsJsonAsync(OrdersUrl, new { customerId, warehouseId, orderDate = OrderDate }, Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.Created);
        response.Headers.ETag.ShouldNotBeNull();
        var order = await response.Content.ReadFromJsonAsync<Order>(Ct);
        order.ShouldNotBeNull();
        response.Headers.Location!.ToString().ShouldBe($"{OrdersUrl}/{order.Id}");
        order.ShouldBe(new Order(
            order.Id, "SO-00001", customerId, "Alfa d.o.o.", Pib, "07023014", "Bulevar 1", "11000", "Beograd", warehouseId, "Draft",
            new DateOnly(2026, 12, 23)));

        var read = await sales.GetAsync($"{OrdersUrl}/{order.Id}", Ct);
        read.StatusCode.ShouldBe(HttpStatusCode.OK);
        read.Headers.ETag.ShouldBe(response.Headers.ETag);
        (await read.Content.ReadFromJsonAsync<Order>(Ct)).ShouldBe(order);
    }

    [Fact]
    public async Task The_order_date_is_kept_as_sent()
    {
        var tenant = Guid.NewGuid();
        var customerId = await CreateCustomerAsync(tenant);
        var warehouseId = await _stock.CreateWarehouseAsync(tenant, "MAIN");
        using var sales = api.CreateClientFor(tenant, "Sales");

        var order = await CreateAsync(sales, new { customerId, warehouseId, orderDate = "2026-12-31" });

        order.OrderDate.ShouldBe(new DateOnly(2026, 12, 31));
    }

    [Theory]
    [InlineData("2026-12-23T23:30:00Z", "2026-12-24")] // 00:30 in Belgrade in winter (UTC+1): already the 24th
    [InlineData("2026-07-01T22:30:00Z", "2026-07-02")] // 00:30 in Belgrade in summer (UTC+2)
    [InlineData("2026-12-23T12:00:00Z", "2026-12-23")]
    public async Task Without_an_order_date_the_order_gets_todays_date_in_Belgrade(string utcNow, string expected)
    {
        var tenant = Guid.NewGuid();
        var customerId = await CreateCustomerAsync(tenant);
        var warehouseId = await _stock.CreateWarehouseAsync(tenant, "MAIN");

        // The same API with its clock set to the given moment.
        using var atThatMoment = api.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.AddSingleton<TimeProvider>(new FixedTimeProvider(DateTimeOffset.Parse(utcNow, System.Globalization.CultureInfo.InvariantCulture)))));
        using var sales = atThatMoment.CreateClient();
        sales.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", TestTokens.For(tenant, "Sales"));

        var order = await CreateAsync(sales, new { customerId, warehouseId });

        order.OrderDate.ShouldBe(DateOnly.Parse(expected, System.Globalization.CultureInfo.InvariantCulture));
    }

    [Fact]
    public async Task Update_with_the_current_etag_changes_the_order_date_and_the_etag()
    {
        var tenant = Guid.NewGuid();
        var (order, etag) = await CreateSampleOrderWithETagAsync(tenant);
        using var sales = api.CreateClientFor(tenant, "Sales");

        var response = await PutAsync(sales, order.Id, etag, new { orderDate = "2027-01-15" });

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        response.Headers.ETag!.Tag.ShouldNotBe(etag);
        (await response.Content.ReadFromJsonAsync<Order>(Ct))!.OrderDate.ShouldBe(new DateOnly(2027, 1, 15));
        (await sales.GetFromJsonAsync<Order>($"{OrdersUrl}/{order.Id}", Ct))!.OrderDate.ShouldBe(new DateOnly(2027, 1, 15));
    }

    [Fact]
    public async Task Update_with_a_stale_etag_answers_412_and_keeps_the_other_change()
    {
        var tenant = Guid.NewGuid();
        var (order, staleETag) = await CreateSampleOrderWithETagAsync(tenant);
        using var sales = api.CreateClientFor(tenant, "Sales");
        (await PutAsync(sales, order.Id, staleETag, new { orderDate = "2027-01-15" })).StatusCode.ShouldBe(HttpStatusCode.OK);

        var response = await PutAsync(sales, order.Id, staleETag, new { orderDate = "2027-02-01" });

        response.StatusCode.ShouldBe(HttpStatusCode.PreconditionFailed);
        (await sales.GetFromJsonAsync<Order>($"{OrdersUrl}/{order.Id}", Ct))!.OrderDate.ShouldBe(new DateOnly(2027, 1, 15));
    }

    [Fact]
    public async Task Update_without_if_match_answers_428()
    {
        var tenant = Guid.NewGuid();
        var (order, _) = await CreateSampleOrderWithETagAsync(tenant);
        using var sales = api.CreateClientFor(tenant, "Sales");

        var response = await sales.PutAsJsonAsync($"{OrdersUrl}/{order.Id}", new { orderDate = "2027-01-15" }, Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.PreconditionRequired);
    }

    [Fact]
    public async Task Update_without_an_order_date_answers_400_naming_the_field()
    {
        var tenant = Guid.NewGuid();
        var (order, etag) = await CreateSampleOrderWithETagAsync(tenant);
        using var sales = api.CreateClientFor(tenant, "Sales");

        await ShouldBeValidationErrorAsync(await PutAsync(sales, order.Id, etag, new { }), "orderDate");
    }

    [Fact]
    public async Task BR08_the_copy_of_the_customer_does_not_follow_later_changes()
    {
        var tenant = Guid.NewGuid();
        var customerId = await CreateCustomerAsync(tenant);
        var warehouseId = await _stock.CreateWarehouseAsync(tenant, "MAIN");
        using var sales = api.CreateClientFor(tenant, "Sales");
        var order = await CreateAsync(sales, new { customerId, warehouseId, orderDate = OrderDate });

        var customer = await sales.GetAsync($"/api/sales/customers/{customerId}", Ct);
        using var update = new HttpRequestMessage(HttpMethod.Put, $"/api/sales/customers/{customerId}")
        {
            Content = JsonContent.Create(new { name = "Renamed d.o.o.", taxId = Pib, registrationNo = "07023014", address = "Nova 2", postalCode = "21000", city = "Novi Sad" }),
        };
        update.Headers.IfMatch.Add(customer.Headers.ETag!);
        (await sales.SendAsync(update, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);

        var read = await sales.GetFromJsonAsync<Order>($"{OrdersUrl}/{order.Id}", Ct);
        read!.CustomerName.ShouldBe("Alfa d.o.o.");
        (read.CustomerRegistrationNo, read.CustomerAddress, read.CustomerPostalCode, read.CustomerCity)
            .ShouldBe(("07023014", "Bulevar 1", "11000", "Beograd"));
    }

    /// <summary>
    /// A customer entered when the address was one text has no postal code and city. The order would copy that, and
    /// after it is shipped nobody could invoice it.
    /// </summary>
    [Fact]
    public async Task BR22_a_customer_without_a_complete_address_gets_no_order_until_it_is_completed()
    {
        var tenant = Guid.NewGuid();
        var customerId = await CreateCustomerAsync(tenant);
        var warehouseId = await _stock.CreateWarehouseAsync(tenant, "MAIN");
        using var sales = api.CreateClientFor(tenant, "Sales");
        await using (var old = await new SalesOrderTestData(api).OpenTransactionAsync(
            "UPDATE sales.customers SET postal_code = '', city = '' WHERE id = @id AND tenant_id = @tenant", customerId, tenant))
        {
            await old.CommitAsync(Ct);
        }

        await SalesOrderTestData.ShouldBeConflictAsync(await sales.PostAsJsonAsync(OrdersUrl, new { customerId, warehouseId }, Ct), "sales.customer_incomplete");

        var url = $"/api/sales/customers/{customerId}";
        var body = new { name = "Alfa d.o.o.", taxId = Pib, registrationNo = "07023014", address = "Bulevar 1", postalCode = "11000", city = "Beograd" };
        var etag = (await sales.GetAsync(url, Ct)).Headers.ETag!.Tag;
        (await SalesOrderTestData.SendAsync(sales, HttpMethod.Put, url, etag, body)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await sales.PostAsJsonAsync(OrdersUrl, new { customerId, warehouseId }, Ct)).StatusCode.ShouldBe(HttpStatusCode.Created);
    }

    [Theory]
    [InlineData("Admin")]
    [InlineData("Sales")]
    [InlineData("Warehouse")]
    [InlineData("Finance")]
    public async Task Every_role_can_read_orders(string role)
    {
        var tenant = Guid.NewGuid();
        var order = await CreateSampleOrderAsync(tenant);
        using var client = api.CreateClientFor(tenant, role);

        (await client.GetAsync($"{OrdersUrl}/{order.Id}", Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await client.GetAsync(OrdersUrl, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Theory]
    [InlineData("Warehouse")]
    [InlineData("Finance")]
    public async Task Roles_without_orders_write_cannot_create_orders(string role)
    {
        var tenant = Guid.NewGuid();
        var customerId = await CreateCustomerAsync(tenant);
        var warehouseId = await _stock.CreateWarehouseAsync(tenant, "MAIN");
        using var client = api.CreateClientFor(tenant, role);

        (await client.PostAsJsonAsync(OrdersUrl, new { customerId, warehouseId, orderDate = OrderDate }, Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);

        using var sales = api.CreateClientFor(tenant, "Sales");
        var created = await sales.PostAsJsonAsync(OrdersUrl, new { customerId, warehouseId, orderDate = OrderDate }, Ct);
        var order = (await created.Content.ReadFromJsonAsync<Order>(Ct))!;
        (await PutAsync(client, order.Id, created.Headers.ETag!.Tag, new { orderDate = "2027-01-15" })).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    public static TheoryData<string, string> InvalidOrders => new()
    {
        { "customerId", "{ \"warehouseId\": \"%WAREHOUSE%\", \"orderDate\": \"2026-12-23\" }" },
        { "warehouseId", "{ \"customerId\": \"%CUSTOMER%\", \"orderDate\": \"2026-12-23\" }" },
        { "customerId", "{ \"customerId\": \"00000000-0000-0000-0000-000000000000\", \"warehouseId\": \"%WAREHOUSE%\", \"orderDate\": \"2026-12-23\" }" },
    };

    [Theory]
    [MemberData(nameof(InvalidOrders))]
    public async Task Invalid_order_answers_400_naming_the_field(string field, string bodyTemplate)
    {
        var tenant = Guid.NewGuid();
        var customerId = await CreateCustomerAsync(tenant);
        var warehouseId = await _stock.CreateWarehouseAsync(tenant, "MAIN");
        using var sales = api.CreateClientFor(tenant, "Sales");
        var body = bodyTemplate.Replace("%WAREHOUSE%", warehouseId.ToString()).Replace("%CUSTOMER%", customerId.ToString());

        var response = await sales.PostAsync(OrdersUrl, new StringContent(body, System.Text.Encoding.UTF8, "application/json"), Ct);

        await ShouldBeValidationErrorAsync(response, field);
    }

    [Fact]
    public async Task Unknown_customer_or_warehouse_answers_400_naming_the_field()
    {
        var tenant = Guid.NewGuid();
        var customerId = await CreateCustomerAsync(tenant);
        var warehouseId = await _stock.CreateWarehouseAsync(tenant, "MAIN");
        using var sales = api.CreateClientFor(tenant, "Sales");

        await ShouldBeValidationErrorAsync(
            await sales.PostAsJsonAsync(OrdersUrl, new { customerId = Guid.NewGuid(), warehouseId, orderDate = OrderDate }, Ct), "customerId");
        await ShouldBeValidationErrorAsync(
            await sales.PostAsJsonAsync(OrdersUrl, new { customerId, warehouseId = Guid.NewGuid(), orderDate = OrderDate }, Ct), "warehouseId");
    }

    [Fact]
    public async Task BR11_a_blocked_customer_gets_no_new_order()
    {
        var tenant = Guid.NewGuid();
        var customerId = await CreateCustomerAsync(tenant);
        var warehouseId = await _stock.CreateWarehouseAsync(tenant, "MAIN");
        using var sales = api.CreateClientFor(tenant, "Sales");
        (await sales.PostAsync($"/api/sales/customers/{customerId}/block", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        var response = await sales.PostAsJsonAsync(OrdersUrl, new { customerId, warehouseId, orderDate = OrderDate }, Ct);

        await ShouldBeConflictAsync(response, "sales.customer_blocked");
        (await sales.GetFromJsonAsync<OrderPage>(OrdersUrl, Ct))!.Orders.ShouldBeEmpty();
    }

    [Fact]
    public async Task BR17_a_blocked_warehouse_gets_no_new_order()
    {
        var tenant = Guid.NewGuid();
        var customerId = await CreateCustomerAsync(tenant);
        var warehouseId = await _stock.CreateWarehouseAsync(tenant, "CLOSING");
        await _stock.SetWarehouseBlockedAsync(tenant, warehouseId, blocked: true);
        using var sales = api.CreateClientFor(tenant, "Sales");

        var response = await sales.PostAsJsonAsync(OrdersUrl, new { customerId, warehouseId, orderDate = OrderDate }, Ct);

        await ShouldBeConflictAsync(response, "inventory.warehouse_blocked");
        (await sales.GetFromJsonAsync<OrderPage>(OrdersUrl, Ct))!.Orders.ShouldBeEmpty();
    }

    [Fact]
    public async Task BR13_another_tenants_customer_or_warehouse_answers_400_like_an_unknown_one()
    {
        var other = Guid.NewGuid();
        var foreignCustomer = await CreateCustomerAsync(other);
        var foreignWarehouse = await _stock.CreateWarehouseAsync(other, "MAIN");

        var tenant = Guid.NewGuid();
        var customerId = await CreateCustomerAsync(tenant);
        var warehouseId = await _stock.CreateWarehouseAsync(tenant, "MAIN");
        using var sales = api.CreateClientFor(tenant, "Sales");

        await ShouldBeValidationErrorAsync(
            await sales.PostAsJsonAsync(OrdersUrl, new { customerId = foreignCustomer, warehouseId, orderDate = OrderDate }, Ct), "customerId");
        await ShouldBeValidationErrorAsync(
            await sales.PostAsJsonAsync(OrdersUrl, new { customerId, warehouseId = foreignWarehouse, orderDate = OrderDate }, Ct), "warehouseId");
    }

    [Fact]
    public async Task BR13_another_tenants_order_is_not_found_on_any_endpoint_and_not_listed()
    {
        var owner = Guid.NewGuid();
        var (order, etag) = await CreateSampleOrderWithETagAsync(owner);
        using var intruder = api.CreateClientFor(Guid.NewGuid(), "Admin");

        (await intruder.GetAsync($"{OrdersUrl}/{order.Id}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await PutAsync(intruder, order.Id, etag, new { orderDate = "2027-01-15" })).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await intruder.GetFromJsonAsync<OrderPage>(OrdersUrl, Ct))!.Orders.ShouldBeEmpty();

        using var ownerClient = api.CreateClientFor(owner, "Admin");
        (await ownerClient.GetFromJsonAsync<Order>($"{OrdersUrl}/{order.Id}", Ct)).ShouldBe(order);
    }

    [Fact]
    public async Task Orders_cannot_be_deleted()
    {
        var tenant = Guid.NewGuid();
        var order = await CreateSampleOrderAsync(tenant);
        using var admin = api.CreateClientFor(tenant, "Admin");

        (await admin.DeleteAsync($"{OrdersUrl}/{order.Id}", Ct)).StatusCode.ShouldBe(HttpStatusCode.MethodNotAllowed);
    }

    [Fact]
    public async Task The_list_pages_by_cursor_newest_first_and_new_orders_do_not_shift_the_pages()
    {
        var tenant = Guid.NewGuid();
        var customerId = await CreateCustomerAsync(tenant);
        var warehouseId = await _stock.CreateWarehouseAsync(tenant, "MAIN");
        using var sales = api.CreateClientFor(tenant, "Sales");
        for (var i = 0; i < 5; i++)
        {
            await CreateAsync(sales, new { customerId, warehouseId, orderDate = OrderDate });
        }

        var first = await sales.GetFromJsonAsync<OrderPage>($"{OrdersUrl}?limit=2", Ct);
        first!.Orders.Select(o => o.No).ShouldBe(["SO-00005", "SO-00004"]);
        first.Next.ShouldBe(first.Orders[^1].Id);

        // An order created while the user pages does not push older orders onto the next page.
        await CreateAsync(sales, new { customerId, warehouseId, orderDate = OrderDate });

        var second = await sales.GetFromJsonAsync<OrderPage>($"{OrdersUrl}?limit=2&after={first.Next}", Ct);
        second!.Orders.Select(o => o.No).ShouldBe(["SO-00003", "SO-00002"]);

        var last = await sales.GetFromJsonAsync<OrderPage>($"{OrdersUrl}?limit=2&after={second.Next}", Ct);
        last!.Orders.Select(o => o.No).ShouldBe(["SO-00001"]);
        last.Next.ShouldBeNull();

        // A row of the list says the same as the order itself.
        last.Orders[0].ShouldBe(await sales.GetFromJsonAsync<Order>($"{OrdersUrl}/{last.Orders[0].Id}", Ct));
    }

    private async Task<Guid> CreateCustomerAsync(Guid tenant)
    {
        using var admin = api.CreateClientFor(tenant, "Admin");
        var response = await admin.PostAsJsonAsync(
            "/api/sales/customers",
            new { name = "Alfa d.o.o.", taxId = Pib, registrationNo = "07023014", address = "Bulevar 1", postalCode = "11000", city = "Beograd" },
            Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.Created);
        return (await response.Content.ReadFromJsonAsync<Order>(Ct))!.Id;
    }

    private async Task<Order> CreateSampleOrderAsync(Guid tenant) => (await CreateSampleOrderWithETagAsync(tenant)).Order;

    private async Task<(Order Order, string ETag)> CreateSampleOrderWithETagAsync(Guid tenant)
    {
        var customerId = await CreateCustomerAsync(tenant);
        var warehouseId = await _stock.CreateWarehouseAsync(tenant, "MAIN");
        using var sales = api.CreateClientFor(tenant, "Sales");
        var response = await sales.PostAsJsonAsync(OrdersUrl, new { customerId, warehouseId, orderDate = OrderDate }, Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.Created);
        return ((await response.Content.ReadFromJsonAsync<Order>(Ct))!, response.Headers.ETag!.Tag);
    }

    private static Task<HttpResponseMessage> PutAsync(HttpClient client, Guid id, string etag, object body)
    {
        var request = new HttpRequestMessage(HttpMethod.Put, $"{OrdersUrl}/{id}") { Content = JsonContent.Create(body) };
        request.Headers.IfMatch.Add(new EntityTagHeaderValue(etag));
        return client.SendAsync(request, Ct);
    }

    private static async Task<Order> CreateAsync(HttpClient client, object body)
    {
        var response = await client.PostAsJsonAsync(OrdersUrl, body, Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.Created);
        return (await response.Content.ReadFromJsonAsync<Order>(Ct))!;
    }

    private static async Task ShouldBeValidationErrorAsync(HttpResponseMessage response, string field)
    {
        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        problem.GetProperty("errors").TryGetProperty(field, out _).ShouldBeTrue($"expected an error for '{field}'");
    }

    private static async Task ShouldBeConflictAsync(HttpResponseMessage response, string code)
    {
        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        problem.GetProperty("code").GetString().ShouldBe(code);
    }
}
