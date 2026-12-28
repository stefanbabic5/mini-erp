using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Shouldly;
using static MiniErp.IntegrationTests.Sales.SalesOrderTestData;

namespace MiniErp.IntegrationTests.Catalog;

/// <summary>
/// <c>/api/catalog/vat-exemption-reasons</c> and how an item refers to them (BR-23). What a line and an invoice copy
/// is tested in <c>VatExemptionOnInvoiceTests</c>. Every test uses a fresh tenant.
/// </summary>
public class VatExemptionReasonTests(ApiFactory api)
{
    private const string Url = "/api/catalog/vat-exemption-reasons";
    private const string ItemsUrl = "/api/catalog/items";

    private sealed record Reason(Guid Id, string Code, string Category, string TextSr, string TextEn);

    private sealed record ReasonPage(Reason[] VatExemptionReasons, int Skip, int Take, int Total);

    private sealed record Item(Guid Id, string VatRate, Guid? VatExemptionReasonId);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>For tests that only need an exempt item.</summary>
    public static async Task<Guid> CreateReasonAsync(HttpClient client, string code, string category = "E")
    {
        var response = await client.PostAsJsonAsync(Url, Body(code, category), Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.Created);
        return (await response.Content.ReadFromJsonAsync<Reason>(Ct))!.Id;
    }

    [Fact]
    public async Task Finance_enters_reasons_and_everyone_reads_them_ordered_by_code()
    {
        var tenant = Guid.NewGuid();
        using var finance = api.CreateClientFor(tenant, "Finance");

        var response = await finance.PostAsJsonAsync(Url, new { code = " PDV-RS-25-2-3a ", category = "Z", textSr = " Član 25. stav 2. tačka 3a) ", textEn = " Article 25 " }, Ct);
        await CreateReasonAsync(finance, "PDV-RS-24-1-2");

        response.StatusCode.ShouldBe(HttpStatusCode.Created);
        var created = (await response.Content.ReadFromJsonAsync<Reason>(Ct))!;
        created.ShouldBe(new Reason(created.Id, "PDV-RS-25-2-3a", "Z", "Član 25. stav 2. tačka 3a)", "Article 25"));
        response.Headers.Location!.ToString().ShouldBe($"{Url}/{created.Id}");
        foreach (var role in new[] { "Admin", "Sales", "Warehouse", "Finance" })
        {
            using var client = api.CreateClientFor(tenant, role);
            var read = await client.GetAsync($"{Url}/{created.Id}", Ct);
            read.Headers.ETag.ShouldBe(response.Headers.ETag);
            (await read.Content.ReadFromJsonAsync<Reason>(Ct)).ShouldBe(created);
            (await client.GetFromJsonAsync<ReasonPage>(Url, Ct))!.VatExemptionReasons.Select(reason => reason.Code).ShouldBe(["PDV-RS-24-1-2", "PDV-RS-25-2-3a"]);
        }
    }

    [Theory]
    [InlineData("Sales")]
    [InlineData("Warehouse")]
    public async Task Other_roles_cannot_enter_or_change_reasons(string role)
    {
        var tenant = Guid.NewGuid();
        using var admin = api.CreateClientFor(tenant, "Admin");
        var id = await CreateReasonAsync(admin, "PDV-RS-25-2-2");
        using var client = api.CreateClientFor(tenant, role);

        (await client.PostAsJsonAsync(Url, Body("PDV-RS-25-2-1"), Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await SendAsync(client, HttpMethod.Put, $"{Url}/{id}", "\"1\"", Body(null))).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    public static TheoryData<string, object> InvalidReasons => new()
    {
        { "code", Body(null) },
        { "code", Body(" ") },
        { "code", Body("25-2-2") },
        { "code", Body("pdv-rs-25-2-2") }, // the code is sent as it is, and the official ones are in upper case
        { "code", Body("PDV-RS-") },
        { "code", Body("PDV-RS-25--2") },
        { "code", Body("PDV-RS-25-2-") },
        { "code", Body("PDV-RS-25 2") },
        { "code", Body("PDV-RS-25-2-2\n1") },
        { "code", Body("PDV-RS-36б-4") }, // a Cyrillic letter
        { "code", Body("PDV-RS-" + new string('1', 24)) },
        { "category", Body("PDV-RS-25-2-2", null) },
        { "category", Body("PDV-RS-25-2-2", "e") },
        { "category", Body("PDV-RS-25-2-2", "S") }, // with VAT
        { "category", Body("PDV-RS-25-2-2", "AE20") }, // the customer owes the VAT, at a rate an exempt item does not have
        { "textSr", new { code = "PDV-RS-25-2-2", category = "E", textEn = "X" } },
        { "textSr", new { code = "PDV-RS-25-2-2", category = "E", textSr = new string('x', 501), textEn = "X" } },
        { "textEn", new { code = "PDV-RS-25-2-2", category = "E", textSr = "X", textEn = " " } },
        { "textEn", new { code = "PDV-RS-25-2-2", category = "E", textSr = "X", textEn = new string('x', 501) } },
    };

    [Theory]
    [MemberData(nameof(InvalidReasons))]
    public async Task An_invalid_reason_answers_400_naming_the_field(string field, object body)
    {
        using var finance = api.CreateClientFor(Guid.NewGuid(), "Finance");

        await ShouldBeRefusedOnAsync(await finance.PostAsJsonAsync(Url, body, Ct), field);
    }

    [Theory]
    [InlineData("Z")]
    [InlineData("E")]
    [InlineData("R")]
    [InlineData("O")]
    [InlineData("OE")]
    [InlineData("SS")]
    public async Task BR23_every_official_category_without_VAT_is_accepted(string category)
    {
        using var finance = api.CreateClientFor(Guid.NewGuid(), "Finance");
        var id = await CreateReasonAsync(finance, "PDV-RS-25-2-2", category);

        (await finance.GetFromJsonAsync<Reason>($"{Url}/{id}", Ct))!.Category.ShouldBe(category);
    }

    [Fact]
    public async Task A_code_that_is_already_used_answers_409()
    {
        using var finance = api.CreateClientFor(Guid.NewGuid(), "Finance");
        await CreateReasonAsync(finance, "PDV-RS-25-2-2");

        await ShouldBeConflictAsync(await finance.PostAsJsonAsync(Url, Body("PDV-RS-25-2-2"), Ct), "catalog.duplicate_vat_exemption_reason");
    }

    [Fact]
    public async Task An_update_changes_the_category_and_the_texts_but_not_the_code_and_needs_the_current_etag()
    {
        using var finance = api.CreateClientFor(Guid.NewGuid(), "Finance");
        var url = $"{Url}/{await CreateReasonAsync(finance, "PDV-RS-25-2-2")}";
        var etag = (await finance.GetAsync(url, Ct)).Headers.ETag!.Tag;
        var body = new { code = "PDV-RS-25-2-1", category = "O", textSr = "Novi", textEn = "New" };

        (await SendAsync(finance, HttpMethod.Put, url, null, body)).StatusCode.ShouldBe(HttpStatusCode.PreconditionRequired);
        var updated = await SendAsync(finance, HttpMethod.Put, url, etag, body);

        updated.StatusCode.ShouldBe(HttpStatusCode.OK);
        var read = (await finance.GetFromJsonAsync<Reason>(url, Ct))!;
        read.ShouldBe(new Reason(read.Id, "PDV-RS-25-2-2", "O", "Novi", "New"));
        (await SendAsync(finance, HttpMethod.Put, url, etag, body)).StatusCode.ShouldBe(HttpStatusCode.PreconditionFailed);
        await ShouldBeRefusedOnAsync(await SendAsync(finance, HttpMethod.Put, url, updated.Headers.ETag!.Tag, new { category = "O", textSr = "Novi" }), "textEn");
        (await finance.DeleteAsync(url, Ct)).StatusCode.ShouldBe(HttpStatusCode.MethodNotAllowed);
    }

    [Fact]
    public async Task BR23_an_exempt_item_needs_a_reason_and_any_other_item_has_none()
    {
        using var admin = api.CreateClientFor(Guid.NewGuid(), "Admin");
        var reasonId = await CreateReasonAsync(admin, "PDV-RS-25-2-2");
        var unit = await UnitOfMeasureTests.PieceAsync(admin);

        await ShouldBeRefusedOnAsync(await admin.PostAsJsonAsync(ItemsUrl, ItemBody(unit, "Exempt", null), Ct), "vatExemptionReasonId");
        await ShouldBeRefusedOnAsync(await admin.PostAsJsonAsync(ItemsUrl, ItemBody(unit, "Exempt", Guid.NewGuid()), Ct), "vatExemptionReasonId");
        await ShouldBeRefusedOnAsync(await admin.PostAsJsonAsync(ItemsUrl, ItemBody(unit, "Standard", reasonId), Ct), "vatExemptionReasonId");
        var created = await admin.PostAsJsonAsync(ItemsUrl, ItemBody(unit, "Exempt", reasonId), Ct);

        created.StatusCode.ShouldBe(HttpStatusCode.Created);
        var url = created.Headers.Location!.ToString();
        (await admin.GetFromJsonAsync<Item>(url, Ct))!.VatExemptionReasonId.ShouldBe(reasonId);

        // The same on a change, both ways.
        var etag = created.Headers.ETag!.Tag;
        await ShouldBeRefusedOnAsync(await SendAsync(admin, HttpMethod.Put, url, etag, ItemBody(unit, "Exempt", null)), "vatExemptionReasonId");
        await ShouldBeRefusedOnAsync(await SendAsync(admin, HttpMethod.Put, url, etag, ItemBody(unit, "Exempt", Guid.NewGuid())), "vatExemptionReasonId");
        await ShouldBeRefusedOnAsync(await SendAsync(admin, HttpMethod.Put, url, etag, ItemBody(unit, "Reduced", reasonId)), "vatExemptionReasonId");
        etag = (await SendAsync(admin, HttpMethod.Put, url, etag, ItemBody(unit, "Reduced", null))).Headers.ETag!.Tag;
        (await admin.GetFromJsonAsync<Item>(url, Ct))!.ShouldSatisfyAllConditions(
            item => item.VatRate.ShouldBe("Reduced"),
            item => item.VatExemptionReasonId.ShouldBeNull());
        (await SendAsync(admin, HttpMethod.Put, url, etag, ItemBody(unit, "Exempt", reasonId))).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await admin.GetFromJsonAsync<Item>(url, Ct))!.VatExemptionReasonId.ShouldBe(reasonId);
    }

    [Fact]
    public async Task BR13_another_tenants_reason_is_not_found_on_any_endpoint_or_field()
    {
        using var owner = api.CreateClientFor(Guid.NewGuid(), "Admin");
        var id = await CreateReasonAsync(owner, "PDV-RS-25-2-2");
        var etag = (await owner.GetAsync($"{Url}/{id}", Ct)).Headers.ETag!.Tag;
        using var intruder = api.CreateClientFor(Guid.NewGuid(), "Admin");
        var unit = await UnitOfMeasureTests.PieceAsync(intruder);

        (await intruder.GetAsync($"{Url}/{id}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await SendAsync(intruder, HttpMethod.Put, $"{Url}/{id}", etag, Body(null))).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await intruder.GetFromJsonAsync<ReasonPage>(Url, Ct))!.Total.ShouldBe(0);
        await ShouldBeRefusedOnAsync(await intruder.PostAsJsonAsync(ItemsUrl, ItemBody(unit, "Exempt", id), Ct), "vatExemptionReasonId");
        var ownItem = await intruder.PostAsJsonAsync(ItemsUrl, ItemBody(unit, "Standard", null), Ct);
        await ShouldBeRefusedOnAsync(
            await SendAsync(intruder, HttpMethod.Put, ownItem.Headers.Location!.ToString(), ownItem.Headers.ETag!.Tag, ItemBody(unit, "Exempt", id)), "vatExemptionReasonId");

        // The same code in another tenant is no duplicate.
        await CreateReasonAsync(intruder, "PDV-RS-25-2-2");
        (await owner.GetFromJsonAsync<Reason>($"{Url}/{id}", Ct))!.TextSr.ShouldBe("Tekst");
    }

    private static object Body(string? code, string? category = "E") => new { code, category, textSr = "Tekst", textEn = "Text" };

    private static object ItemBody(Guid unitOfMeasureId, string vatRate, Guid? vatExemptionReasonId) =>
        new { sku = "LAND", name = "Land", unitPrice = 5m, vatRate, vatExemptionReasonId, unitOfMeasureId };

    private static async Task ShouldBeRefusedOnAsync(HttpResponseMessage response, string field)
    {
        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        problem.GetProperty("errors").EnumerateObject().Select(error => error.Name).ShouldBe([field]);
    }
}
