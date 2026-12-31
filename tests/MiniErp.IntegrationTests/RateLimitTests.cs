using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Options;
using MiniErp.Platform.Security;
using Shouldly;

namespace MiniErp.IntegrationTests;

/// <summary>A user who sends too many requests is told to wait, and nobody else is (ADR-0029).</summary>
public class RateLimitTests(ApiFactory api)
{
    private const string Me = "/api/platform/me";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_user_over_the_limit_gets_429_that_says_when_to_try_again()
    {
        await using var host = HostWithLimit(burst: 3);
        using var client = ClientWith(host, TestTokens.For(Guid.NewGuid(), "Sales"));
        for (var i = 0; i < 3; i++)
        {
            (await client.GetAsync(Me, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        }

        var refused = await SendUntilRefusedAsync(client);

        refused.StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);
        refused.Headers.RetryAfter!.Delta!.Value.ShouldBeGreaterThan(TimeSpan.Zero);
        refused.Content.Headers.ContentType!.MediaType.ShouldBe("application/problem+json");
        (await refused.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("code").GetString().ShouldBe("platform.too_many_requests");
    }

    [Fact]
    public async Task Colleagues_have_a_limit_of_their_own()
    {
        await using var host = HostWithLimit(burst: 1);
        var tenant = Guid.NewGuid();
        using var busy = ClientWith(host, TestTokens.For(tenant, "Sales"));
        using var colleague = ClientWith(host, TestTokens.For(tenant, "Sales"));
        await SendUntilRefusedAsync(busy);

        (await colleague.GetAsync(Me, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    /// <summary>Otherwise a new token would be a way around the limit.</summary>
    [Fact]
    public async Task The_limit_belongs_to_the_user_and_not_to_the_token()
    {
        await using var host = HostWithLimit(burst: 20);
        var (tenant, user) = (Guid.NewGuid(), Guid.NewGuid().ToString());
        using var first = ClientWith(host, TestTokens.ForUser(user, tenant, "Sales"));
        using var second = ClientWith(host, TestTokens.ForUser(user, tenant, "Admin"));
        await SendUntilRefusedAsync(first);

        await SendUntilRefusedAsync(second, atMost: 5); // with a limit of its own it could send 20
    }

    [Fact]
    public async Task Requests_that_are_refused_for_a_missing_permission_count_too()
    {
        await using var host = HostWithLimit(burst: 1);
        using var client = ClientWith(host, TestTokens.For(Guid.NewGuid(), "Sales"));

        (await client.GetAsync("/api/platform/outbox/failed", Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        await SendUntilRefusedAsync(client, "/api/platform/outbox/failed");
    }

    [Fact]
    public async Task Requests_without_a_valid_token_share_the_limit_of_their_address()
    {
        await using var host = HostWithLimit(burst: 1);
        using var client = host.CreateClient();
        using var user = ClientWith(host, TestTokens.For(Guid.NewGuid(), "Sales"));

        (await client.GetAsync(Me, Ct)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        await SendUntilRefusedAsync(client);
        (await user.GetAsync(Me, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    /// <summary>A probe that is refused would make an orchestrator restart a healthy API.</summary>
    [Theory]
    [InlineData("/health/live")]
    [InlineData("/health/ready")]
    public async Task Health_probes_have_no_limit(string probe)
    {
        await using var host = HostWithLimit(burst: 1);
        using var client = host.CreateClient();

        for (var i = 0; i < 5; i++)
        {
            (await client.GetAsync(probe, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        }
    }

    [Fact]
    public async Task The_limit_fills_up_again()
    {
        await using var host = HostWithLimit(burst: 1, perSecond: 5);
        using var client = ClientWith(host, TestTokens.For(Guid.NewGuid(), "Sales"));
        var status = (await SendUntilRefusedAsync(client)).StatusCode;

        for (var i = 0; i < 50 && status == HttpStatusCode.TooManyRequests; i++)
        {
            await Task.Delay(100, Ct);
            status = (await client.GetAsync(Me, Ct)).StatusCode;
        }

        status.ShouldBe(HttpStatusCode.OK);
    }

    [Theory]
    [InlineData("RateLimiting:Burst", "0")]
    [InlineData("RateLimiting:RequestsPerSecond", "0")]
    public void The_api_does_not_start_with_a_limit_that_refuses_everything(string setting, string value)
    {
        Should.Throw<OptionsValidationException>(() => StartupValidation.Validate((services, configuration) => services.AddRateLimits(configuration), setting, value))
            .Message.ShouldContain("RateLimiting");
    }

    /// <summary>
    /// The bucket fills up by the real clock, so on a slow computer the first request over the limit may still be
    /// served. The number of attempts is what shows that there is a limit.
    /// </summary>
    private static async Task<HttpResponseMessage> SendUntilRefusedAsync(HttpClient client, string path = Me, int atMost = 50)
    {
        for (var i = 0; i < atMost; i++)
        {
            var response = await client.GetAsync(path, Ct);
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                return response;
            }
        }

        throw new ShouldAssertException($"None of {atMost} requests was refused.");
    }

    private WebApplicationFactory<Program> HostWithLimit(int burst, int perSecond = 1) => api.WithWebHostBuilder(builder => builder
        .UseSetting("RateLimiting:Burst", $"{burst}")
        .UseSetting("RateLimiting:RequestsPerSecond", $"{perSecond}"));

    private static HttpClient ClientWith(WebApplicationFactory<Program> host, string token)
    {
        var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", token);
        return client;
    }
}
