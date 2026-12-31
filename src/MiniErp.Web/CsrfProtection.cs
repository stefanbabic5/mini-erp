namespace MiniErp.Web;

/// <summary>
/// Refuses a change that another site could have caused (CSRF, ADR-0033). The browser adds the cookie to a request by
/// itself, whoever caused it, but it lets a page of another site add a header only when the server allows that (CORS), and
/// this program never does. So the value of the header is no secret: that it is there is the proof.
/// </summary>
internal static class CsrfProtection
{
    public const string HeaderName = "X-CSRF";

    public static void UseCsrfProtection(this IApplicationBuilder app) => app.Use((context, next) =>
        HttpMethods.IsGet(context.Request.Method) || HttpMethods.IsHead(context.Request.Method) || context.Request.Headers[HeaderName] == "1"
            ? next(context)
            : TypedResults.Problem(
                statusCode: StatusCodes.Status403Forbidden,
                title: "The header against requests from other sites is missing.",
                detail: $"A request that can change something needs the header '{HeaderName}: 1'.",
                extensions: new Dictionary<string, object?> { ["code"] = "web.csrf_header_missing" }).ExecuteAsync(context));
}
