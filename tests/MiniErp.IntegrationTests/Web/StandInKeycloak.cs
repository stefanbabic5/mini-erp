using System.Collections.Concurrent;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace MiniErp.IntegrationTests.Web;

/// <summary>
/// Stands in for Keycloak in the tests of MiniErp.Web: a small server that gives out codes and tokens and can be told to
/// refuse or fail. It checks what Keycloak checks: the secret of the client, and that the code goes to whoever asked for it (PKCE).
/// </summary>
internal sealed class StandInKeycloak : IAsyncDisposable
{
    public const string ClientId = "mini-erp-web";
    public const string ClientSecret = "secret-of-the-test";

    private readonly RsaSecurityKey _key = new(RSA.Create(2048)) { KeyId = "test" };
    private readonly ConcurrentDictionary<string, (string Nonce, string Challenge)> _codes = new();
    private readonly ConcurrentDictionary<string, Dictionary<string, string>> _asked = new();
    private readonly ConcurrentDictionary<string, DateTimeOffset> _refreshTokenExpiresAt = new();
    private readonly TimeProvider _clock;
    private readonly TimeSpan _longestPause;
    private readonly TimeSpan _longestLength;
    private DateTimeOffset _sessionStartedAt;
    private DateTimeOffset _sessionEndsAt;
    private readonly WebApplication _app;
    private int _tokens;
    private int _renewals;

    private StandInKeycloak(TimeProvider clock)
    {
        _clock = clock;
        using var realm = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "keycloak", "realm-mini-erp.json")));
        _longestPause = Limit("ssoSessionIdleTimeout", 1800);
        _longestLength = Limit("ssoSessionMaxLifespan", 36000);

        TimeSpan Limit(string name, int defaultOfKeycloak) =>
            TimeSpan.FromSeconds(realm.RootElement.TryGetProperty(name, out var seconds) ? seconds.GetInt32() : defaultOfKeycloak);

        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        _app = builder.Build();

        _app.MapGet("/.well-known/openid-configuration", () => Down ? Results.StatusCode(StatusCodes.Status503ServiceUnavailable) : Results.Json(new Dictionary<string, object>
        {
            ["issuer"] = Url,
            ["authorization_endpoint"] = $"{Url}/auth",
            [TakesPushedRequests ? "pushed_authorization_request_endpoint" : "not_supported"] = $"{Url}/par",
            ["token_endpoint"] = $"{Url}/token",
            ["jwks_uri"] = $"{Url}/certs",
            // The address for browsers, as Keycloak gives it. Between containers this program cannot reach it (ADR-0034).
            ["end_session_endpoint"] = "http://only-for-browsers.invalid/protocol/openid-connect/logout",
        }));
        _app.MapGet("/certs", () =>
        {
            var key = JsonWebKeyConverter.ConvertFromRSASecurityKey(_key);
            return new { keys = new[] { new { kty = key.Kty, use = "sig", alg = "RS256", kid = key.Kid, n = key.N, e = key.E } } };
        });
        _app.MapPost("/par", async (HttpRequest request) =>
        {
            var form = await request.ReadFormAsync();
            if (Down || form["client_secret"] != ClientSecret)
            {
                return Results.StatusCode(StatusCodes.Status500InternalServerError);
            }

            var name = $"urn:request:{Guid.NewGuid():N}";
            _asked[name] = form.ToDictionary(field => field.Key, field => field.Value.ToString());
            return Results.Json(new { request_uri = name, expires_in = 60 }, statusCode: StatusCodes.Status201Created);
        });
        _app.MapPost("/token", GiveTokensAsync);
        _app.MapPost("/protocol/openid-connect/logout", async (HttpRequest request) =>
        {
            var form = await request.ReadFormAsync();
            if (Down || form["client_secret"] != ClientSecret)
            {
                return Results.StatusCode(StatusCodes.Status500InternalServerError);
            }

            var token = form["refresh_token"].ToString();
            if (!LoggedOut.Contains(token))
            {
                LoggedOut.Add(token);
            }

            return Results.NoContent(); // also for a session that has ended before, as Keycloak does
        });
    }

    public string Url => _app.Urls.First();

    /// <summary>Every token that was ever given out, to look for them in what the browser gets.</summary>
    public ConcurrentBag<string> GivenOut { get; } = [];

    /// <summary>The refresh tokens of the sessions that a logout ended.</summary>
    public ConcurrentBag<string> LoggedOut { get; } = [];

    /// <summary>How many times an access token was renewed.</summary>
    public int Renewals => _renewals;

    /// <summary>Nobody gets a new token any more, as after the end of the session at Keycloak.</summary>
    public bool RefusesRenewals { get; set; }

    /// <summary>Something in between answers with a page of its own.</summary>
    public bool AnswersWithAPage { get; set; }

    /// <summary>False: a login can only be asked for in the address, where the browser can change it.</summary>
    public bool TakesPushedRequests { get; set; } = true;

    /// <summary>It answers every request with an error.</summary>
    public bool Down { get; set; }

    public static async Task<StandInKeycloak> StartAsync(TimeProvider clock)
    {
        var keycloak = new StandInKeycloak(clock);
        await keycloak._app.StartAsync();
        return keycloak;
    }

    /// <summary>
    /// What a login asks for. The program told it to Keycloak itself (a pushed authorization request); the browser has only
    /// the name of that request in the address.
    /// </summary>
    public Dictionary<string, string> AskedWith(Uri address) => _asked[QueryHelpers.ParseQuery(address.Query)["request_uri"].ToString()];

    /// <summary>What Keycloak does when the user has typed the password: a code for the program that asked.</summary>
    public string LogIn(string nonce, string challenge)
    {
        var code = Guid.NewGuid().ToString("N");
        _codes[code] = (nonce, challenge);
        return code;
    }

    public async ValueTask DisposeAsync() => await _app.DisposeAsync();

    private bool HasEnded(string refreshToken) =>
        LoggedOut.Contains(refreshToken) || _refreshTokenExpiresAt[refreshToken] <= _clock.GetUtcNow();

    private async Task<IResult> GiveTokensAsync(HttpRequest request)
    {
        var form = await request.ReadFormAsync();
        if (Down)
        {
            return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        }

        if (AnswersWithAPage)
        {
            return Results.Content("<html>Maintenance</html>", "text/html");
        }

        if (form["client_id"] != ClientId || form["client_secret"] != ClientSecret)
        {
            return Results.Json(new { error = "invalid_client" }, statusCode: StatusCodes.Status401Unauthorized);
        }

        if (form["grant_type"] == "refresh_token")
        {
            await Task.Delay(50); // long enough for parallel requests to meet
            var token = form["refresh_token"].ToString();
            if (RefusesRenewals || HasEnded(token))
            {
                return Results.Json(new { error = "invalid_grant" }, statusCode: StatusCodes.Status400BadRequest);
            }

            Interlocked.Increment(ref _renewals);
            return Results.Json(NewTokens(nonce: null));
        }

        var challenge = Base64UrlEncoder.Encode(SHA256.HashData(Encoding.ASCII.GetBytes(form["code_verifier"].ToString())));
        return _codes.TryRemove(form["code"].ToString(), out var asked) && asked.Challenge == challenge
            ? Results.Json(NewTokens(asked.Nonce))
            : Results.Json(new { error = "invalid_grant" }, statusCode: StatusCodes.Status400BadRequest);
    }

    private Dictionary<string, object> NewTokens(string? nonce)
    {
        var number = Interlocked.Increment(ref _tokens);
        var tokens = new Dictionary<string, object>
        {
            ["access_token"] = $"access-token-{number}",
            ["refresh_token"] = $"refresh-token-{number}",
            ["token_type"] = "Bearer",
            ["expires_in"] = 300,
        };

        // A login while the session of Keycloak lives goes on in the same session, which keeps its beginning, also with
        // prompt=login (seen with Keycloak 26.8.2). There is one user here, so there is one session.
        var now = _clock.GetUtcNow();
        if (nonce is not null && _sessionEndsAt <= now)
        {
            _sessionStartedAt = now;
        }

        // It is idle since it last gave out tokens. It does not see the requests to the API.
        var longest = _sessionStartedAt + _longestLength;
        _sessionEndsAt = now + _longestPause < longest ? now + _longestPause : longest;
        _refreshTokenExpiresAt[$"refresh-token-{number}"] = _sessionEndsAt;

        if (nonce is not null)
        {
            tokens["id_token"] = new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
            {
                Issuer = Url,
                Audience = ClientId,
                Expires = DateTime.UtcNow.AddMinutes(5),
                Subject = new ClaimsIdentity([new Claim("sub", "ana"), new Claim("nonce", nonce)]),
                SigningCredentials = new SigningCredentials(_key, SecurityAlgorithms.RsaSha256),
            });
        }

        foreach (var name in new[] { "access_token", "refresh_token", "id_token" })
        {
            if (tokens.TryGetValue(name, out var token))
            {
                GivenOut.Add((string)token);
            }
        }

        return tokens;
    }
}
