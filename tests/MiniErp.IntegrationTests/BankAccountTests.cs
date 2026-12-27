using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MiniErp.IntegrationTests.Sales;
using Npgsql;
using Shouldly;
using static MiniErp.IntegrationTests.Sales.SalesOrderTestData;

namespace MiniErp.IntegrationTests;

/// <summary>
/// <c>/api/platform/company/bank-accounts</c>: the accounts the tenant is paid to, one of them the main one (BR-21).
/// How it is printed: <c>InvoicePdfTests</c>. Every test uses a fresh tenant.
/// </summary>
public class BankAccountTests(ApiFactory api)
{
    public const string Url = "/api/platform/company/bank-accounts";

    // Public payment accounts of the Serbian budget, so their control numbers are real.
    public const string First = "840-0000714112843-10";
    private const string Second = "840-0000711111843-52";
    private const string Third = "840-0000742221843-57";

    private readonly SalesOrderTestData _database = new(api);

    private sealed record Account(Guid Id, string BankName, string AccountNo, bool IsMain);

    private sealed record AccountList(Account[] BankAccounts);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Admin_enters_accounts_and_everyone_reads_them_with_the_main_one_first()
    {
        var tenant = Guid.NewGuid();
        using var admin = api.CreateClientFor(tenant, "Admin");
        (await ListAsync(admin)).ShouldBeEmpty();

        var response = await admin.PostAsJsonAsync(Url, new { bankName = " Uprava za trezor ", accountNo = " 840-714112843-10 " }, Ct);
        var second = await CreateAsync(admin, Second, "A bank");

        response.StatusCode.ShouldBe(HttpStatusCode.Created);
        var first = (await response.Content.ReadFromJsonAsync<Account>(Ct))!;
        first.ShouldBe(new Account(first.Id, "Uprava za trezor", First, true));
        response.Headers.Location!.ToString().ShouldBe($"{Url}/{first.Id}");
        second.IsMain.ShouldBeFalse();
        foreach (var role in new[] { "Admin", "Sales", "Warehouse", "Finance" })
        {
            using var client = api.CreateClientFor(tenant, role);
            var read = await client.GetAsync($"{Url}/{first.Id}", Ct);
            read.Headers.ETag.ShouldBe(response.Headers.ETag);
            (await read.Content.ReadFromJsonAsync<Account>(Ct)).ShouldBe(first);
            (await ListAsync(client)).ShouldBe([first, second]);
        }
    }

    [Theory]
    [InlineData("Sales")]
    [InlineData("Warehouse")]
    [InlineData("Finance")]
    public async Task Only_an_admin_can_change_the_accounts(string role)
    {
        var tenant = Guid.NewGuid();
        using var admin = api.CreateClientFor(tenant, "Admin");
        var account = await CreateAsync(admin, First);
        using var client = api.CreateClientFor(tenant, role);

        (await client.PostAsJsonAsync(Url, Body(Second), Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await SendAsync(client, HttpMethod.Put, $"{Url}/{account.Id}", "\"1\"", Body(Second))).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await client.PostAsync($"{Url}/{account.Id}/make-main", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    [Theory]
    [InlineData("840000071411284310")] // the 18 digits without dashes
    [InlineData("840-0000714112843-10")]
    [InlineData("840-714112843-10")]
    public async Task BR21_an_account_number_is_stored_in_one_form(string written)
    {
        using var admin = api.CreateClientFor(Guid.NewGuid(), "Admin");

        (await CreateAsync(admin, written)).AccountNo.ShouldBe(First);
    }

    [Theory]
    [InlineData("840-0000714112843-11")] // wrong control number
    [InlineData("840-0000714112834-10")] // two digits swapped
    [InlineData("84000007141128431")]
    [InlineData("8400000714112843100")]
    [InlineData("840-00000714112843-10")]
    [InlineData("840--10")]
    [InlineData("840-714112843")]
    [InlineData("840 714112843 10")]
    [InlineData("840-71411284a-10")]
    [InlineData("٨٤٠-714112843-10")] // digits of another script
    [InlineData("RS35840000071411284310")] // an IBAN
    [InlineData("000-0000000000097-01")] // 01 and 98 leave the same remainder, only 98 is a control number
    [InlineData("")]
    [InlineData(null)]
    public async Task BR21_an_account_number_with_a_wrong_form_or_control_number_is_refused(string? accountNo)
    {
        using var admin = api.CreateClientFor(Guid.NewGuid(), "Admin");
        var account = await CreateAsync(admin, Second);

        await ShouldBeRefusedOnAsync(await admin.PostAsJsonAsync(Url, Body(accountNo), Ct), "accountNo");
        await ShouldBeRefusedOnAsync(await SendAsync(admin, HttpMethod.Put, $"{Url}/{account.Id}", await ETagAsync(admin, account.Id), Body(accountNo)), "accountNo");

        (await ListAsync(admin)).ShouldBe([account]);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(" ")]
    [InlineData("101 characters")]
    public async Task An_account_needs_the_name_of_its_bank(string? bankName)
    {
        using var admin = api.CreateClientFor(Guid.NewGuid(), "Admin");
        bankName = bankName == "101 characters" ? new string('x', 101) : bankName;

        await ShouldBeRefusedOnAsync(await admin.PostAsJsonAsync(Url, Body(First, bankName), Ct), "bankName");
    }

    [Fact]
    public async Task An_account_is_entered_once_per_tenant()
    {
        using var admin = api.CreateClientFor(Guid.NewGuid(), "Admin");
        await CreateAsync(admin, First);
        var second = await CreateAsync(admin, Second);

        await ShouldBeConflictAsync(await admin.PostAsJsonAsync(Url, Body("840-714112843-10"), Ct), "platform.duplicate_bank_account");
        await ShouldBeConflictAsync(
            await SendAsync(admin, HttpMethod.Put, $"{Url}/{second.Id}", await ETagAsync(admin, second.Id), Body(First)), "platform.duplicate_bank_account");
    }

    [Fact]
    public async Task An_update_changes_the_bank_and_the_number_and_needs_the_current_etag()
    {
        using var admin = api.CreateClientFor(Guid.NewGuid(), "Admin");
        var account = await CreateAsync(admin, First);
        var url = $"{Url}/{account.Id}";
        var stale = await ETagAsync(admin, account.Id);

        (await SendAsync(admin, HttpMethod.Put, url, null, Body(Second))).StatusCode.ShouldBe(HttpStatusCode.PreconditionRequired);
        var updated = await SendAsync(admin, HttpMethod.Put, url, stale, Body(Second, "Another bank"));

        updated.StatusCode.ShouldBe(HttpStatusCode.OK);
        updated.Headers.ETag!.Tag.ShouldBe(await ETagAsync(admin, account.Id));
        (await ListAsync(admin)).ShouldBe([new Account(account.Id, "Another bank", Second, true)]);
        (await SendAsync(admin, HttpMethod.Put, url, stale, Body(Third))).StatusCode.ShouldBe(HttpStatusCode.PreconditionFailed);
        (await admin.DeleteAsync(url, Ct)).StatusCode.ShouldBe(HttpStatusCode.MethodNotAllowed);
    }

    /// <summary>The update has read the account and waits to write it; then the account gets a new version.</summary>
    [Fact]
    public async Task An_update_that_meets_a_concurrent_change_answers_412_and_keeps_the_other_change()
    {
        var tenant = Guid.NewGuid();
        using var admin = api.CreateClientFor(tenant, "Admin");
        var account = await CreateAsync(admin, First);
        var etag = await ETagAsync(admin, account.Id);
        await using var other = await _database.OpenTransactionAsync(
            "UPDATE platform.bank_accounts SET bank_name = 'Changed' WHERE id = @id AND tenant_id = @tenant", account.Id, tenant);

        var update = SendAsync(admin, HttpMethod.Put, $"{Url}/{account.Id}", etag, Body(Second));
        (await _database.WaitUntilBlockedByAsync(other.Connection.ProcessID, update)).ShouldNotBeNull("the update should be waiting for the row");
        await other.CommitAsync(Ct);

        (await update).StatusCode.ShouldBe(HttpStatusCode.PreconditionFailed);
        (await ListAsync(admin)).ShouldBe([account with { BankName = "Changed" }]);
    }

    [Fact]
    public async Task BR21_making_an_account_the_main_one_takes_it_from_the_other()
    {
        using var admin = api.CreateClientFor(Guid.NewGuid(), "Admin");
        var first = await CreateAsync(admin, First);
        var second = await CreateAsync(admin, Second);

        // The second time it is already the main one.
        for (var i = 0; i < 2; i++)
        {
            (await MakeMainAsync(admin, second.Id)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
            (await ListAsync(admin)).ShouldBe([second with { IsMain = true }, first with { IsMain = false }]);
        }

        (await MakeMainAsync(admin, Guid.NewGuid())).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await ListAsync(admin))[0].Id.ShouldBe(second.Id);
    }

    /// <summary>
    /// The change waits for another change of the main account and then finds it is no longer the main one, so it has
    /// to start again from what is there now.
    /// </summary>
    [Fact]
    public async Task BR21_two_changes_of_the_main_account_at_once_leave_one_main_account()
    {
        var tenant = Guid.NewGuid();
        using var admin = api.CreateClientFor(tenant, "Admin");
        var first = await CreateAsync(admin, First);
        var second = await CreateAsync(admin, Second);
        var third = await CreateAsync(admin, Third);
        await using var other = await _database.OpenTransactionAsync(
            "UPDATE platform.bank_accounts SET is_main = false WHERE id = @id AND tenant_id = @tenant", first.Id, tenant);
        await ExecuteAsync(other, "UPDATE platform.bank_accounts SET is_main = true WHERE id = @id AND tenant_id = @tenant", second.Id, tenant);

        var change = MakeMainAsync(admin, third.Id);
        (await _database.WaitUntilBlockedByAsync(other.Connection.ProcessID, change)).ShouldNotBeNull("the change should be waiting for the main account");
        await other.CommitAsync(Ct);

        (await change).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await ListAsync(admin)).Where(account => account.IsMain).ShouldHaveSingleItem().Id.ShouldBe(third.Id);
    }

    [Fact]
    public async Task BR21_first_accounts_entered_at_once_are_all_kept_and_one_is_the_main_one()
    {
        using var admin = api.CreateClientFor(Guid.NewGuid(), "Admin");

        var responses = await Task.WhenAll(new[] { First, Second, Third }.Select(accountNo => admin.PostAsJsonAsync(Url, Body(accountNo), Ct)));

        responses.ShouldAllBe(response => response.StatusCode == HttpStatusCode.Created);
        var accounts = await ListAsync(admin);
        accounts.Length.ShouldBe(3);
        accounts.Count(account => account.IsMain).ShouldBe(1);
    }

    /// <summary>The same as above, but with the order of the steps fixed: both have seen a tenant without accounts.</summary>
    [Fact]
    public async Task BR21_an_account_entered_while_the_first_one_is_being_saved_is_not_the_main_one()
    {
        var tenant = Guid.NewGuid();
        using var admin = api.CreateClientFor(tenant, "Admin");
        var otherId = Guid.CreateVersion7();
        await using var other = await _database.OpenTransactionAsync("""
            INSERT INTO platform.bank_accounts (id, tenant_id, bank_name, account_no, is_main, created_at, updated_at)
            VALUES (@id, @tenant, 'Bank', '840000071411284310', true, now(), now())
            """, otherId, tenant);

        var create = admin.PostAsJsonAsync(Url, Body(Second), Ct);
        (await _database.WaitUntilBlockedByAsync(other.Connection.ProcessID, create)).ShouldNotBeNull("the second account should be waiting for the first");
        await other.CommitAsync(Ct);

        (await create).StatusCode.ShouldBe(HttpStatusCode.Created);
        (await ListAsync(admin)).Select(account => (account.AccountNo, account.IsMain)).ShouldBe([(First, true), (Second, false)]);
    }

    [Fact]
    public async Task BR21_the_database_refuses_a_second_main_account()
    {
        var tenant = Guid.NewGuid();
        using var admin = api.CreateClientFor(tenant, "Admin");
        await CreateAsync(admin, First);
        var second = await CreateAsync(admin, Second);

        var exception = await Should.ThrowAsync<PostgresException>(async () =>
        {
            await using var _ = await _database.OpenTransactionAsync(
                "UPDATE platform.bank_accounts SET is_main = true WHERE id = @id AND tenant_id = @tenant", second.Id, tenant);
        });

        exception.SqlState.ShouldBe(PostgresErrorCodes.UniqueViolation);
    }

    [Fact]
    public async Task BR13_another_tenants_accounts_are_not_found_and_not_changed()
    {
        using var alfa = api.CreateClientFor(Guid.NewGuid(), "Admin");
        using var beta = api.CreateClientFor(Guid.NewGuid(), "Admin");
        var main = await CreateAsync(alfa, First);
        var other = await CreateAsync(alfa, Second);

        (await beta.GetAsync($"{Url}/{main.Id}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await SendAsync(beta, HttpMethod.Put, $"{Url}/{main.Id}", await ETagAsync(alfa, main.Id), Body(Third))).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await MakeMainAsync(beta, other.Id)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        // The same number in another tenant is no duplicate, and it is that tenant's first account.
        var own = await CreateAsync(beta, First);
        own.IsMain.ShouldBeTrue();

        (await ListAsync(beta)).ShouldBe([own]);
        (await ListAsync(alfa)).ShouldBe([main, other]);
    }

    private static object Body(string? accountNo, string? bankName = "Bank") => new { bankName, accountNo };

    private static async Task<Account> CreateAsync(HttpClient admin, string accountNo, string bankName = "Bank")
    {
        var response = await admin.PostAsJsonAsync(Url, Body(accountNo, bankName), Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.Created);
        return (await response.Content.ReadFromJsonAsync<Account>(Ct))!;
    }

    private static Task<HttpResponseMessage> MakeMainAsync(HttpClient client, Guid id) => client.PostAsync($"{Url}/{id}/make-main", null, Ct);

    private static async Task<Account[]> ListAsync(HttpClient client) => (await client.GetFromJsonAsync<AccountList>(Url, Ct))!.BankAccounts;

    private static async Task<string> ETagAsync(HttpClient client, Guid id) => (await client.GetAsync($"{Url}/{id}", Ct)).Headers.ETag!.Tag;

    private static async Task ShouldBeRefusedOnAsync(HttpResponseMessage response, string field)
    {
        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        problem.GetProperty("errors").EnumerateObject().Select(error => error.Name).ShouldBe([field]);
    }
}
