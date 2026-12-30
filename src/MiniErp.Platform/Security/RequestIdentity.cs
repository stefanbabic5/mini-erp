using System.Collections;
using System.Diagnostics;
using System.Security.Claims;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace MiniErp.Platform.Security;

/// <summary>Puts the tenant id and the user id of the token on everything a request logs, and on its span in a trace (specification §9).</summary>
public static class RequestIdentity
{
    /// <summary>
    /// Has to be the first middleware: the handler of unhandled exceptions writes its log entry outside of
    /// everything that comes after it. The user is not known yet at that moment;
    /// <see cref="UseUserInLogs"/> adds it to the same scope.
    /// </summary>
    public static IApplicationBuilder UseLogScopeOfRequest(this IApplicationBuilder app)
    {
        var logger = app.ApplicationServices.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(RequestIdentity));
        return app.Use(async (context, next) =>
        {
            var scope = new Scope();
            context.Features.Set(scope);
            using (logger.BeginScope(scope))
            {
                await next(context);
            }
        });
    }

    /// <summary>Directly after the authentication, so that a refused request is logged with its user too.</summary>
    public static IApplicationBuilder UseUserInLogs(this IApplicationBuilder app) => app.Use((context, next) =>
    {
        context.Features.GetRequiredFeature<Scope>().User = context.User;
        return next(context);
    });

    /// <summary>The same for the span of the request, when it ends.</summary>
    public static void AddTo(Activity activity, HttpContext context)
    {
        foreach (var (name, value) in new Scope { User = context.User })
        {
            activity.SetTag(name, value?.ToString());
        }
    }

    /// <summary>
    /// What a request without a valid token does not have is left out. It keeps the user and not the HttpContext:
    /// an exporter reads the values after the request, when its HttpContext may serve another one.
    /// </summary>
    private sealed class Scope : IEnumerable<KeyValuePair<string, object?>>
    {
        public ClaimsPrincipal? User { get; set; }

        public IEnumerator<KeyValuePair<string, object?>> GetEnumerator()
        {
            if (User?.FindTenantId() is { } tenantId)
            {
                yield return new("TenantId", tenantId);
            }

            if (User?.FindFirst(MiniErpClaims.Subject)?.Value is { } userId)
            {
                yield return new("UserId", userId);
            }
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

        // For a logger that writes scopes as text, such as the console.
        public override string ToString() => string.Join(' ', this.Select(value => $"{value.Key}:{value.Value}"));
    }
}
