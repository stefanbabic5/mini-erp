using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;

namespace MiniErp.Web;

/// <summary>The login at Keycloak and the cookie of the session (ADR-0033).</summary>
internal static class LoginRegistration
{
    public const string CookieName = "mini-erp-session";

    /// <summary>The only claim in the cookie: the key of the session. Who the user is, the API reads from the token.</summary>
    private const string SessionKeyClaim = "session";

    /// <summary>Where the browser goes when a login fails. The UI says so there and does not begin a new login by itself.</summary>
    private const string FailedLoginAddress = "/?loginFailed=true";

    public static void AddLogin(this IServiceCollection services, WebSettings settings)
    {
        services.AddSingleton<Sessions>();
        services.AddSingleton<KeycloakClient>();
        services.AddSingleton<AccessTokens>();
        services.AddDataProtection().UseEphemeralDataProtectionProvider(); // the cookies are worthless after a restart anyway
        services.AddAuthorization();
        services
            // The cookie also answers a request without a session, with 401. Only /login sends the browser to Keycloak.
            .AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
            .AddCookie(UseSessions)
            .AddOpenIdConnect(options => UseKeycloak(options, settings));
    }

    public static void MapLogin(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGet("/login", LogInAsync);
        endpoints.MapPost("/logout", LogOutAsync);
    }

    /// <summary>The session of this request, or null when nobody is logged in.</summary>
    public static Session? FindSession(this HttpContext context) => context.Features.Get<Session>();

    private static async Task LogInAsync(HttpContext context, string? returnUrl, ILogger<Program> logger)
    {
        try
        {
            // An address from outside would let a link to our login end on somebody else's page.
            await context.ChallengeAsync(
                OpenIdConnectDefaults.AuthenticationScheme,
                new AuthenticationProperties { RedirectUri = RedirectHttpResult.IsLocalUrl(returnUrl) ? returnUrl : "/" });
        }
        catch (Exception exception) when (KeycloakClient.IsNoAnswer(exception) || exception is OpenIdConnectProtocolException)
        {
            // The last one: Keycloak refused, for example because its realm does not have this program.
            logger.LogError(exception, "A login could not begin.");
            context.Response.Redirect(FailedLoginAddress);
        }
    }

    private static async Task<NoContent> LogOutAsync(HttpContext context, Sessions sessions, KeycloakClient keycloak)
    {
        await context.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
        if (context.FindSession() is { } session)
        {
            sessions.End(session);
            await keycloak.EndSessionAsync(session);
        }

        return TypedResults.NoContent();
    }

    private static void UseSessions(CookieAuthenticationOptions options)
    {
        options.Cookie.Name = CookieName;
        options.Cookie.HttpOnly = true;
        options.Cookie.SameSite = SameSiteMode.Lax;
        options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
        options.ExpireTimeSpan = Sessions.LongestLength; // the pause is measured in Sessions
        options.SlidingExpiration = false;

        options.Events.OnRedirectToLogin = context =>
        {
            // A script cannot follow a redirect to a login page.
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return Task.CompletedTask;
        };
        options.Events.OnValidatePrincipal = context =>
        {
            var key = context.Principal?.FindFirstValue(SessionKeyClaim);
            var session = key is null ? null : context.HttpContext.RequestServices.GetRequiredService<Sessions>().FindForRequest(key);
            if (session is null)
            {
                context.RejectPrincipal();
            }

            context.HttpContext.Features.Set(session);
            return Task.CompletedTask;
        };
    }

    private static void UseKeycloak(OpenIdConnectOptions options, WebSettings settings)
    {
        options.Authority = settings.Authority;
        options.ClientId = settings.ClientId;
        options.ClientSecret = settings.ClientSecret;
        options.RequireHttpsMetadata = settings.RequireHttpsMetadata;

        options.ResponseType = OpenIdConnectResponseType.Code; // PKCE is on by default
        options.Scope.Clear();
        options.Scope.Add("openid");

        // Keycloak asks for the password at every login, also when it still remembers a user: the next person at the computer
        // may be somebody else (ADR-0035). This goes to Keycloak from here and not in the address, where it could be removed.
        options.Prompt = OpenIdConnectPrompt.Login;
        options.PushedAuthorizationBehavior = PushedAuthorizationBehavior.Require;

        // The answer comes back in the address. The default is a form that the browser posts here from the site of
        // Keycloak: a change from another site, which this program refuses.
        options.ResponseMode = OpenIdConnectResponseMode.Query;
        options.CorrelationCookie.SameSite = SameSiteMode.Lax;
        options.CorrelationCookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
        options.NonceCookie.SameSite = SameSiteMode.Lax;
        options.NonceCookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;

        // The handler would otherwise end a session on a plain GET, which any site can cause.
        options.RemoteSignOutPath = PathString.Empty;
        options.SignedOutCallbackPath = PathString.Empty;

        options.Events.OnTokenValidated = async context =>
        {
            var sessions = context.HttpContext.RequestServices.GetRequiredService<Sessions>();
            await context.HttpContext.AuthenticateAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            if (context.HttpContext.FindSession() is { } old)
            {
                sessions.End(old); // a new login gets a new key, so nobody can use one from before it
            }

            var keycloak = context.HttpContext.RequestServices.GetRequiredService<KeycloakClient>();
            var session = sessions.Start(keycloak.TokensFrom(context.TokenEndpointResponse!));

            // The tokens stay here: the cookie gets the key and nothing else.
            context.Principal = new ClaimsPrincipal(new ClaimsIdentity([new Claim(SessionKeyClaim, session.Key)], context.Scheme.Name));
        };
        options.Events.OnRemoteFailure = context =>
        {
            // For example the user cancelled, or came back to a login page that was open for too long.
            context.HttpContext.RequestServices.GetRequiredService<ILogger<Program>>()
                .LogWarning(context.Failure, "A login failed.");
            context.Response.Redirect(FailedLoginAddress);
            context.HandleResponse();
            return Task.CompletedTask;
        };
    }
}
