using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MiniErp.IntegrationTests.Sales;
using MiniErp.Platform.Database;
using MiniErp.Platform.Numbering;
using MiniErp.Platform.Time;
using Shouldly;

namespace MiniErp.IntegrationTests;

/// <summary><c>/api/platform/number-series</c>: Admin only, scoped to the caller's tenant.</summary>
public class NumberSeriesEndpointTests(ApiFactory api)
{
    private const string Url = "/api/platform/number-series";

    private sealed record Series(string Code, int? Year, string Prefix, int Digits, long LastNo, string NextNumber);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Admin_sees_every_series_with_defaults_before_first_use()
    {
        using var admin = api.CreateClientFor(Guid.NewGuid(), "Admin");

        var series = await admin.GetFromJsonAsync<Series[]>(Url, TestContext.Current.CancellationToken);

        series.ShouldNotBeNull();
        series.Select(s => s.Code).ShouldBe(["ADJ", "CM", "CUST", "INV", "RCPT", "SHIP", "SHIPR", "SO"]);
        var year = BusinessCalendar.Today(TimeProvider.System).Year;
        series.Single(s => s.Code == "CUST").ShouldBe(new Series("CUST", null, "CUST-", 5, 0, "CUST-00001"));
        series.Single(s => s.Code == "CM").ShouldBe(new Series("CM", year, "CM-", 5, 0, $"CM-{year % 100:D2}-00001"));
        series.Single(s => s.Code == "INV").ShouldBe(new Series("INV", year, "INV-", 5, 0, $"INV-{year % 100:D2}-00001"));
    }

    [Fact]
    public async Task Admin_changes_the_format_and_the_next_number_follows_it()
    {
        var tenant = Guid.NewGuid();
        using var admin = api.CreateClientFor(tenant, "Admin");

        var response = await admin.PutAsJsonAsync($"{Url}/CUST", new { prefix = "K", digits = 3 }, TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        await using var scope = TenantScope.For(api, tenant);
        var next = await scope.Get<INumberSeriesService>().NextAsync(NumberSeriesCodes.Customer, TestContext.Current.CancellationToken);
        next.ShouldBe("K001");
    }

    [Fact]
    public async Task BR13_one_tenants_change_is_invisible_to_another_tenant()
    {
        using var alfa = api.CreateClientFor(Guid.NewGuid(), "Admin");
        using var beta = api.CreateClientFor(Guid.NewGuid(), "Admin");

        (await alfa.PutAsJsonAsync($"{Url}/SO", new { prefix = "ALFA-", digits = 4 }, TestContext.Current.CancellationToken))
            .StatusCode.ShouldBe(HttpStatusCode.OK);
        var betaSeries = await beta.GetFromJsonAsync<Series[]>(Url, TestContext.Current.CancellationToken);

        betaSeries.ShouldNotBeNull();
        betaSeries.Single(s => s.Code == "SO").Prefix.ShouldBe("SO-");
    }

    [Theory]
    [InlineData("Sales")]
    [InlineData("Warehouse")]
    [InlineData("Finance")]
    public async Task Non_admins_get_403(string role)
    {
        using var client = api.CreateClientFor(Guid.NewGuid(), role);

        var list = await client.GetAsync(Url, TestContext.Current.CancellationToken);
        var update = await client.PutAsJsonAsync($"{Url}/CUST", new { prefix = "X-", digits = 5 }, TestContext.Current.CancellationToken);
        var updateYear = await client.PutAsJsonAsync($"{Url}/INV/2026", new { prefix = "X-", digits = 5 }, TestContext.Current.CancellationToken);

        list.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        update.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        updateYear.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    [Theory]
    [InlineData("lower-", 5)]
    [InlineData("TOO-LONG-PREFIX", 5)]
    [InlineData("F-\n", 5)]
    [InlineData("OK-", 2)]
    [InlineData("OK-", 11)]
    public async Task Invalid_format_answers_400_validation_problem(string prefix, int digits)
    {
        using var admin = api.CreateClientFor(Guid.NewGuid(), "Admin");

        var response = await admin.PutAsJsonAsync($"{Url}/CUST", new { prefix, digits }, TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        response.Content.Headers.ContentType?.MediaType.ShouldBe("application/problem+json");
    }

    [Fact]
    public async Task Admin_sets_the_format_of_a_year_before_its_first_invoice()
    {
        var tenant = Guid.NewGuid();
        using var admin = api.CreateClientFor(tenant, "Admin");

        var first = await admin.PutAsJsonAsync($"{Url}/INV/2031", new { prefix = "X-", digits = 5 }, Ct);
        var second = await admin.PutAsJsonAsync($"{Url}/INV/2031", new { prefix = "F-", digits = 3 }, Ct);

        first.StatusCode.ShouldBe(HttpStatusCode.OK);
        second.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await second.Content.ReadFromJsonAsync<Series>(Ct)).ShouldBe(new Series("INV", 2031, "F-", 3, 0, "F-31-001"));
        (await PostInvoiceAsync(tenant, 2031)).ShouldBe("F-31-001");
        (await admin.GetFromJsonAsync<Series[]>(Url, Ct))!.ShouldContain(new Series("INV", 2031, "F-", 3, 1, "F-31-002"));
    }

    [Fact]
    public async Task The_current_year_is_listed_with_the_format_it_will_take_over_from_the_year_before()
    {
        var tenant = Guid.NewGuid();
        var year = BusinessCalendar.Today(TimeProvider.System).Year;
        using var admin = api.CreateClientFor(tenant, "Admin");
        (await admin.PutAsJsonAsync($"{Url}/INV/{year - 1}", new { prefix = "F-", digits = 3 }, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);

        var listed = (await admin.GetFromJsonAsync<Series[]>(Url, Ct))!.Single(s => s.Code == "INV" && s.Year == year);

        listed.NextNumber.ShouldBe($"F-{year % 100:D2}-001");
        (await PostInvoiceAsync(tenant, year)).ShouldBe(listed.NextNumber);
    }

    [Fact]
    public async Task BR09_the_format_of_a_year_with_invoices_cannot_be_changed()
    {
        var tenant = Guid.NewGuid();
        using var admin = api.CreateClientFor(tenant, "Admin");
        await PostInvoiceAsync(tenant, 2026);

        var used = await admin.PutAsJsonAsync($"{Url}/INV/2026", new { prefix = "F-", digits = 5 }, Ct);
        var next = await admin.PutAsJsonAsync($"{Url}/INV/2027", new { prefix = "F-", digits = 5 }, Ct);

        await ShouldBeInUseAsync(used);
        next.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await PostInvoiceAsync(tenant, 2026)).ShouldBe("INV-26-00002");
        (await PostInvoiceAsync(tenant, 2027)).ShouldBe("F-27-00001");
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public async Task BR09_a_format_change_waits_for_the_years_first_posting(bool formatWasSet, bool postingCommits)
    {
        var tenant = Guid.NewGuid();
        var database = new SalesOrderTestData(api);
        using var admin = api.CreateClientFor(tenant, "Admin");
        if (formatWasSet)
        {
            (await admin.PutAsJsonAsync($"{Url}/INV/2026", new { prefix = "INV-", digits = 5 }, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        }

        // The posting has its number and has not committed yet.
        await using var posting = await database.OpenTransactionAsync(
            """
            INSERT INTO platform.number_series (tenant_id, code, year, prefix, digits, last_no, updated_at)
            VALUES (@tenant, 'INV', 2026, 'INV-', 5, 1, now())
            ON CONFLICT (tenant_id, code, year) DO UPDATE SET last_no = number_series.last_no + 1 RETURNING @id
            """,
            Guid.Empty,
            tenant);
        var change = admin.PutAsJsonAsync($"{Url}/INV/2026", new { prefix = "F-", digits = 5 }, Ct);
        (await database.WaitUntilBlockedByAsync(posting.Connection.ProcessID, change)).ShouldNotBeNull("the change should be waiting for the posting");

        if (postingCommits)
        {
            await posting.CommitAsync(Ct);
            await ShouldBeInUseAsync(await change);
            (await PostInvoiceAsync(tenant, 2026)).ShouldBe("INV-26-00002");
        }
        else
        {
            await posting.RollbackAsync(Ct);
            (await change).StatusCode.ShouldBe(HttpStatusCode.OK);
            (await PostInvoiceAsync(tenant, 2026)).ShouldBe("F-26-00001");
        }
    }

    [Fact]
    public async Task Of_two_admins_who_set_the_format_of_a_new_year_at_the_same_time_both_succeed()
    {
        var tenant = Guid.NewGuid();
        var database = new SalesOrderTestData(api);
        using var admin = api.CreateClientFor(tenant, "Admin");

        // Another Admin has created the year, without numbers, and has not committed yet.
        await using var other = await database.OpenTransactionAsync(
            """
            INSERT INTO platform.number_series (tenant_id, code, year, prefix, digits, last_no, updated_at)
            VALUES (@tenant, 'INV', 2026, 'A-', 5, 0, now()) RETURNING @id
            """,
            Guid.Empty,
            tenant);
        var change = admin.PutAsJsonAsync($"{Url}/INV/2026", new { prefix = "B-", digits = 5 }, Ct);
        (await database.WaitUntilBlockedByAsync(other.Connection.ProcessID, change)).ShouldNotBeNull("the change should be waiting for the other one");
        await other.CommitAsync(Ct);

        (await change).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await PostInvoiceAsync(tenant, 2026)).ShouldBe("B-26-00001");
    }

    [Theory]
    [InlineData("INV", "code")] // a yearly series needs its year
    [InlineData("INV/1999", "year")]
    [InlineData("INV/2100", "year")]
    public async Task A_yearly_series_is_changed_only_for_a_year_of_this_century(string series, string field)
    {
        using var admin = api.CreateClientFor(Guid.NewGuid(), "Admin");

        var response = await admin.PutAsJsonAsync($"{Url}/{series}", new { prefix = "F-", digits = 5 }, Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("errors").TryGetProperty(field, out _).ShouldBeTrue();
    }

    [Theory]
    [InlineData("CUST/2026")] // customers have no yearly series
    [InlineData("NOPE/2026")]
    public async Task A_series_without_years_has_none_to_change(string series)
    {
        using var admin = api.CreateClientFor(Guid.NewGuid(), "Admin");

        (await admin.PutAsJsonAsync($"{Url}/{series}", new { prefix = "F-", digits = 5 }, Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task BR13_a_years_format_and_counter_belong_to_one_tenant()
    {
        var alfa = Guid.NewGuid();
        await PostInvoiceAsync(alfa, 2026);
        using var beta = api.CreateClientFor(Guid.NewGuid(), "Admin");

        (await beta.PutAsJsonAsync($"{Url}/INV/2026", new { prefix = "B-", digits = 5 }, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);

        (await PostInvoiceAsync(alfa, 2026)).ShouldBe("INV-26-00002");
    }

    [Fact]
    public async Task Unknown_series_answers_404()
    {
        using var admin = api.CreateClientFor(Guid.NewGuid(), "Admin");

        var response = await admin.PutAsJsonAsync($"{Url}/NOPE", new { prefix = "N-", digits = 5 }, TestContext.Current.CancellationToken);

        response.StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    /// <summary>Takes a number as posting an invoice of that year will.</summary>
    private async Task<string> PostInvoiceAsync(Guid tenant, int year)
    {
        await using var scope = TenantScope.For(api, tenant);
        var number = string.Empty;
        await scope.Get<CrossModuleTransaction>().RunAsync(async () =>
        {
            number = await scope.Get<IGaplessNumberSeries>().NextAsync(NumberSeriesCodes.Invoice, new DateOnly(year, 6, 1), Ct);
            return true;
        }, Ct);
        return number;
    }

    private static async Task ShouldBeInUseAsync(HttpResponseMessage response)
    {
        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("code").GetString().ShouldBe("platform.number_series_in_use");
    }
}
