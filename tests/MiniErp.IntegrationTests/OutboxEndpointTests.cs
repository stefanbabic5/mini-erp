using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using MiniErp.Platform;
using MiniErp.Platform.Outbox;
using Shouldly;

namespace MiniErp.IntegrationTests;

/// <summary>
/// <c>/api/platform/outbox</c>: finance and Admin see the failed messages of their tenant and restart them
/// (BR-24). How a message fails is in <see cref="OutboxTests"/>.
/// </summary>
public class OutboxEndpointTests(ApiFactory api)
{
    internal const string Url = "/api/platform/outbox";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed record FailedMessage(
        Guid Id, string Type, JsonElement Payload, DateTimeOffset OccurredAt, DateTimeOffset FailedAt, int Attempts, string LastError);

    private sealed record FailedPage(IReadOnlyList<FailedMessage> Messages, Guid? Next);

    [Theory]
    [InlineData("Admin")]
    [InlineData("Finance")]
    public async Task BR24_a_failed_message_is_listed_and_can_be_restarted(string role)
    {
        var tenant = Guid.NewGuid();
        var id = await AddFailedAsync(api, tenant, "Test");
        await AddOpenAsync(tenant);
        using var client = api.CreateClientFor(tenant, role);

        var listed = (await ListAsync(client)).Messages.ShouldHaveSingleItem();
        (listed.Id, listed.Type, listed.Attempts, listed.LastError).ShouldBe((id, "Test", 1, "The service answered 503."));
        listed.Payload.GetProperty("invoiceId").GetInt32().ShouldBe(7);

        var before = DateTimeOffset.UtcNow.AddSeconds(-1);
        (await client.PostAsync($"{Url}/{id}/restart", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        (await ListAsync(client)).Messages.ShouldBeEmpty();
        var message = await FindAsync(tenant, id);
        (message.FailedAt, message.ProcessedAt, message.Attempts).ShouldBe((null, null, 0)); // all its attempts again
        message.NextAttemptAt.ShouldBeInRange(before, DateTimeOffset.UtcNow.AddSeconds(1));
        message.LastError.ShouldBe("The service answered 503."); // still tells why it was restarted
    }

    [Theory]
    [InlineData("Sales")]
    [InlineData("Warehouse")]
    public async Task Other_roles_neither_see_nor_restart_messages(string role)
    {
        var tenant = Guid.NewGuid();
        var id = await AddFailedAsync(api, tenant, "Test");
        using var client = api.CreateClientFor(tenant, role);

        (await client.GetAsync($"{Url}/failed", Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await client.PostAsync($"{Url}/{id}/restart", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task BR24_only_a_failed_message_can_be_restarted()
    {
        var tenant = Guid.NewGuid();
        var id = await AddOpenAsync(tenant);
        using var finance = api.CreateClientFor(tenant, "Finance");

        var response = await finance.PostAsync($"{Url}/{id}/restart", null, Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("code").GetString().ShouldBe("platform.outbox_message_not_failed");
        (await finance.PostAsync($"{Url}/{Guid.NewGuid()}/restart", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task The_list_pages_by_cursor_newest_first()
    {
        var tenant = Guid.NewGuid();
        var ids = new List<Guid>();
        for (var i = 0; i < 3; i++)
        {
            ids.Insert(0, await AddFailedAsync(api, tenant, "Test"));
        }

        using var finance = api.CreateClientFor(tenant, "Finance");

        var first = await ListAsync(finance, "?limit=2");
        var second = await ListAsync(finance, $"?limit=2&after={first.Next}");

        first.Messages.Select(message => message.Id).ShouldBe(ids.Take(2));
        second.Messages.Select(message => message.Id).ShouldBe(ids.Skip(2));
        second.Next.ShouldBeNull();
    }

    [Fact]
    public async Task BR13_another_tenants_message_is_not_listed_and_not_found()
    {
        var owner = Guid.NewGuid();
        var id = await AddFailedAsync(api, owner, "Test");
        using var intruder = api.CreateClientFor(Guid.NewGuid(), "Admin");

        (await ListAsync(intruder)).Messages.ShouldBeEmpty();
        (await intruder.PostAsync($"{Url}/{id}/restart", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);

        (await FindAsync(owner, id)).FailedAt.ShouldNotBeNull();
    }

    /// <summary>A message whose only attempt failed.</summary>
    internal static Task<Guid> AddFailedAsync(ApiFactory api, Guid tenant, string type) =>
        AddAsync(api, tenant, type, message => message.Fail("The service answered 503.", DateTimeOffset.UtcNow));

    private Task<Guid> AddOpenAsync(Guid tenant) => AddAsync(api, tenant, "Test", _ => { });

    private static async Task<Guid> AddAsync(ApiFactory api, Guid tenant, string type, Action<OutboxMessage> change)
    {
        await using var scope = TenantScope.For(api, tenant);
        var db = scope.Get<PlatformDbContext>();
        var message = new OutboxMessage(type, """{"invoiceId":7}""", DateTimeOffset.UtcNow);
        db.OutboxMessages.Add(message);
        db.Entry(message).Property(m => m.Attempts).CurrentValue = 1;
        change(message);
        await db.SaveChangesAsync(Ct);
        return message.Id;
    }

    private async Task<OutboxMessage> FindAsync(Guid tenant, Guid id)
    {
        await using var scope = TenantScope.For(api, tenant);
        return await scope.Get<PlatformDbContext>().OutboxMessages.AsNoTracking().SingleAsync(message => message.Id == id, Ct);
    }

    private static async Task<FailedPage> ListAsync(HttpClient client, string query = "") =>
        (await client.GetFromJsonAsync<FailedPage>($"{Url}/failed{query}", Ct))!;
}
