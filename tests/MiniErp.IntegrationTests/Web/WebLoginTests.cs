using System.Net;
using System.Text;
using Microsoft.AspNetCore.WebUtilities;
using Shouldly;

namespace MiniErp.IntegrationTests.Web;

/// <summary>The login on the server and the forwarding of requests to the API (ADR-0033).</summary>
public class WebLoginTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_login_asks_for_a_code_with_pkce_and_the_answer_in_the_address()
    {
        await using var web = await WebHostUnderTest.StartAsync();
        using var browser = web.NewBrowser();

        var response = await browser.GetAsync("/login", Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.Redirect);
        response.Headers.Location!.ToString().ShouldStartWith($"{web.Keycloak.Url}/auth?");
        var asked = web.Keycloak.AskedWith(response.Headers.Location);
        asked["client_id"].ShouldBe(StandInKeycloak.ClientId);
        asked["response_type"].ShouldBe("code");
        asked["code_challenge_method"].ShouldBe("S256");
        // Not form_post, the default: that would be a change from another site, without the header against CSRF.
        asked.TryGetValue("response_mode", out var mode).ShouldBeFalse($"the answer comes in the address by default, but {mode} was asked for");
    }

    [Fact]
    public async Task Every_login_asks_for_the_password_and_the_browser_cannot_change_that()
    {
        await using var web = await WebHostUnderTest.StartAsync();
        using var browser = web.NewBrowser();

        var address = (await browser.GetAsync("/login", Ct)).Headers.Location!;

        // Also when Keycloak still remembers the user: the next person at the computer may be somebody else (ADR-0035).
        web.Keycloak.AskedWith(address)["prompt"].ShouldBe("login");
        QueryHelpers.ParseQuery(address.Query).Keys.ShouldNotContain("prompt");
    }

    [Fact]
    public async Task A_login_that_the_browser_could_change_does_not_begin()
    {
        await using var web = await WebHostUnderTest.StartAsync();
        using var browser = web.NewBrowser();
        web.Keycloak.TakesPushedRequests = false;

        (await browser.GetAsync("/login", Ct)).Headers.Location!.ToString().ShouldBe("/?loginFailed=true");
    }

    [Fact]
    public async Task After_the_login_a_request_reaches_the_api_with_the_token_of_the_user_and_without_the_cookie()
    {
        await using var web = await WebHostUnderTest.StartAsync();
        using var browser = await web.LoggedInBrowserAsync();

        var request = new HttpRequestMessage(HttpMethod.Put, "/api/sales/orders/1?dry=1")
        {
            Content = new StringContent("""{"orderDate":"2026-12-31"}""", Encoding.UTF8, "application/json"),
        };
        request.Headers.Add("X-CSRF", "1");
        request.Headers.Add("If-Match", "\"6\"");
        request.Headers.Add("Idempotency-Key", "key-1");
        request.Headers.Add("Authorization", "Bearer from-the-browser");
        var response = await browser.SendAsync(request, Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.Created);
        response.Headers.ETag!.Tag.ShouldBe("\"7\"");
        response.Headers.CacheControl!.NoStore.ShouldBeTrue(); // nobody finds it in the browser after the logout
        (await response.Content.ReadAsStringAsync(Ct)).ShouldContain("the API");
        var received = web.Api.Requests.ShouldHaveSingleItem();
        received.Method.ShouldBe("PUT");
        received.Address.ShouldBe("/api/sales/orders/1?dry=1");
        received.Body.ShouldBe("""{"orderDate":"2026-12-31"}""");
        received.Headers["Authorization"].ShouldBe("Bearer access-token-1");
        received.Headers["If-Match"].ShouldBe("\"6\"");
        received.Headers["Idempotency-Key"].ShouldBe("key-1");
        received.Headers.ShouldNotContainKey("Cookie");
    }

    [Theory]
    [InlineData("http://localhost", false)]
    [InlineData("https://localhost", true)]
    public async Task The_cookie_cannot_be_read_by_a_script_or_sent_with_a_change_from_another_site(string address, bool secure)
    {
        await using var web = await WebHostUnderTest.StartAsync();
        using var browser = web.NewBrowser(address);

        // Two cookies that hold the login together until the browser comes back.
        var ofTheLogin = (await browser.GetAsync("/login", Ct)).Headers.GetValues("Set-Cookie").ToList();
        ofTheLogin.Count.ShouldBe(2);
        ofTheLogin.ShouldAllBe(value => value.Contains("; secure", StringComparison.OrdinalIgnoreCase) == secure);

        var response = await web.LogInAsync(browser);

        var cookie = response.Headers.GetValues("Set-Cookie").Single(value => value.StartsWith("mini-erp-session=", StringComparison.Ordinal)).ToLowerInvariant();
        cookie.ShouldContain("; httponly");
        cookie.ShouldContain("; samesite=lax");
        cookie.Contains("; secure", StringComparison.Ordinal).ShouldBe(secure);
        cookie.ShouldNotContain("expires="); // the browser forgets it when it is closed
    }

    [Theory]
    [InlineData("/login", "/")]
    [InlineData("/login?returnUrl=/orders/5%3Ftab%3Dlines", "/orders/5?tab=lines")]
    [InlineData("/login?returnUrl=https://evil.example/", "/")]
    [InlineData("/login?returnUrl=//evil.example/", "/")]
    [InlineData("/login?returnUrl=/%5Cevil.example/", "/")]
    public async Task After_the_login_the_browser_goes_only_to_an_address_inside_the_ui(string login, string expected)
    {
        await using var web = await WebHostUnderTest.StartAsync();
        using var browser = web.NewBrowser();

        var response = await web.LogInAsync(browser, login);

        response.StatusCode.ShouldBe(HttpStatusCode.Redirect);
        response.Headers.Location!.ToString().ShouldBe(expected);
    }

    [Theory]
    [InlineData("GET")]
    [InlineData("POST")]
    public async Task Without_a_session_a_request_gets_401_and_never_reaches_the_api(string method)
    {
        await using var web = await WebHostUnderTest.StartAsync();
        using var browser = web.NewBrowser();

        var request = new HttpRequestMessage(new HttpMethod(method), "/api/sales/orders");
        request.Headers.Add("X-CSRF", "1");
        request.Headers.Add("Authorization", "Bearer from-the-browser");
        var response = await browser.SendAsync(request, Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        response.Content.Headers.ContentType!.MediaType.ShouldBe("application/problem+json");
        web.Api.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_login_that_failed_brings_the_browser_back_into_the_ui()
    {
        await using var web = await WebHostUnderTest.StartAsync();
        using var browser = web.NewBrowser();

        var response = await browser.GetAsync("/signin-oidc?error=access_denied&state=unknown", Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.Redirect);
        response.Headers.Location!.ToString().ShouldBe("/?loginFailed=true");
    }

    [Fact]
    public async Task A_login_while_keycloak_does_not_answer_brings_the_browser_back_into_the_ui()
    {
        await using var web = await WebHostUnderTest.StartAsync();
        using var browser = web.NewBrowser();
        web.Keycloak.Down = true;

        var response = await browser.GetAsync("/login", Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.Redirect);
        response.Headers.Location!.ToString().ShouldBe("/?loginFailed=true");
    }

    [Fact]
    public async Task Scripts_may_come_only_from_the_address_of_the_ui()
    {
        await using var web = await WebHostUnderTest.StartAsync();
        using var browser = web.NewBrowser();

        // An address of a screen: the page is the same for all of them.
        var response = await browser.GetAsync("/orders/5", Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        response.Content.Headers.ContentType!.MediaType.ShouldBe("text/html");
        var policy = response.Headers.GetValues("Content-Security-Policy").Single();
        policy.ShouldContain("default-src 'self'");
        policy.ShouldContain("frame-ancestors 'none'");
        policy.ShouldNotContain("unsafe");
    }
}
