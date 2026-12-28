using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Shouldly;
using static MiniErp.IntegrationTests.Sales.SalesOrderTestData;

namespace MiniErp.IntegrationTests.Sales;

/// <summary>
/// <c>/api/sales/payment-terms</c> and how a customer and an order get them. The due date they give an invoice is
/// tested in <c>InvoiceDueDateTests</c> (BR-20). Every test uses a fresh tenant.
/// </summary>
public class PaymentTermsTests(ApiFactory api)
{
    private const string Url = "/api/sales/payment-terms";
    private const string CustomersUrl = "/api/sales/customers";

    private readonly SalesOrderTestData _orders = new(api);

    internal sealed record Terms(Guid Id, string Code, string Name, int DueDays);

    private sealed record TermsPage(Terms[] PaymentTerms, int Skip, int Take, int Total);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Finance_creates_payment_terms_and_everyone_reads_them_ordered_by_code()
    {
        var tenant = Guid.NewGuid();
        using var finance = api.CreateClientFor(tenant, "Finance");

        var response = await finance.PostAsJsonAsync(Url, new { code = " net30 ", name = " 30 days ", dueDays = 30 }, Ct);
        (await finance.PostAsJsonAsync(Url, new { code = "CASH", name = "At once", dueDays = 0 }, Ct)).StatusCode.ShouldBe(HttpStatusCode.Created);

        response.StatusCode.ShouldBe(HttpStatusCode.Created);
        var created = (await response.Content.ReadFromJsonAsync<Terms>(Ct))!;
        created.ShouldBe(new Terms(created.Id, "NET30", "30 days", 30));
        response.Headers.Location!.ToString().ShouldBe($"{Url}/{created.Id}");
        foreach (var role in new[] { "Admin", "Sales", "Warehouse", "Finance" })
        {
            using var client = api.CreateClientFor(tenant, role);
            var read = await client.GetAsync($"{Url}/{created.Id}", Ct);
            read.Headers.ETag.ShouldBe(response.Headers.ETag);
            (await read.Content.ReadFromJsonAsync<Terms>(Ct)).ShouldBe(created);
            (await client.GetFromJsonAsync<TermsPage>(Url, Ct))!.PaymentTerms.Select(terms => terms.Code).ShouldBe(["CASH", "NET30"]);
            (await client.GetFromJsonAsync<TermsPage>($"{Url}?search=30", Ct))!.PaymentTerms.ShouldHaveSingleItem().ShouldBe(created);
        }
    }

    [Theory]
    [InlineData("Sales")]
    [InlineData("Warehouse")]
    public async Task Other_roles_cannot_enter_or_change_payment_terms(string role)
    {
        var tenant = Guid.NewGuid();
        var (terms, etag) = await CreateTermsAsync(tenant, "NET30", 30);
        using var client = api.CreateClientFor(tenant, role);

        (await client.PostAsJsonAsync(Url, new { code = "X", name = "X", dueDays = 1 }, Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await SendAsync(client, HttpMethod.Put, $"{Url}/{terms.Id}", etag, new { name = "X", dueDays = 1 })).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    public static TheoryData<string, object> InvalidTerms => new()
    {
        { "code", new { name = "X", dueDays = 30 } },
        { "code", new { code = "NET 30", name = "X", dueDays = 30 } },
        { "code", new { code = "ABCDEFGHIJK", name = "X", dueDays = 30 } },
        { "name", new { code = "NET30", name = " ", dueDays = 30 } },
        { "name", new { code = "NET30", name = new string('x', 101), dueDays = 30 } },
        { "dueDays", new { code = "NET30", name = "X" } },
        { "dueDays", new { code = "NET30", name = "X", dueDays = -1 } },
        { "dueDays", new { code = "NET30", name = "X", dueDays = 366 } },
    };

    [Theory]
    [MemberData(nameof(InvalidTerms))]
    public async Task Invalid_payment_terms_answer_400_naming_the_field(string field, object body)
    {
        using var admin = api.CreateClientFor(Guid.NewGuid(), "Admin");

        await ShouldBeRefusedOnAsync(await admin.PostAsJsonAsync(Url, body, Ct), field);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(365)]
    public async Task The_shortest_and_the_longest_term_are_accepted(int dueDays) =>
        (await CreateTermsAsync(Guid.NewGuid(), "TERMS", dueDays)).Terms.DueDays.ShouldBe(dueDays);

    [Fact]
    public async Task A_code_that_is_already_used_answers_409()
    {
        var tenant = Guid.NewGuid();
        await CreateTermsAsync(tenant, "NET30", 30);
        using var admin = api.CreateClientFor(tenant, "Admin");

        var response = await admin.PostAsJsonAsync(Url, new { code = "net30", name = "Again", dueDays = 30 }, Ct);

        await ShouldConflictAsync(response, "sales.duplicate_payment_terms_code");
    }

    [Fact]
    public async Task An_update_changes_the_name_and_the_days_but_never_the_code()
    {
        var tenant = Guid.NewGuid();
        var (terms, etag) = await CreateTermsAsync(tenant, "NET30", 30);
        using var admin = api.CreateClientFor(tenant, "Admin");

        var response = await SendAsync(admin, HttpMethod.Put, $"{Url}/{terms.Id}", etag, new { code = "OTHER", name = "45 days", dueDays = 45 });

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        response.Headers.ETag!.Tag.ShouldNotBe(etag);
        (await admin.GetFromJsonAsync<Terms>($"{Url}/{terms.Id}", Ct)).ShouldBe(new Terms(terms.Id, "NET30", "45 days", 45));
        await ShouldBeRefusedOnAsync(await SendAsync(admin, HttpMethod.Put, $"{Url}/{terms.Id}", response.Headers.ETag.Tag, new { name = "X" }), "dueDays");
        (await SendAsync(admin, HttpMethod.Put, $"{Url}/{terms.Id}", etag, new { name = "X", dueDays = 1 })).StatusCode.ShouldBe(HttpStatusCode.PreconditionFailed);
        (await SendAsync(admin, HttpMethod.Put, $"{Url}/{terms.Id}", null, new { name = "X", dueDays = 1 })).StatusCode.ShouldBe(HttpStatusCode.PreconditionRequired);
        (await admin.DeleteAsync($"{Url}/{terms.Id}", Ct)).StatusCode.ShouldBe(HttpStatusCode.MethodNotAllowed);
    }

    [Fact]
    public async Task BR13_another_tenants_payment_terms_are_not_found_on_any_endpoint_or_field()
    {
        var (terms, etag) = await CreateTermsAsync(Guid.NewGuid(), "NET30", 30);
        var intruder = await _orders.CreateCompanyAsync();
        var (orderId, orderETag) = await _orders.CreateOrderAsync(intruder);
        using var admin = api.CreateClientFor(intruder.Tenant, "Admin");

        (await admin.GetAsync($"{Url}/{terms.Id}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await admin.GetFromJsonAsync<TermsPage>(Url, Ct))!.Total.ShouldBe(0);
        (await SendAsync(admin, HttpMethod.Put, $"{Url}/{terms.Id}", etag, new { name = "X", dueDays = 1 })).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        await ShouldBeRefusedOnAsync(await admin.PostAsJsonAsync(CustomersUrl, CustomerWith(terms.Id, "104052135"), Ct), "paymentTermsId");
        await ShouldBeRefusedOnAsync(await PutCustomerAsync(admin, intruder.CustomerId, terms.Id), "paymentTermsId");
        await ShouldBeRefusedOnAsync(await ChangeTermsAsync(admin, orderId, orderETag, terms.Id), "paymentTermsId");

        // The same code can be used by another tenant.
        await CreateTermsAsync(intruder.Tenant, "NET30", 15);
    }

    [Fact]
    public async Task BR13_the_payment_terms_of_another_tenants_order_cannot_be_changed()
    {
        var company = await _orders.CreateCompanyAsync();
        var (orderId, etag) = await _orders.CreateOrderAsync(company);
        using var intruder = api.CreateClientFor(Guid.NewGuid(), "Admin");

        (await ChangeTermsAsync(intruder, orderId, etag, null)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task A_customer_can_have_payment_terms_or_none()
    {
        var tenant = Guid.NewGuid();
        var (terms, _) = await CreateTermsAsync(tenant, "NET30", 30);
        using var sales = api.CreateClientFor(tenant, "Sales");

        var created = await sales.PostAsJsonAsync(CustomersUrl, CustomerWith(terms.Id), Ct);
        created.StatusCode.ShouldBe(HttpStatusCode.Created);
        var customer = await created.Content.ReadFromJsonAsync<JsonElement>(Ct);
        customer.GetProperty("paymentTermsId").GetGuid().ShouldBe(terms.Id);

        var customerId = customer.GetProperty("id").GetGuid();
        (await PutCustomerAsync(sales, customerId, null)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await sales.GetFromJsonAsync<JsonElement>($"{CustomersUrl}/{customerId}", Ct)).GetProperty("paymentTermsId").ValueKind.ShouldBe(JsonValueKind.Null);
    }

    [Fact]
    public async Task BR08_an_order_keeps_the_payment_terms_the_customer_had()
    {
        var company = await _orders.CreateCompanyAsync();
        var (terms, etag) = await CreateTermsAsync(company.Tenant, "NET30", 30);
        using var admin = api.CreateClientFor(company.Tenant, "Admin");
        (await PutCustomerAsync(admin, company.CustomerId, terms.Id)).StatusCode.ShouldBe(HttpStatusCode.OK);
        var (orderId, _) = await _orders.CreateOrderAsync(company);

        (await SendAsync(admin, HttpMethod.Put, $"{Url}/{terms.Id}", etag, new { name = "X", dueDays = 5 })).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await PutCustomerAsync(admin, company.CustomerId, null)).StatusCode.ShouldBe(HttpStatusCode.OK);

        (await TermsOfAsync(admin, orderId)).ShouldBe(("NET30", 30));
        var (later, _) = await _orders.CreateOrderAsync(company);
        (await TermsOfAsync(admin, later)).ShouldBe((null, 0));
    }

    /// <summary>Another agreement is often noticed only when the goods are shipped, so a draft is not required.</summary>
    [Fact]
    public async Task Sales_changes_the_payment_terms_of_an_order_also_after_a_shipment()
    {
        var company = await _orders.CreateCompanyAsync();
        var bolt = await _orders.CreateItemWithStockAsync(company, "BOLT", 5m);
        var order = await _orders.CreatePartiallyShippedOrderAsync(company, (bolt, 3m));
        var (terms, _) = await CreateTermsAsync(company.Tenant, "NET60", 60);
        using var sales = api.CreateClientFor(company.Tenant, "Sales");

        var changed = await ChangeTermsAsync(sales, order.Id, order.ETag, terms.Id);

        changed.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await TermsOfAsync(sales, order.Id)).ShouldBe(("NET60", 60));
        (await _orders.ReadOrderAsync(company, order.Id)).Status.ShouldBe("PartiallyShipped");
        (await ChangeTermsAsync(sales, order.Id, order.ETag, null)).StatusCode.ShouldBe(HttpStatusCode.PreconditionFailed);
        (await ChangeTermsAsync(sales, order.Id, null, null)).StatusCode.ShouldBe(HttpStatusCode.PreconditionRequired);
        await ShouldBeRefusedOnAsync(await ChangeTermsAsync(sales, order.Id, changed.Headers.ETag!.Tag, Guid.NewGuid()), "paymentTermsId");

        (await ChangeTermsAsync(sales, order.Id, changed.Headers.ETag!.Tag, null)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await TermsOfAsync(sales, order.Id)).ShouldBe((null, 0));
    }

    /// <summary>
    /// Null removes the terms, so a body without the field, for example with its name misspelled, must not be read
    /// as null: the next invoice would be due at once, and it could not be corrected.
    /// </summary>
    [Fact]
    public async Task A_change_that_does_not_name_the_payment_terms_answers_400_and_keeps_them()
    {
        var company = await _orders.CreateCompanyAsync();
        var (terms, _) = await CreateTermsAsync(company.Tenant, "NET30", 30);
        var (orderId, etag) = await _orders.CreateOrderAsync(company);
        using var sales = api.CreateClientFor(company.Tenant, "Sales");
        etag = (await ChangeTermsAsync(sales, orderId, etag, terms.Id)).Headers.ETag!.Tag;

        await ShouldBeRefusedOnAsync(
            await SendAsync(sales, HttpMethod.Put, $"{OrdersUrl}/{orderId}/payment-terms", etag, new { paymentTermId = terms.Id }), "paymentTermsId");

        (await TermsOfAsync(sales, orderId)).ShouldBe(("NET30", 30));
    }

    [Theory]
    [InlineData("Warehouse")]
    [InlineData("Finance")]
    public async Task Roles_that_cannot_change_orders_cannot_change_their_payment_terms(string role)
    {
        var company = await _orders.CreateCompanyAsync();
        var (orderId, etag) = await _orders.CreateOrderAsync(company);
        using var client = api.CreateClientFor(company.Tenant, role);

        (await ChangeTermsAsync(client, orderId, etag, null)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task The_payment_terms_of_a_cancelled_order_cannot_be_changed()
    {
        var company = await _orders.CreateCompanyAsync();
        var (orderId, etag) = await _orders.CreateOrderAsync(company);
        using var sales = api.CreateClientFor(company.Tenant, "Sales");
        var cancelled = await SendAsync(sales, HttpMethod.Post, $"{OrdersUrl}/{orderId}/cancel", etag, null);

        await ShouldConflictAsync(await ChangeTermsAsync(sales, orderId, cancelled.Headers.ETag!.Tag, null), "sales.order_finished");
    }

    private async Task<(Terms Terms, string ETag)> CreateTermsAsync(Guid tenant, string code, int dueDays)
    {
        using var admin = api.CreateClientFor(tenant, "Admin");
        var response = await admin.PostAsJsonAsync(Url, new { code, name = $"{dueDays} days", dueDays }, Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.Created);
        return ((await response.Content.ReadFromJsonAsync<Terms>(Ct))!, response.Headers.ETag!.Tag);
    }

    private static object CustomerWith(Guid? paymentTermsId, string taxId = "100002887") =>
        new { name = "Alfa d.o.o.", taxId, registrationNo = "07023014", address = "Bulevar 1", postalCode = "11000", city = "Beograd", paymentTermsId };

    private static async Task<HttpResponseMessage> PutCustomerAsync(HttpClient client, Guid customerId, Guid? paymentTermsId)
    {
        var etag = (await client.GetAsync($"{CustomersUrl}/{customerId}", Ct)).Headers.ETag!.Tag;
        return await SendAsync(client, HttpMethod.Put, $"{CustomersUrl}/{customerId}", etag, CustomerWith(paymentTermsId));
    }

    private static Task<HttpResponseMessage> ChangeTermsAsync(HttpClient client, Guid orderId, string? etag, Guid? paymentTermsId) =>
        SendAsync(client, HttpMethod.Put, $"{OrdersUrl}/{orderId}/payment-terms", etag, new { paymentTermsId });

    private static async Task<(string? Code, int Days)> TermsOfAsync(HttpClient client, Guid orderId)
    {
        var order = await client.GetFromJsonAsync<JsonElement>($"{OrdersUrl}/{orderId}", Ct);
        return (order.GetProperty("paymentTermsCode").GetString(), order.GetProperty("paymentDueDays").GetInt32());
    }

    private static async Task ShouldBeRefusedOnAsync(HttpResponseMessage response, string field)
    {
        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        problem.GetProperty("errors").EnumerateObject().Select(error => error.Name).ShouldBe([field]);
    }

    private static async Task ShouldConflictAsync(HttpResponseMessage response, string code)
    {
        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("code").GetString().ShouldBe(code);
    }
}
