using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using Yarp.ReverseProxy.Forwarder;

namespace MiniErp.Web;

/// <summary>Sends the requests of the UI on to the API, with the token of the user instead of the cookie (ADR-0033).</summary>
internal static class ApiForwarding
{
    public static void AddApiForwarding(this IServiceCollection services)
    {
        services.AddHttpForwarder();
        services.AddSingleton(_ => new HttpMessageInvoker(new SocketsHttpHandler
        {
            // An answer goes back as it came: nothing is followed, unpacked or remembered here.
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.None,
            UseCookies = false,
            UseProxy = false,
            ConnectTimeout = TimeSpan.FromSeconds(10),
            ActivityHeadersPropagator = DistributedContextPropagator.Current, // the trace continues in the API
        }));
    }

    public static void MapApiForwarding(this IEndpointRouteBuilder endpoints, WebSettings settings) =>
        endpoints.Map("/api/{**rest}", async (HttpContext context, AccessTokens tokens, IHttpForwarder forwarder, HttpMessageInvoker client) =>
        {
            string? token;
            try
            {
                token = await tokens.FindAsync(context.FindSession()!, context.RequestAborted);
            }
            catch (KeycloakDoesNotAnswerException exception)
            {
                context.RequestServices.GetRequiredService<ILogger<AccessTokens>>().LogWarning(exception, "A token could not be renewed.");
                await TypedResults.Problem(
                    statusCode: StatusCodes.Status503ServiceUnavailable,
                    title: "The login service does not answer.",
                    detail: "Nothing was changed. Repeat the request in a moment.",
                    extensions: new Dictionary<string, object?> { ["code"] = "web.keycloak_does_not_answer" }).ExecuteAsync(context);
                return;
            }

            if (token is null)
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }

            await forwarder.SendAsync(context, settings.ApiBaseUrl.ToString(), client, ForwarderRequestConfig.Empty, new WithToken(token));
        }).RequireAuthorization();

    private sealed class WithToken(string accessToken) : HttpTransformer
    {
        public override async ValueTask TransformRequestAsync(
            HttpContext httpContext, HttpRequestMessage proxyRequest, string destinationPrefix, CancellationToken cancellationToken)
        {
            await base.TransformRequestAsync(httpContext, proxyRequest, destinationPrefix, cancellationToken);
            proxyRequest.Headers.Host = null; // the API's own name, not the one the browser asked for
            proxyRequest.Headers.Remove("Cookie");
            proxyRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        }

        public override async ValueTask<bool> TransformResponseAsync(
            HttpContext httpContext, HttpResponseMessage? proxyResponse, CancellationToken cancellationToken)
        {
            var sendBody = await base.TransformResponseAsync(httpContext, proxyResponse, cancellationToken);

            // Otherwise the next person at the computer could find an invoice in the browser after the logout.
            httpContext.Response.Headers.CacheControl = "no-store";
            return sendBody;
        }
    }
}
