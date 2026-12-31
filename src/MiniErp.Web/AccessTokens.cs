namespace MiniErp.Web;

/// <summary>Gives the access token for a request to the API and renews it when it is about to expire (ADR-0033).</summary>
internal sealed class AccessTokens(Sessions sessions, KeycloakClient keycloak, TimeProvider clock)
{
    /// <summary>A token this close to its end is renewed, because it still has to reach the API and be checked there.</summary>
    private static readonly TimeSpan Reserve = TimeSpan.FromSeconds(30);

    /// <summary>The token, or null when Keycloak refused to renew it, which ends the session.</summary>
    /// <exception cref="KeycloakDoesNotAnswerException">The session stays, and a later request tries again.</exception>
    public async Task<string?> FindAsync(Session session, CancellationToken cancellationToken)
    {
        var tokens = await session.TokensValidAt(clock.GetUtcNow() + Reserve, keycloak.RenewAsync).WaitAsync(cancellationToken);
        if (tokens is null)
        {
            sessions.End(session);
        }

        return tokens?.AccessToken;
    }
}
