using System.Collections.Concurrent;
using System.Security.Cryptography;
using Microsoft.AspNetCore.WebUtilities;

namespace MiniErp.Web;

/// <summary>The tokens of one user, as Keycloak gave them. They never leave the server, except the access token, to the API.</summary>
internal sealed record SessionTokens(string AccessToken, string RefreshToken, DateTimeOffset AccessTokenExpiresAt);

/// <summary>One login of one user in one browser.</summary>
internal sealed class Session(string key, SessionTokens tokens, DateTimeOffset startedAt)
{
    private readonly Lock _renewalLock = new();
    private long _lastRequestAt = startedAt.UtcTicks;
    private volatile SessionTokens _tokens = tokens;
    private Task<SessionTokens?>? _renewal;

    public string Key { get; } = key;

    public SessionTokens Tokens => _tokens;

    public bool HasEndedAt(DateTimeOffset now) =>
        now - startedAt >= Sessions.LongestLength
        || now.UtcTicks - Interlocked.Read(ref _lastRequestAt) >= Sessions.LongestPause.Ticks;

    public void WasUsedAt(DateTimeOffset now) => Interlocked.Exchange(ref _lastRequestAt, now.UtcTicks);

    /// <summary>
    /// The tokens, renewed first when the access token does not live until <paramref name="moment"/>. Null when the renewal
    /// was refused. A screen sends several requests at once: they all wait for one renewal and share its result, also a
    /// failure, so they do not wait for Keycloak one after another.
    /// </summary>
    public Task<SessionTokens?> TokensValidAt(DateTimeOffset moment, Func<SessionTokens, Task<SessionTokens?>> renew)
    {
        lock (_renewalLock)
        {
            return _tokens.AccessTokenExpiresAt > moment
                ? Task.FromResult<SessionTokens?>(_tokens)
                : _renewal ??= RenewAsync(renew);
        }
    }

    private async Task<SessionTokens?> RenewAsync(Func<SessionTokens, Task<SessionTokens?>> renew)
    {
        await Task.Yield(); // leaves the lock above before anything else happens
        try
        {
            var renewed = await renew(_tokens);
            _tokens = renewed ?? _tokens;
            return renewed;
        }
        finally
        {
            lock (_renewalLock)
            {
                _renewal = null; // a later request may try again
            }
        }
    }
}

/// <summary>
/// The sessions of everybody who is logged in, in the memory of this program (ADR-0033): a restart ends them all, and a
/// second copy of the program would not know them.
/// </summary>
internal sealed class Sessions(TimeProvider clock)
{
    /// <summary>
    /// Without a request for this long, the user has probably left the computer. Keycloak counts from its last renewal of a
    /// token, up to 4.5 minutes before the last request, so ssoSessionIdleTimeout in the realm must be 5 minutes longer.
    /// </summary>
    public static readonly TimeSpan LongestPause = TimeSpan.FromMinutes(30);

    /// <summary>
    /// However much it is used, a session ends after a day of work. ssoSessionMaxLifespan in the realm must be much longer: a
    /// new login goes on with the session that Keycloak still has, and that one keeps its beginning.
    /// </summary>
    public static readonly TimeSpan LongestLength = TimeSpan.FromHours(10);

    private readonly ConcurrentDictionary<string, Session> _sessions = new();

    public Session Start(SessionTokens tokens)
    {
        var now = clock.GetUtcNow();
        foreach (var ended in _sessions.Values.Where(session => session.HasEndedAt(now)))
        {
            End(ended); // of a user who never came back
        }

        // Whoever knows the key is logged in, so it cannot be guessed: 256 random bits.
        var session = new Session(WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32)), tokens, now);
        _sessions[session.Key] = session;
        return session;
    }

    /// <summary>Finds the session of a request, which keeps it alive. Null when there is none or it has ended.</summary>
    public Session? FindForRequest(string key)
    {
        var now = clock.GetUtcNow();
        if (!_sessions.TryGetValue(key, out var session))
        {
            return null;
        }

        if (session.HasEndedAt(now))
        {
            End(session);
            return null;
        }

        session.WasUsedAt(now);
        return session;
    }

    public void End(Session session) => _sessions.TryRemove(session.Key, out _);
}
