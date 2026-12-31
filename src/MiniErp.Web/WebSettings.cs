namespace MiniErp.Web;

/// <summary>What MiniErp.Web must be told before it can start: where the API is, and how it introduces itself to Keycloak.</summary>
internal sealed record WebSettings(Uri ApiBaseUrl, string Authority, string ClientId, string ClientSecret, bool RequireHttpsMetadata)
{
    private const string ApiBaseUrlKey = "Api:BaseUrl";
    private const string OidcSection = "Authentication:Oidc";

    public static WebSettings From(IConfiguration configuration) => new(
        Uri.TryCreate(Required(configuration, ApiBaseUrlKey), UriKind.Absolute, out var url) && url.Scheme is "http" or "https"
            ? url
            : throw new InvalidOperationException($"{ApiBaseUrlKey} must be the address of the API, for example http://localhost:5100."),
        Required(configuration, $"{OidcSection}:Authority"),
        Required(configuration, $"{OidcSection}:ClientId"),
        Required(configuration, $"{OidcSection}:ClientSecret"),
        configuration.GetValue($"{OidcSection}:RequireHttpsMetadata", defaultValue: true));

    private static string Required(IConfiguration configuration, string key) =>
        configuration[key] is { } value && !string.IsNullOrWhiteSpace(value)
            ? value
            : throw new InvalidOperationException($"{key} is missing (see appsettings.Development.json).");
}
