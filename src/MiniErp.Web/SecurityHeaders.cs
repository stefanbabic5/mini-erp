namespace MiniErp.Web;

/// <summary>What the browser may do with the pages of the UI (ADR-0033).</summary>
internal static class SecurityHeaders
{
    /// <summary>
    /// Scripts, styles and everything else only from this address, nothing inside the page as text, and no other site may
    /// show the UI in a frame. It stops a foreign script (XSS), against which the header X-CSRF does not help.
    /// </summary>
    private const string ContentSecurityPolicy =
        "default-src 'self'; object-src 'none'; base-uri 'self'; form-action 'self'; frame-ancestors 'none'";

    public static void UseSecurityHeaders(this IApplicationBuilder app) => app.Use((context, next) =>
    {
        context.Response.Headers.ContentSecurityPolicy = ContentSecurityPolicy;
        context.Response.Headers.XContentTypeOptions = "nosniff";
        return next(context);
    });
}
