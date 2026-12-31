using System.Net;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Shouldly;

namespace MiniErp.IntegrationTests.Web;

/// <summary>MiniErp.Web in memory, between a stand-in for Keycloak and one for the API, with a clock that the test moves.</summary>
internal sealed class WebHostUnderTest : IAsyncDisposable
{
    private readonly WebApplicationFactory<MiniErp.Web.Program> _factory;

    private WebHostUnderTest(StandInKeycloak keycloak, StandInApi api, MovingTimeProvider clock)
    {
        Clock = clock;
        Keycloak = keycloak;
        Api = api;
        _factory = new WebApplicationFactory<MiniErp.Web.Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Production"); // so that no setting comes from appsettings.Development.json
            builder.UseSetting("Api:BaseUrl", api.Url);
            builder.UseSetting("Authentication:Oidc:Authority", keycloak.Url);
            builder.UseSetting("Authentication:Oidc:ClientSecret", StandInKeycloak.ClientSecret);
            builder.UseSetting("Authentication:Oidc:RequireHttpsMetadata", "false");
            builder.ConfigureTestServices(services => services.Replace(ServiceDescriptor.Singleton<TimeProvider>(Clock)));
        });
    }

    public StandInKeycloak Keycloak { get; }

    public StandInApi Api { get; }

    public MovingTimeProvider Clock { get; }

    public IServiceProvider Services => _factory.Services;

    public static async Task<WebHostUnderTest> StartAsync()
    {
        var clock = new MovingTimeProvider(DateTimeOffset.UtcNow);
        return new(await StandInKeycloak.StartAsync(clock), await StandInApi.StartAsync(), clock);
    }

    /// <summary>A browser that nobody has used yet: it keeps cookies and does not follow redirects by itself.</summary>
    public HttpClient NewBrowser(string address = "http://localhost") =>
        _factory.CreateDefaultClient(new Uri(address), new BrowserCookies());

    /// <summary>The whole login, as the browser goes through it. Returns the last answer, which sends the browser back into the UI.</summary>
    public async Task<HttpResponseMessage> LogInAsync(HttpClient browser, string login = "/login")
    {
        var toKeycloak = await browser.GetAsync(login, TestContext.Current.CancellationToken);
        toKeycloak.StatusCode.ShouldBe(HttpStatusCode.Redirect);
        var asked = Keycloak.AskedWith(toKeycloak.Headers.Location!);

        var code = Keycloak.LogIn(asked["nonce"], asked["code_challenge"]);
        var back = QueryHelpers.AddQueryString(
            asked["redirect_uri"],
            new Dictionary<string, string?> { ["code"] = code, ["state"] = asked["state"] });
        return await browser.GetAsync(back, TestContext.Current.CancellationToken);
    }

    public async Task<HttpClient> LoggedInBrowserAsync()
    {
        var browser = NewBrowser();
        (await LogInAsync(browser)).StatusCode.ShouldBe(HttpStatusCode.Redirect);
        return browser;
    }

    public async ValueTask DisposeAsync()
    {
        await _factory.DisposeAsync();
        await Api.DisposeAsync();
        await Keycloak.DisposeAsync();
    }
}
