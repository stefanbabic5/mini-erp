using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Shouldly;

namespace MiniErp.IntegrationTests.Inventory;

/// <summary>
/// <c>/api/inventory/warehouses</c>: create, read, list, update with optimistic concurrency, and
/// tenant isolation (BR-13). Every test uses fresh tenants, so they never see each other's warehouses.
/// </summary>
public class WarehouseEndpointTests(ApiFactory api)
{
    private const string Url = "/api/inventory/warehouses";

    internal sealed record Warehouse(Guid Id, string Code, string Name, bool IsBlocked);

    internal sealed record WarehousePage(Warehouse[] Warehouses, int Skip, int Take, int Total);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Warehouse_role_creates_a_warehouse_and_reads_it_back()
    {
        using var warehouse = api.CreateClientFor(Guid.NewGuid(), "Warehouse");

        var created = await warehouse.PostAsJsonAsync(Url, NewWarehouse("MAIN", "Main warehouse"), Ct);

        created.StatusCode.ShouldBe(HttpStatusCode.Created);
        created.Headers.ETag.ShouldNotBeNull();
        var body = await created.Content.ReadFromJsonAsync<Warehouse>(Ct);
        body.ShouldNotBeNull();
        created.Headers.Location!.ToString().ShouldBe($"{Url}/{body.Id}");
        body.ShouldBe(new Warehouse(body.Id, "MAIN", "Main warehouse", IsBlocked: false));

        var read = await warehouse.GetFromJsonAsync<Warehouse>($"{Url}/{body.Id}", Ct);
        read.ShouldBe(body);
    }

    [Theory]
    [InlineData("Admin")]
    [InlineData("Sales")]
    [InlineData("Warehouse")]
    [InlineData("Finance")]
    public async Task Every_role_can_read_warehouses(string role)
    {
        var tenant = Guid.NewGuid();
        var warehouse = await CreateAsync(tenant, "READ1");
        using var client = api.CreateClientFor(tenant, role);

        (await client.GetAsync(Url, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await client.GetAsync($"{Url}/{warehouse.Id}", Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Theory]
    [InlineData("Sales")]
    [InlineData("Finance")]
    public async Task Roles_without_warehouses_write_cannot_change_warehouses(string role)
    {
        var tenant = Guid.NewGuid();
        var (warehouse, etag) = await CreateWithETagAsync(tenant, "LOCKED1");
        using var client = api.CreateClientFor(tenant, role);

        (await client.PostAsJsonAsync(Url, NewWarehouse("NEW1"), Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await PutAsync(client, warehouse.Id, etag, new { name = "Changed" })).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await client.PostAsync($"{Url}/{warehouse.Id}/block", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await client.PostAsync($"{Url}/{warehouse.Id}/unblock", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Duplicate_code_in_the_same_tenant_answers_409()
    {
        var tenant = Guid.NewGuid();
        await CreateAsync(tenant, "DUP1");
        using var admin = api.CreateClientFor(tenant, "Admin");

        var response = await admin.PostAsJsonAsync(Url, NewWarehouse("DUP1"), Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        problem.GetProperty("code").GetString().ShouldBe("inventory.duplicate_warehouse_code");
    }

    [Fact]
    public async Task Code_is_trimmed_and_stored_in_upper_case()
    {
        using var admin = api.CreateClientFor(Guid.NewGuid(), "Admin");

        var response = await admin.PostAsJsonAsync(Url, NewWarehouse(" main2 "), Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.Created);
        (await response.Content.ReadFromJsonAsync<Warehouse>(Ct))!.Code.ShouldBe("MAIN2");
    }

    [Fact]
    public async Task Codes_that_differ_only_in_case_are_duplicates()
    {
        var tenant = Guid.NewGuid();
        await CreateAsync(tenant, "CASE1");
        using var admin = api.CreateClientFor(tenant, "Admin");

        var response = await admin.PostAsJsonAsync(Url, NewWarehouse("case1"), Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task BR13_the_same_code_in_another_tenant_is_allowed()
    {
        await CreateAsync(Guid.NewGuid(), "SHARED1");

        using var other = api.CreateClientFor(Guid.NewGuid(), "Admin");
        var response = await other.PostAsJsonAsync(Url, NewWarehouse("SHARED1"), Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.Created);
    }

    public static TheoryData<string, object> InvalidWarehouses => new()
    {
        { "code", new { name = "X" } },
        { "code", new { code = "", name = "X" } },
        { "code", new { code = "MAIN-1", name = "X" } },
        { "code", new { code = "ma\u0131n", name = "X" } },   // dotless i: stays non-ASCII after upper-casing
        { "code", new { code = "\u017Fku1", name = "X" } },  // long s: upper-cases to "S", must still be refused
        { "code", new { code = "ELEVENCHARS", name = "X" } },
        { "name", new { code = "OK1" } },
        { "name", new { code = "OK1", name = " " } },
        { "name", new { code = "OK1", name = new string('x', 101) } },
    };

    [Theory]
    [MemberData(nameof(InvalidWarehouses))]
    public async Task Invalid_warehouse_answers_400_naming_the_field(string field, object body)
    {
        using var admin = api.CreateClientFor(Guid.NewGuid(), "Admin");

        var response = await admin.PostAsJsonAsync(Url, body, Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        problem.GetProperty("errors").TryGetProperty(field, out _).ShouldBeTrue($"expected an error for '{field}'");
    }

    [Fact]
    public async Task Update_with_the_current_etag_renames_the_warehouse_and_changes_its_etag()
    {
        var tenant = Guid.NewGuid();
        var (warehouse, etag) = await CreateWithETagAsync(tenant, "UPD1");
        using var client = api.CreateClientFor(tenant, "Warehouse");

        var response = await PutAsync(client, warehouse.Id, etag, new { name = "Renamed" });

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        response.Headers.ETag!.Tag.ShouldNotBe(etag);
        (await response.Content.ReadFromJsonAsync<Warehouse>(Ct)).ShouldBe(warehouse with { Name = "Renamed" });
    }

    [Fact]
    public async Task Update_never_changes_the_code()
    {
        var tenant = Guid.NewGuid();
        var (warehouse, etag) = await CreateWithETagAsync(tenant, "FIXED1");
        using var client = api.CreateClientFor(tenant, "Warehouse");

        var response = await PutAsync(client, warehouse.Id, etag, new { code = "OTHER1", name = "Renamed" });

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await client.GetFromJsonAsync<Warehouse>($"{Url}/{warehouse.Id}", Ct))!.Code.ShouldBe("FIXED1");
    }

    [Fact]
    public async Task Update_with_a_stale_etag_answers_412_and_keeps_the_other_change()
    {
        var tenant = Guid.NewGuid();
        var (warehouse, staleETag) = await CreateWithETagAsync(tenant, "RACE1");
        using var client = api.CreateClientFor(tenant, "Warehouse");

        (await PutAsync(client, warehouse.Id, staleETag, new { name = "First change" })).StatusCode.ShouldBe(HttpStatusCode.OK);

        var response = await PutAsync(client, warehouse.Id, staleETag, new { name = "Lost update" });

        response.StatusCode.ShouldBe(HttpStatusCode.PreconditionFailed);
        (await client.GetFromJsonAsync<Warehouse>($"{Url}/{warehouse.Id}", Ct))!.Name.ShouldBe("First change");
    }

    [Fact]
    public async Task Update_without_if_match_answers_428()
    {
        var tenant = Guid.NewGuid();
        var warehouse = await CreateAsync(tenant, "NOMATCH1");
        using var client = api.CreateClientFor(tenant, "Warehouse");

        var response = await client.PutAsJsonAsync($"{Url}/{warehouse.Id}", new { name = "Changed" }, Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.PreconditionRequired);
    }

    [Fact]
    public async Task Invalid_update_answers_400_naming_the_field()
    {
        var tenant = Guid.NewGuid();
        var (warehouse, etag) = await CreateWithETagAsync(tenant, "BAD1");
        using var client = api.CreateClientFor(tenant, "Warehouse");

        var response = await PutAsync(client, warehouse.Id, etag, new { name = "" });

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        problem.GetProperty("errors").TryGetProperty("name", out _).ShouldBeTrue();
    }

    [Fact]
    public async Task BR17_block_and_unblock_change_the_flag()
    {
        var tenant = Guid.NewGuid();
        var created = await CreateAsync(tenant, "CLOSING");
        created.IsBlocked.ShouldBeFalse();
        using var warehouse = api.CreateClientFor(tenant, "Warehouse");

        (await warehouse.PostAsync($"{Url}/{created.Id}/block", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await warehouse.GetFromJsonAsync<Warehouse>($"{Url}/{created.Id}", Ct))!.IsBlocked.ShouldBeTrue();

        (await warehouse.PostAsync($"{Url}/{created.Id}/unblock", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await warehouse.GetFromJsonAsync<Warehouse>($"{Url}/{created.Id}", Ct))!.IsBlocked.ShouldBeFalse();
    }

    [Fact]
    public async Task BR12_warehouses_cannot_be_deleted()
    {
        var tenant = Guid.NewGuid();
        var warehouse = await CreateAsync(tenant, "KEEP1");
        using var admin = api.CreateClientFor(tenant, "Admin");

        var response = await admin.DeleteAsync($"{Url}/{warehouse.Id}", Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.MethodNotAllowed);
    }

    [Fact]
    public async Task List_is_ordered_by_code_searchable_and_paged()
    {
        var tenant = Guid.NewGuid();
        await CreateAsync(tenant, "C3", "North");
        await CreateAsync(tenant, "A1", "Main");
        await CreateAsync(tenant, "B2", "South depot");
        using var sales = api.CreateClientFor(tenant, "Sales");

        var all = await sales.GetFromJsonAsync<WarehousePage>(Url, Ct);
        all!.Warehouses.Select(w => w.Code).ShouldBe(["A1", "B2", "C3"]);
        all.Total.ShouldBe(3);

        var second = await sales.GetFromJsonAsync<WarehousePage>($"{Url}?skip=1&take=1", Ct);
        second!.Warehouses.ShouldHaveSingleItem().Code.ShouldBe("B2");
        second.Total.ShouldBe(3);

        var search = await sales.GetFromJsonAsync<WarehousePage>($"{Url}?search=depot", Ct);
        search!.Warehouses.ShouldHaveSingleItem().Code.ShouldBe("B2");
    }

    [Fact]
    public async Task BR13_another_tenants_warehouse_is_not_found_on_any_endpoint()
    {
        var owner = Guid.NewGuid();
        var (warehouse, etag) = await CreateWithETagAsync(owner, "SECRET1");
        using var intruder = api.CreateClientFor(Guid.NewGuid(), "Admin");

        (await intruder.GetAsync($"{Url}/{warehouse.Id}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await PutAsync(intruder, warehouse.Id, etag, new { name = "Hacked" })).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await intruder.PostAsync($"{Url}/{warehouse.Id}/block", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await intruder.PostAsync($"{Url}/{warehouse.Id}/unblock", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);

        var list = await intruder.GetFromJsonAsync<WarehousePage>($"{Url}?search=SECRET", Ct);
        list!.Warehouses.ShouldBeEmpty();
        list.Total.ShouldBe(0);

        // The owner's warehouse is untouched.
        using var ownerClient = api.CreateClientFor(owner, "Admin");
        (await ownerClient.GetFromJsonAsync<Warehouse>($"{Url}/{warehouse.Id}", Ct)).ShouldBe(warehouse);
    }

    private static object NewWarehouse(string code, string name = "Warehouse") => new { code, name };

    private async Task<Warehouse> CreateAsync(Guid tenant, string code, string name = "Warehouse") =>
        (await CreateWithETagAsync(tenant, code, name)).Warehouse;

    private async Task<(Warehouse Warehouse, string ETag)> CreateWithETagAsync(Guid tenant, string code, string name = "Warehouse")
    {
        using var admin = api.CreateClientFor(tenant, "Admin");
        var response = await admin.PostAsJsonAsync(Url, NewWarehouse(code, name), Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.Created);
        var warehouse = await response.Content.ReadFromJsonAsync<Warehouse>(Ct);
        return (warehouse!, response.Headers.ETag!.Tag);
    }

    private static Task<HttpResponseMessage> PutAsync(HttpClient client, Guid id, string etag, object body)
    {
        var request = new HttpRequestMessage(HttpMethod.Put, $"{Url}/{id}") { Content = JsonContent.Create(body) };
        request.Headers.IfMatch.Add(new EntityTagHeaderValue(etag));
        return client.SendAsync(request, Ct);
    }
}
