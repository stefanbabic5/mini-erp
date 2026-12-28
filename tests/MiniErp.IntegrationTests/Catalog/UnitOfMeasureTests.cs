using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Shouldly;
using static MiniErp.IntegrationTests.Sales.SalesOrderTestData;

namespace MiniErp.IntegrationTests.Catalog;

/// <summary>
/// <c>/api/catalog/units-of-measure</c> and how an item refers to them (BR-25). What a line and an invoice copy is
/// tested in <c>UnitOfMeasureOnInvoiceTests</c>. Every test uses a fresh tenant.
/// </summary>
public class UnitOfMeasureTests(ApiFactory api)
{
    private const string Url = "/api/catalog/units-of-measure";
    private const string ItemsUrl = "/api/catalog/items";

    private sealed record Unit(Guid Id, string Code, string OfficialCode);

    private sealed record UnitPage(Unit[] UnitsOfMeasure, int Skip, int Take, int Total);

    private sealed record Item(Guid Id, Guid? UnitOfMeasureId);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>The unit "kom" of the client's tenant, for tests that only need an item. The first call creates it.</summary>
    public static async Task<Guid> PieceAsync(HttpClient client)
    {
        var created = await client.PostAsJsonAsync(Url, Body("kom", "H87"), Ct);
        if (created.StatusCode == HttpStatusCode.Created)
        {
            return (await created.Content.ReadFromJsonAsync<Unit>(Ct))!.Id;
        }

        created.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        return (await client.GetFromJsonAsync<UnitPage>(Url, Ct))!.UnitsOfMeasure.Single(unit => unit.Code == "kom").Id;
    }

    public static async Task<Guid> CreateUnitAsync(HttpClient client, string code, string officialCode)
    {
        var response = await client.PostAsJsonAsync(Url, Body(code, officialCode), Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.Created);
        return (await response.Content.ReadFromJsonAsync<Unit>(Ct))!.Id;
    }

    [Fact]
    public async Task Warehouse_enters_units_and_everyone_reads_them_ordered_by_code()
    {
        var tenant = Guid.NewGuid();
        using var warehouse = api.CreateClientFor(tenant, "Warehouse");

        var response = await warehouse.PostAsJsonAsync(Url, Body(" kom ", " H87 "), Ct);
        await CreateUnitAsync(warehouse, "kg", "KGM");

        response.StatusCode.ShouldBe(HttpStatusCode.Created);
        var created = (await response.Content.ReadFromJsonAsync<Unit>(Ct))!;
        created.ShouldBe(new Unit(created.Id, "kom", "H87"));
        response.Headers.Location!.ToString().ShouldBe($"{Url}/{created.Id}");
        foreach (var role in new[] { "Admin", "Sales", "Warehouse", "Finance" })
        {
            using var client = api.CreateClientFor(tenant, role);
            var read = await client.GetAsync($"{Url}/{created.Id}", Ct);
            read.Headers.ETag.ShouldBe(response.Headers.ETag);
            (await read.Content.ReadFromJsonAsync<Unit>(Ct)).ShouldBe(created);
            (await client.GetFromJsonAsync<UnitPage>(Url, Ct))!.UnitsOfMeasure.Select(unit => unit.Code).ShouldBe(["kg", "kom"]);
            (await client.GetFromJsonAsync<UnitPage>($"{Url}?search=h87", Ct))!.UnitsOfMeasure.ShouldBe([created]);
        }
    }

    [Theory]
    [InlineData("Sales")]
    [InlineData("Finance")]
    public async Task Roles_that_cannot_write_items_cannot_enter_or_change_units(string role)
    {
        var tenant = Guid.NewGuid();
        using var admin = api.CreateClientFor(tenant, "Admin");
        var id = await PieceAsync(admin);
        using var client = api.CreateClientFor(tenant, role);

        (await client.PostAsJsonAsync(Url, Body("kg", "KGM"), Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await SendAsync(client, HttpMethod.Put, $"{Url}/{id}", "\"1\"", Body(null, "KGM"))).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    public static TheoryData<string, object> InvalidUnits => new()
    {
        { "code", Body(null, "H87") },
        { "code", Body(" ", "H87") },
        { "code", Body("12345678901", "H87") },
        { "code", Body("ko\nm", "H87") },
        { "officialCode", Body("kom", null) },
        { "officialCode", Body("kom", "H") },
        { "officialCode", Body("kom", "H877") },
        { "officialCode", Body("kom", "h87") }, // sent as it is, and the official codes are in upper case
        { "officialCode", Body("kom", "Н87") }, // a Cyrillic letter
        { "officialCode", Body("kom", "H 7") },
    };

    [Theory]
    [MemberData(nameof(InvalidUnits))]
    public async Task An_invalid_unit_answers_400_naming_the_field(string field, object body)
    {
        using var admin = api.CreateClientFor(Guid.NewGuid(), "Admin");

        await ShouldBeRefusedOnAsync(await admin.PostAsJsonAsync(Url, body, Ct), field);
    }

    [Fact]
    public async Task A_code_that_is_already_used_answers_409()
    {
        using var admin = api.CreateClientFor(Guid.NewGuid(), "Admin");
        await PieceAsync(admin);

        await ShouldBeConflictAsync(await admin.PostAsJsonAsync(Url, Body("kom", "C62"), Ct), "catalog.duplicate_unit_of_measure");
    }

    [Fact]
    public async Task An_update_changes_the_official_code_but_not_the_code_and_needs_the_current_etag()
    {
        using var admin = api.CreateClientFor(Guid.NewGuid(), "Admin");
        var id = await PieceAsync(admin);
        var url = $"{Url}/{id}";
        var etag = (await admin.GetAsync(url, Ct)).Headers.ETag!.Tag;
        var body = Body("other", "C62");

        (await SendAsync(admin, HttpMethod.Put, url, null, body)).StatusCode.ShouldBe(HttpStatusCode.PreconditionRequired);
        var updated = await SendAsync(admin, HttpMethod.Put, url, etag, body);

        updated.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await admin.GetFromJsonAsync<Unit>(url, Ct)).ShouldBe(new Unit(id, "kom", "C62"));
        (await SendAsync(admin, HttpMethod.Put, url, etag, body)).StatusCode.ShouldBe(HttpStatusCode.PreconditionFailed);
        await ShouldBeRefusedOnAsync(await SendAsync(admin, HttpMethod.Put, url, updated.Headers.ETag!.Tag, Body(null, null)), "officialCode");
        (await admin.DeleteAsync(url, Ct)).StatusCode.ShouldBe(HttpStatusCode.MethodNotAllowed);
    }

    [Fact]
    public async Task BR25_an_item_needs_a_unit_when_it_is_created_and_when_it_is_changed()
    {
        using var admin = api.CreateClientFor(Guid.NewGuid(), "Admin");
        var piece = await PieceAsync(admin);
        var kilogram = await CreateUnitAsync(admin, "kg", "KGM");

        await ShouldBeRefusedOnAsync(await admin.PostAsJsonAsync(ItemsUrl, ItemBody(null), Ct), "unitOfMeasureId");
        await ShouldBeRefusedOnAsync(await admin.PostAsJsonAsync(ItemsUrl, ItemBody(Guid.NewGuid()), Ct), "unitOfMeasureId");
        var created = await admin.PostAsJsonAsync(ItemsUrl, ItemBody(piece), Ct);

        created.StatusCode.ShouldBe(HttpStatusCode.Created);
        var url = created.Headers.Location!.ToString();
        (await admin.GetFromJsonAsync<Item>(url, Ct))!.UnitOfMeasureId.ShouldBe(piece);
        var etag = created.Headers.ETag!.Tag;
        await ShouldBeRefusedOnAsync(await SendAsync(admin, HttpMethod.Put, url, etag, ItemBody(null)), "unitOfMeasureId");
        await ShouldBeRefusedOnAsync(await SendAsync(admin, HttpMethod.Put, url, etag, ItemBody(Guid.NewGuid())), "unitOfMeasureId");
        (await SendAsync(admin, HttpMethod.Put, url, etag, ItemBody(kilogram))).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await admin.GetFromJsonAsync<Item>(url, Ct))!.UnitOfMeasureId.ShouldBe(kilogram);
    }

    [Fact]
    public async Task BR13_another_tenants_unit_is_not_found_on_any_endpoint_or_field()
    {
        using var owner = api.CreateClientFor(Guid.NewGuid(), "Admin");
        var id = await PieceAsync(owner);
        var etag = (await owner.GetAsync($"{Url}/{id}", Ct)).Headers.ETag!.Tag;
        using var intruder = api.CreateClientFor(Guid.NewGuid(), "Admin");

        (await intruder.GetAsync($"{Url}/{id}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await SendAsync(intruder, HttpMethod.Put, $"{Url}/{id}", etag, Body(null, "C62"))).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await intruder.GetFromJsonAsync<UnitPage>(Url, Ct))!.Total.ShouldBe(0);
        await ShouldBeRefusedOnAsync(await intruder.PostAsJsonAsync(ItemsUrl, ItemBody(id), Ct), "unitOfMeasureId");

        // The same code in another tenant is no duplicate.
        var own = await CreateUnitAsync(intruder, "kom", "C62");
        var ownItem = await intruder.PostAsJsonAsync(ItemsUrl, ItemBody(own), Ct);
        await ShouldBeRefusedOnAsync(
            await SendAsync(intruder, HttpMethod.Put, ownItem.Headers.Location!.ToString(), ownItem.Headers.ETag!.Tag, ItemBody(id)), "unitOfMeasureId");
        (await owner.GetFromJsonAsync<Unit>($"{Url}/{id}", Ct))!.OfficialCode.ShouldBe("H87");
    }

    private static object Body(string? code, string? officialCode) => new { code, officialCode };

    private static object ItemBody(Guid? unitOfMeasureId) =>
        new { sku = "BOLT", name = "Bolt", unitPrice = 5m, vatRate = "Standard", unitOfMeasureId };

    private static async Task ShouldBeRefusedOnAsync(HttpResponseMessage response, string field)
    {
        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        problem.GetProperty("errors").EnumerateObject().Select(error => error.Name).ShouldBe([field]);
    }
}
