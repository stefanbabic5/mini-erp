using System.Globalization;
using System.Net;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;

namespace MiniErp.Web;

/// <summary>Keycloak could not be reached, or answered with an error of its own. Nobody knows more about the session.</summary>
internal sealed class KeycloakDoesNotAnswerException(Exception inner) : Exception("Keycloak does not answer.", inner);

/// <summary>The requests to Keycloak that no browser sees. The login itself is done by the OpenID Connect handler.</summary>
internal sealed class KeycloakClient(IOptionsMonitor<OpenIdConnectOptions> login, TimeProvider clock, ILogger<KeycloakClient> logger)
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private OpenIdConnectOptions Options => login.Get(OpenIdConnectDefaults.AuthenticationScheme);

    /// <summary>
    /// Ends the whole session at Keycloak, also for other programs, with the refresh token in a request of this server. The
    /// usual way sends the browser there with the ID token in the address, and no token may reach the browser. When Keycloak
    /// does not answer, its session ends by itself later; a login here asks for the password in any case.
    /// </summary>
    public async Task EndSessionAsync(Session session)
    {
        // The address that Keycloak announces is the one for browsers, which this server may not reach (ADR-0034).
        // Not cancelled with the request: a user who closes the window right after the click still wants to be logged out.
        using var timeout = new CancellationTokenSource(Timeout);
        try
        {
            using var response = await SendAsync(_ => $"{Options.Authority!.TrimEnd('/')}/protocol/openid-connect/logout", new()
            {
                ["refresh_token"] = session.Tokens.RefreshToken,
            }, timeout.Token);
            response.EnsureSuccessStatusCode();
        }
        catch (Exception exception) when (IsNoAnswer(exception))
        {
            logger.LogWarning(exception, "Keycloak did not confirm the end of a session.");
        }
    }

    /// <summary>New tokens for old ones, or null when Keycloak refuses: its session has ended, or the user was disabled.</summary>
    public async Task<SessionTokens?> RenewAsync(SessionTokens tokens)
    {
        // Not cancelled with a request: others wait for the same renewal.
        using var timeout = new CancellationTokenSource(Timeout);
        try
        {
            using var response = await SendAsync(keycloak => keycloak.TokenEndpoint, new()
            {
                ["grant_type"] = "refresh_token",
                ["refresh_token"] = tokens.RefreshToken,
            }, timeout.Token);

            var refused = response.StatusCode == HttpStatusCode.BadRequest;
            if (!refused)
            {
                response.EnsureSuccessStatusCode();
            }

            var answer = new OpenIdConnectMessage(await response.Content.ReadAsStringAsync(timeout.Token));
            if (refused && answer.Error == "invalid_grant")
            {
                logger.LogInformation("Keycloak refused to renew a token, so the session ends: {Reason}", answer.ErrorDescription);
                return null;
            }

            return TokensFrom(answer, tokens.RefreshToken);
        }
        catch (Exception exception) when (IsNoAnswer(exception))
        {
            throw new KeycloakDoesNotAnswerException(exception);
        }
    }

    /// <summary>The tokens in an answer of Keycloak. A renewal may leave the refresh token out: then the old one stays valid.</summary>
    public SessionTokens TokensFrom(OpenIdConnectMessage answer, string? oldRefreshToken = null) => new(
        answer.AccessToken,
        answer.RefreshToken ?? oldRefreshToken ?? throw new InvalidOperationException("Keycloak gave no refresh token."),
        clock.GetUtcNow().AddSeconds(int.Parse(answer.ExpiresIn, CultureInfo.InvariantCulture)));

    /// <summary>Is this what a request to Keycloak throws when there is no usable answer?</summary>
    public static bool IsNoAnswer(Exception exception) =>
        // InvalidOperationException: the OpenID Connect library cannot read the addresses of Keycloak. The last two: the
        // answer is not one with tokens, for example the page of a proxy in between.
        exception is HttpRequestException or OperationCanceledException or InvalidOperationException or ArgumentException or FormatException;

    private async Task<HttpResponseMessage> SendAsync(
        Func<OpenIdConnectConfiguration, string> address, Dictionary<string, string> form, CancellationToken cancellationToken)
    {
        var options = Options;
        var keycloak = await options.ConfigurationManager!.GetConfigurationAsync(cancellationToken);
        form["client_id"] = options.ClientId!;
        form["client_secret"] = options.ClientSecret!;
        using var content = new FormUrlEncodedContent(form);
        return await options.Backchannel.PostAsync(address(keycloak), content, cancellationToken);
    }
}
