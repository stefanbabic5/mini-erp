using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using MiniErp.IntegrationTests.Sales;
using Shouldly;

namespace MiniErp.IntegrationTests;

/// <summary>
/// <c>/api/platform/company</c>: who the tenant is, as its documents will name it. One record per tenant,
/// created by the first <c>PUT</c>.
/// </summary>
public class CompanyInformationTests(ApiFactory api)
{
    private const string Url = "/api/platform/company";
    private const string PibA = "100002887";
    private const string PibB = "104052135";

    private sealed record Company(string Name, string TaxId, string RegistrationNo, string Address, string PostalCode, string City);

    private readonly SalesOrderTestData _database = new(api);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Admin_enters_the_company_and_reads_it_back()
    {
        using var admin = api.CreateClientFor(Guid.NewGuid(), "Admin");

        var response = await admin.PutAsJsonAsync(Url, NewCompany(name: "  Alfa d.o.o.  "), Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        response.Headers.ETag.ShouldNotBeNull();
        var read = await admin.GetAsync(Url, Ct);
        read.StatusCode.ShouldBe(HttpStatusCode.OK);
        read.Headers.ETag.ShouldBe(response.Headers.ETag);
        (await read.Content.ReadFromJsonAsync<Company>(Ct))
            .ShouldBe(new Company("Alfa d.o.o.", PibA, "07023014", "Bulevar 1", "11000", "Beograd"));
    }

    [Theory]
    [InlineData("Admin")]
    [InlineData("Sales")]
    [InlineData("Warehouse")]
    [InlineData("Finance")]
    public async Task Every_role_can_read_the_company_which_answers_404_until_it_is_entered(string role)
    {
        var tenant = Guid.NewGuid();
        using var client = api.CreateClientFor(tenant, role);

        var before = await client.GetAsync(Url, Ct);
        await EnterAsync(tenant);
        var after = await client.GetAsync(Url, Ct);

        before.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        after.StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Theory]
    [InlineData("Sales")]
    [InlineData("Warehouse")]
    [InlineData("Finance")]
    public async Task Only_an_admin_can_change_the_company(string role)
    {
        using var client = api.CreateClientFor(Guid.NewGuid(), role);

        (await client.PutAsJsonAsync(Url, NewCompany(), Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    public static TheoryData<string, object> InvalidCompanies => new()
    {
        { "name", new { name = " ", taxId = PibA, registrationNo = "07023014", address = "A", postalCode = "11000", city = "Beograd" } },
        { "name", new { name = new string('x', 101), taxId = PibA, registrationNo = "07023014", address = "A", postalCode = "11000", city = "Beograd" } },
        { "address", new { name = "X", taxId = PibA, registrationNo = "07023014", postalCode = "11000", city = "Beograd" } },
        { "postalCode", new { name = "X", taxId = PibA, registrationNo = "07023014", address = "A", city = "Beograd" } },
        { "postalCode", new { name = "X", taxId = PibA, registrationNo = "07023014", address = "A", postalCode = "1100", city = "Beograd" } },
        { "postalCode", new { name = "X", taxId = PibA, registrationNo = "07023014", address = "A", postalCode = "110000", city = "Beograd" } },
        { "postalCode", new { name = "X", taxId = PibA, registrationNo = "07023014", address = "A", postalCode = "1100O", city = "Beograd" } },
        { "postalCode", new { name = "X", taxId = PibA, registrationNo = "07023014", address = "A", postalCode = "١١٠٠٠", city = "Beograd" } },
        { "city", new { name = "X", taxId = PibA, registrationNo = "07023014", address = "A", postalCode = "11000", city = " " } },
        { "city", new { name = "X", taxId = PibA, registrationNo = "07023014", address = "A", postalCode = "11000", city = new string('x', 101) } },
        { "address", new { name = "X", taxId = PibA, registrationNo = "07023014", address = new string('x', 201), postalCode = "11000", city = "Beograd" } },
    };

    [Theory]
    [MemberData(nameof(InvalidCompanies))]
    public Task Invalid_company_answers_400_naming_the_field(string field, object body) => ShouldBeRefusedAsync(field, body);

    [Theory]
    [InlineData("taxId", "100002888", "07023014")] // wrong check digit
    [InlineData("taxId", null, "07023014")]
    [InlineData("registrationNo", PibA, "0702301")]
    [InlineData("registrationNo", PibA, null)]
    public Task BR15_the_company_needs_a_valid_pib_and_registration_number(string field, string? taxId, string? registrationNo) =>
        ShouldBeRefusedAsync(field, new { name = "X", taxId, registrationNo, address = "A", postalCode = "11000", city = "Beograd" });

    [Fact]
    public async Task BR13_every_tenant_has_its_own_company()
    {
        var alfa = Guid.NewGuid();
        var beta = Guid.NewGuid();
        using var alfaAdmin = api.CreateClientFor(alfa, "Admin");
        using var betaAdmin = api.CreateClientFor(beta, "Admin");
        await EnterAsync(alfa);

        (await betaAdmin.GetAsync(Url, Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await betaAdmin.PutAsJsonAsync(Url, NewCompany(name: "Beta a.d.", taxId: PibB), Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);

        (await alfaAdmin.GetFromJsonAsync<Company>(Url, Ct))!.Name.ShouldBe("Alfa d.o.o.");
        (await betaAdmin.GetFromJsonAsync<Company>(Url, Ct))!.Name.ShouldBe("Beta a.d.");
    }

    [Fact]
    public async Task Update_with_the_current_etag_changes_the_company_and_its_etag()
    {
        var tenant = Guid.NewGuid();
        var etag = await EnterAsync(tenant);
        using var admin = api.CreateClientFor(tenant, "Admin");

        var response = await PutAsync(admin, etag, new { name = "Alfa Group d.o.o.", taxId = PibB, registrationNo = "17123456", address = "Nova 2", postalCode = "21000", city = "Novi Sad" });

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        response.Headers.ETag!.Tag.ShouldNotBe(etag);
        (await admin.GetFromJsonAsync<Company>(Url, Ct))
            .ShouldBe(new Company("Alfa Group d.o.o.", PibB, "17123456", "Nova 2", "21000", "Novi Sad"));
    }

    [Fact]
    public async Task Update_with_a_stale_etag_answers_412_and_without_one_428()
    {
        var tenant = Guid.NewGuid();
        var staleETag = await EnterAsync(tenant);
        using var admin = api.CreateClientFor(tenant, "Admin");
        (await PutAsync(admin, staleETag, NewCompany(name: "First change"))).StatusCode.ShouldBe(HttpStatusCode.OK);

        (await PutAsync(admin, staleETag, NewCompany(name: "Lost update"))).StatusCode.ShouldBe(HttpStatusCode.PreconditionFailed);
        (await admin.PutAsJsonAsync(Url, NewCompany(name: "Lost update"), Ct)).StatusCode.ShouldBe(HttpStatusCode.PreconditionRequired);

        (await admin.GetFromJsonAsync<Company>(Url, Ct))!.Name.ShouldBe("First change");
    }

    [Fact]
    public async Task An_etag_for_a_company_that_is_not_entered_yet_answers_412()
    {
        using var admin = api.CreateClientFor(Guid.NewGuid(), "Admin");

        (await PutAsync(admin, "\"1\"", NewCompany())).StatusCode.ShouldBe(HttpStatusCode.PreconditionFailed);

        (await admin.GetAsync(Url, Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Of_two_first_entries_at_the_same_time_the_second_answers_412_and_changes_nothing()
    {
        var tenant = Guid.NewGuid();
        using var admin = api.CreateClientFor(tenant, "Admin");

        // Another transaction has entered the company and has not committed yet, so the request does not see
        // it, tries to enter the company too and waits at the key.
        await using var first = await _database.OpenTransactionAsync(
            """
            INSERT INTO platform.company_information (tenant_id, name, tax_id, registration_no, address, created_at, updated_at)
            VALUES (@tenant, 'First', '100002887', '07023014', 'A', now(), now()) RETURNING @id
            """,
            Guid.Empty,
            tenant);

        var second = admin.PutAsJsonAsync(Url, NewCompany(name: "Second"), Ct);
        (await _database.WaitUntilBlockedByAsync(first.Connection.ProcessID, second)).ShouldNotBeNull("the second entry should be waiting for the first");
        await first.CommitAsync(Ct);

        (await second).StatusCode.ShouldBe(HttpStatusCode.PreconditionFailed);
        (await admin.GetFromJsonAsync<Company>(Url, Ct))!.Name.ShouldBe("First");
    }

    [Fact]
    public async Task The_company_cannot_be_deleted()
    {
        var tenant = Guid.NewGuid();
        await EnterAsync(tenant);
        using var admin = api.CreateClientFor(tenant, "Admin");

        (await admin.DeleteAsync(Url, Ct)).StatusCode.ShouldBe(HttpStatusCode.MethodNotAllowed);
    }

    private static object NewCompany(string name = "Alfa d.o.o.", string taxId = PibA) =>
        new { name, taxId, registrationNo = "07023014", address = "Bulevar 1", postalCode = "11000", city = "Beograd" };

    /// <summary>Enters the tenant's company for the first time and returns its ETag.</summary>
    private async Task<string> EnterAsync(Guid tenant)
    {
        using var admin = api.CreateClientFor(tenant, "Admin");
        var response = await admin.PutAsJsonAsync(Url, NewCompany(), Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        return response.Headers.ETag!.Tag;
    }

    private static Task<HttpResponseMessage> PutAsync(HttpClient client, string etag, object body)
    {
        var request = new HttpRequestMessage(HttpMethod.Put, Url) { Content = JsonContent.Create(body) };
        request.Headers.IfMatch.Add(new EntityTagHeaderValue(etag));
        return client.SendAsync(request, Ct);
    }

    private async Task ShouldBeRefusedAsync(string field, object body)
    {
        using var admin = api.CreateClientFor(Guid.NewGuid(), "Admin");

        var response = await admin.PutAsJsonAsync(Url, body, Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        problem.GetProperty("errors").EnumerateObject().Select(error => error.Name).ShouldBe([field]);
    }
}
