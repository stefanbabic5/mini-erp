using System.Net;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Shouldly;

namespace MiniErp.IntegrationTests.Web;

/// <summary>The access token lives five minutes and is renewed on the server (ADR-0033); and what happens when somebody does not answer.</summary>
public class WebTokenRenewalTests
{
    private const string AnyRead = "/api/sales/orders";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_token_is_used_until_shortly_before_its_end()
    {
        await using var web = await WebHostUnderTest.StartAsync();
        using var browser = await web.LoggedInBrowserAsync();

        web.Clock.Now += TimeSpan.FromMinutes(4);
        await browser.GetAsync(AnyRead, Ct);

        web.Keycloak.Renewals.ShouldBe(0);
        web.Api.Requests.ShouldHaveSingleItem().Headers["Authorization"].ShouldBe("Bearer access-token-1");
    }

    [Fact]
    public async Task Parallel_requests_with_an_expired_token_renew_it_once_and_all_use_the_new_one()
    {
        await using var web = await WebHostUnderTest.StartAsync();
        using var browser = await web.LoggedInBrowserAsync();
        web.Clock.Now += TimeSpan.FromMinutes(5);

        var responses = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => browser.GetAsync(AnyRead, Ct)));

        responses.ShouldAllBe(response => response.StatusCode == HttpStatusCode.Created);
        web.Keycloak.Renewals.ShouldBe(1);
        web.Api.Requests.Select(request => request.Headers["Authorization"]).Distinct().ShouldBe(["Bearer access-token-2"]);

        // The next renewal needs the refresh token that came with the last one, and so does the logout.
        web.Clock.Now += TimeSpan.FromMinutes(5);
        (await browser.GetAsync(AnyRead, Ct)).StatusCode.ShouldBe(HttpStatusCode.Created);
        var logout = new HttpRequestMessage(HttpMethod.Post, "/logout");
        logout.Headers.Add("X-CSRF", "1");
        await browser.SendAsync(logout, Ct);
        web.Keycloak.LoggedOut.ShouldHaveSingleItem().ShouldBe("refresh-token-3");
    }

    [Fact]
    public async Task When_keycloak_refuses_to_renew_the_token_the_session_ends()
    {
        await using var web = await WebHostUnderTest.StartAsync();
        using var browser = await web.LoggedInBrowserAsync();
        web.Clock.Now += TimeSpan.FromMinutes(5);
        web.Keycloak.RefusesRenewals = true;

        var responses = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => browser.GetAsync(AnyRead, Ct)));

        responses.ShouldAllBe(response => response.StatusCode == HttpStatusCode.Unauthorized);
        web.Keycloak.RefusesRenewals = false;
        (await browser.GetAsync(AnyRead, Ct)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        web.Api.Requests.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task When_keycloak_does_not_answer_the_request_fails_and_the_session_goes_on_later(bool down, bool answersWithAPage)
    {
        await using var web = await WebHostUnderTest.StartAsync();
        using var browser = await web.LoggedInBrowserAsync();
        web.Clock.Now += TimeSpan.FromMinutes(5);
        web.Keycloak.Down = down;
        web.Keycloak.AnswersWithAPage = answersWithAPage;

        var response = await browser.GetAsync(AnyRead, Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
        (await WebSessionTests.CodeOfAsync(response)).ShouldBe("web.keycloak_does_not_answer");
        web.Api.Requests.ShouldBeEmpty();
        web.Keycloak.Down = false;
        web.Keycloak.AnswersWithAPage = false;
        (await browser.GetAsync(AnyRead, Ct)).StatusCode.ShouldBe(HttpStatusCode.Created);
    }

    [Fact]
    public async Task When_the_api_does_not_answer_the_browser_gets_502()
    {
        await using var web = await WebHostUnderTest.StartAsync();
        using var browser = await web.LoggedInBrowserAsync();
        await web.Api.DisposeAsync();

        var response = await browser.GetAsync(AnyRead, Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.BadGateway);
        response.Content.Headers.ContentType!.MediaType.ShouldBe("application/problem+json");
    }

    [Theory]
    [InlineData("Api:BaseUrl", "")]
    [InlineData("Api:BaseUrl", "localhost:5100")]
    [InlineData("Authentication:Oidc:Authority", "")]
    [InlineData("Authentication:Oidc:ClientId", "")]
    [InlineData("Authentication:Oidc:ClientSecret", "")]
    public void Without_a_setting_it_needs_the_program_does_not_start(string key, string value)
    {
        using var factory = new WebApplicationFactory<MiniErp.Web.Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development"); // which has all of them
            builder.UseSetting(key, value);
        });

        Should.Throw<InvalidOperationException>(() => factory.CreateClient()).Message.ShouldContain(key);
    }
}
