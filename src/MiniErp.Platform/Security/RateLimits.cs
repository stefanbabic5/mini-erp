using System.Globalization;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace MiniErp.Platform.Security;

/// <summary>Settings of the rate limits, from the configuration section <c>RateLimiting</c>. Every one has a default.</summary>
public sealed class RateLimitOptions
{
    public const string Section = "RateLimiting";

    /// <summary>How many requests a user may send at once after a pause.</summary>
    public int Burst { get; set; } = 100;

    /// <summary>How many requests a second a user may send for as long as they like.</summary>
    public int RequestsPerSecond { get; set; } = 20;

    public bool IsValid => Burst >= 1 && RequestsPerSecond >= 1;
}

/// <summary>Refuses the requests of a user who sends too many (ADR-0029).</summary>
public static class RateLimits
{
    /// <summary>
    /// Every user has a bucket of tokens: a request takes one, and the bucket fills up at a steady rate. So a screen
    /// that sends many requests at once is served, and a script that never stops is slowed down.
    /// </summary>
    public static IServiceCollection AddRateLimits(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<RateLimitOptions>()
            .Bind(configuration.GetSection(RateLimitOptions.Section))
            .Validate(options => options.IsValid, $"{RateLimitOptions.Section}: Burst and RequestsPerSecond must be at least 1.")
            .ValidateOnStart();

        services.AddRateLimiter(limiter =>
        {
            limiter.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            limiter.OnRejected = AnswerAsync;
            limiter.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(context =>
                RateLimitPartition.GetTokenBucketLimiter(OwnerOf(context), _ =>
                {
                    var options = context.RequestServices.GetRequiredService<IOptions<RateLimitOptions>>().Value;
                    return new TokenBucketRateLimiterOptions
                    {
                        TokenLimit = options.Burst,
                        TokensPerPeriod = options.RequestsPerSecond,
                        ReplenishmentPeriod = TimeSpan.FromSeconds(1),
                        QueueLimit = 0, // refused at once: a waiting request would hold its connection
                    };
                }));
        });
        return services;
    }

    /// <summary>
    /// The user of the token, so that a new token is no way around the limit. Requests without a valid token share
    /// the limit of their address; they can never use up the one of a user.
    /// </summary>
    private static string OwnerOf(HttpContext context) =>
        context.User.FindFirst(MiniErpClaims.Subject)?.Value is { } userId
            ? $"user {userId}"
            : $"address {context.Connection.RemoteIpAddress}";

    private static async ValueTask AnswerAsync(OnRejectedContext rejected, CancellationToken cancellationToken)
    {
        var response = rejected.HttpContext.Response;
        if (rejected.Lease.TryGetMetadata(MetadataName.RetryAfter, out var wait))
        {
            response.Headers.RetryAfter = Math.Ceiling(wait.TotalSeconds).ToString(CultureInfo.InvariantCulture);
        }

        await TypedResults.Problem(
            statusCode: StatusCodes.Status429TooManyRequests,
            title: "Too many requests.",
            detail: "Wait for as many seconds as the Retry-After header says and send the request again.",
            extensions: new Dictionary<string, object?> { ["code"] = "platform.too_many_requests" })
            .ExecuteAsync(rejected.HttpContext);
    }
}
