using System.Collections.Concurrent;
using Microsoft.Net.Http.Headers;

namespace MiniErp.IntegrationTests.Web;

/// <summary>
/// Keeps cookies like a browser. The CookieContainer of .NET drops a cookie whose path is not the beginning of the address
/// that sets it, and those of a login are such: /login sets them for /signin-oidc. Over http it drops a cookie that is
/// marked as Secure. Some browsers make an exception for localhost, but not all, and none for another computer.
/// </summary>
internal sealed class BrowserCookies : DelegatingHandler
{
    private readonly ConcurrentDictionary<string, SetCookieHeaderValue> _cookies = new();

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var path = request.RequestUri!.AbsolutePath;
        var sent = _cookies.Values
            .Where(cookie => path.StartsWith(cookie.Path.HasValue ? cookie.Path.Value : "/", StringComparison.Ordinal))
            .Select(cookie => $"{cookie.Name}={cookie.Value}")
            .ToList();
        if (sent.Count > 0 && !request.Headers.Contains("Cookie"))
        {
            request.Headers.Add("Cookie", string.Join("; ", sent));
        }

        var response = await base.SendAsync(request, cancellationToken);
        if (response.Headers.TryGetValues("Set-Cookie", out var values))
        {
            foreach (var cookie in SetCookieHeaderValue.ParseList([.. values]))
            {
                if (cookie.Expires < DateTimeOffset.UtcNow)
                {
                    _cookies.TryRemove(cookie.Name.ToString(), out _);
                }
                else if (!cookie.Secure || request.RequestUri.Scheme == Uri.UriSchemeHttps)
                {
                    _cookies[cookie.Name.ToString()] = cookie;
                }
            }
        }

        return response;
    }
}
