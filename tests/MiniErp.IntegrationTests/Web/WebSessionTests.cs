using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Shouldly;

namespace MiniErp.IntegrationTests.Web;

/// <summary>How a session ends, and how a change from another site is refused (ADR-0033).</summary>
public class WebSessionTests
{
    private const string AnyRead = "/api/sales/orders";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("POST", "/api/sales/orders/1/release", null)]
    [InlineData("POST", "/api/sales/orders/1/release", "0")]
    [InlineData("PUT", "/api/sales/orders/1", null)]
    [InlineData("DELETE", "/api/sales/orders/1/lines/2", null)]
    [InlineData("PATCH", "/api/anything", null)]
    [InlineData("POST", "/logout", null)]
    public async Task A_change_without_the_header_is_refused_and_changes_nothing(string method, string address, string? header)
    {
        await using var web = await WebHostUnderTest.StartAsync();
        using var browser = await web.LoggedInBrowserAsync();

        var request = new HttpRequestMessage(new HttpMethod(method), address);
        if (header is not null)
        {
            request.Headers.Add("X-CSRF", header);
        }

        var response = await browser.SendAsync(request, Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await CodeOfAsync(response)).ShouldBe("web.csrf_header_missing");
        web.Api.Requests.ShouldBeEmpty();
        web.Keycloak.LoggedOut.ShouldBeEmpty();
        (await browser.GetAsync(AnyRead, Ct)).StatusCode.ShouldBe(HttpStatusCode.Created); // still logged in
    }

    [Fact]
    public async Task A_page_of_another_site_gets_no_permission_to_send_the_header()
    {
        await using var web = await WebHostUnderTest.StartAsync();
        using var browser = await web.LoggedInBrowserAsync();

        // What a browser asks before it lets a page of another site send a header of its own (CORS).
        var question = new HttpRequestMessage(HttpMethod.Options, "/api/sales/orders/1/release");
        question.Headers.Add("Origin", "https://evil.example");
        question.Headers.Add("Access-Control-Request-Method", "POST");
        question.Headers.Add("Access-Control-Request-Headers", "x-csrf");
        var response = await browser.SendAsync(question, Ct);

        response.IsSuccessStatusCode.ShouldBeFalse();
        response.Headers.ShouldNotContain(header => header.Key.StartsWith("Access-Control-", StringComparison.OrdinalIgnoreCase));
        web.Api.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_session_ends_after_30_minutes_without_a_request()
    {
        await using var web = await WebHostUnderTest.StartAsync();
        using var browser = await web.LoggedInBrowserAsync();

        web.Clock.Now += TimeSpan.FromMinutes(29);
        (await browser.GetAsync(AnyRead, Ct)).StatusCode.ShouldBe(HttpStatusCode.Created);
        web.Clock.Now += TimeSpan.FromMinutes(29); // 58 after the login, but 29 after the last request
        (await browser.GetAsync(AnyRead, Ct)).StatusCode.ShouldBe(HttpStatusCode.Created);
        web.Clock.Now += TimeSpan.FromMinutes(30);

        (await browser.GetAsync(AnyRead, Ct)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task A_session_lives_through_a_pause_of_29_minutes_also_when_the_last_request_renewed_no_token()
    {
        await using var web = await WebHostUnderTest.StartAsync();
        using var browser = await web.LoggedInBrowserAsync();

        // Keycloak knows nothing of this request, so for Keycloak the pause began with the login.
        web.Clock.Now += TimeSpan.FromMinutes(4);
        (await browser.GetAsync(AnyRead, Ct)).StatusCode.ShouldBe(HttpStatusCode.Created);
        web.Keycloak.Renewals.ShouldBe(0);
        web.Clock.Now += TimeSpan.FromMinutes(29);

        (await browser.GetAsync(AnyRead, Ct)).StatusCode.ShouldBe(HttpStatusCode.Created);
    }

    [Fact]
    public async Task A_session_ends_10_hours_after_the_login_also_when_it_is_used_all_the_time()
    {
        await using var web = await WebHostUnderTest.StartAsync();
        using var browser = await web.LoggedInBrowserAsync();
        var login = web.Clock.Now;

        await WorkForAsync(web, browser, TimeSpan.FromHours(9.9));

        web.Clock.Now = login + TimeSpan.FromHours(10);
        (await browser.GetAsync(AnyRead, Ct)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task A_second_login_after_9_hours_gives_10_more_although_keycloak_goes_on_with_its_old_session()
    {
        await using var web = await WebHostUnderTest.StartAsync();
        using var browser = await web.LoggedInBrowserAsync();
        await WorkForAsync(web, browser, TimeSpan.FromHours(9));

        await web.LogInAsync(browser); // for example after a restart of this program

        await WorkForAsync(web, browser, TimeSpan.FromHours(9.9));
    }

    [Fact]
    public async Task The_logout_ends_the_session_here_and_at_keycloak_and_a_copy_of_the_cookie_is_worthless()
    {
        await using var web = await WebHostUnderTest.StartAsync();
        using var browser = web.NewBrowser();
        var copy = CookieOf(await web.LogInAsync(browser));

        var response = await LogOutAsync(browser);

        response.StatusCode.ShouldBe(HttpStatusCode.NoContent);
        response.Headers.GetValues("Set-Cookie").ShouldHaveSingleItem().ShouldStartWith("mini-erp-session=; expires=Thu, 01 Jan 1970");
        web.Keycloak.LoggedOut.ShouldHaveSingleItem().ShouldBe("refresh-token-1");
        (await browser.GetAsync(AnyRead, Ct)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);

        var stolen = new HttpRequestMessage(HttpMethod.Get, AnyRead);
        stolen.Headers.Add("Cookie", copy);
        using var thief = web.NewBrowser();
        (await thief.SendAsync(stolen, Ct)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        web.Api.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task The_logout_is_complete_also_when_keycloak_does_not_answer()
    {
        await using var web = await WebHostUnderTest.StartAsync();
        using var browser = await web.LoggedInBrowserAsync();
        web.Keycloak.Down = true;

        // The session here is over, and the next login asks for the password whatever Keycloak remembers (ADR-0035).
        (await LogOutAsync(browser)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await browser.GetAsync(AnyRead, Ct)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task A_logout_without_a_session_has_nothing_to_do()
    {
        await using var web = await WebHostUnderTest.StartAsync();
        using var browser = web.NewBrowser();

        (await LogOutAsync(browser)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task A_new_login_in_the_same_browser_starts_a_new_session_and_ends_the_old_one()
    {
        await using var web = await WebHostUnderTest.StartAsync();
        using var browser = web.NewBrowser();
        var old = CookieOf(await web.LogInAsync(browser));

        await web.LogInAsync(browser);

        (await browser.GetAsync(AnyRead, Ct)).StatusCode.ShouldBe(HttpStatusCode.Created);
        web.Api.Requests.ShouldHaveSingleItem().Headers["Authorization"].ShouldBe("Bearer access-token-2");
        var request = new HttpRequestMessage(HttpMethod.Get, AnyRead);
        request.Headers.Add("Cookie", old);
        using var other = web.NewBrowser();
        (await other.SendAsync(request, Ct)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task The_browser_never_gets_a_token()
    {
        await using var web = await WebHostUnderTest.StartAsync();
        using var browser = web.NewBrowser();

        var answers = new List<HttpResponseMessage> { await web.LogInAsync(browser), await browser.GetAsync(AnyRead, Ct) };
        web.Clock.Now += TimeSpan.FromMinutes(6); // the access token has expired and is renewed
        answers.Add(await browser.GetAsync(AnyRead, Ct));
        answers.Add(await LogOutAsync(browser));

        web.Keycloak.GivenOut.Count.ShouldBeGreaterThan(2);
        foreach (var answer in answers)
        {
            var everything = $"{answer.Headers}{answer.Content.Headers}{await answer.Content.ReadAsStringAsync(Ct)}";
            web.Keycloak.GivenOut.ShouldAllBe(token => !everything.Contains(token));
        }
    }

    [Fact]
    public async Task The_cookie_holds_only_the_key_of_the_session()
    {
        await using var web = await WebHostUnderTest.StartAsync();
        using var browser = web.NewBrowser();
        var cookie = CookieOf(await web.LogInAsync(browser)).Split('=', 2)[1];

        // The cookie is encrypted, so a token inside it would not be seen from outside.
        var format = web.Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>()
            .Get(CookieAuthenticationDefaults.AuthenticationScheme).TicketDataFormat;
        var content = format.Unprotect(cookie)!;

        content.Principal.Claims.ShouldHaveSingleItem().Type.ShouldBe("session");
        content.Properties.GetTokens().ShouldBeEmpty();
    }

    internal static async Task<string?> CodeOfAsync(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).TryGetProperty("code", out var code) ? code.GetString() : null;

    private static async Task WorkForAsync(WebHostUnderTest web, HttpClient browser, TimeSpan time)
    {
        var start = web.Clock.Now;
        while (web.Clock.Now + TimeSpan.FromMinutes(20) < start + time)
        {
            web.Clock.Now += TimeSpan.FromMinutes(20);
            (await browser.GetAsync(AnyRead, Ct)).StatusCode.ShouldBe(HttpStatusCode.Created, $"after {web.Clock.Now - start}");
        }
    }

    private static async Task<HttpResponseMessage> LogOutAsync(HttpClient browser)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/logout");
        request.Headers.Add("X-CSRF", "1");
        return await browser.SendAsync(request, Ct);
    }

    private static string CookieOf(HttpResponseMessage login) =>
        login.Headers.GetValues("Set-Cookie").Single(value => value.StartsWith("mini-erp-session=", StringComparison.Ordinal)).Split(';')[0];
}
