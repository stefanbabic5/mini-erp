using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using MiniErp.Platform.Security;
using Shouldly;

namespace MiniErp.IntegrationTests;

/// <summary>
/// Every endpoint names the permission it requires. The fallback policy only asks for a user with a
/// tenant, so an endpoint that forgets its permission would be open to every role, and no other test
/// would notice.
/// </summary>
public class EndpointPermissionTests(ApiFactory api)
{
    /// <summary>
    /// The endpoints that require no permission, written out on purpose: a new endpoint fails this test
    /// until it requires a permission or is added here.
    /// </summary>
    private static readonly string[] WithoutPermission =
    [
        "ANY /health/live: anonymous",
        "ANY /health/ready: anonymous",
        "GET /api/platform/me: any user with a tenant", // everyone may see who the API thinks they are
        "GET /openapi/{documentName}.json: anonymous", // Development only
        "GET /scalar/*: anonymous", // Development only
    ];

    [Fact]
    public void Every_endpoint_requires_a_permission_or_is_a_listed_exception()
    {
        var actual = api.Services.GetRequiredService<EndpointDataSource>().Endpoints
            .OfType<RouteEndpoint>()
            .Where(endpoint => !RequiresPermission(endpoint))
            .Select(Describe)
            .Distinct()
            .Order(StringComparer.Ordinal);

        actual.ShouldBe(WithoutPermission);
    }

    // AllowAnonymous switches authorization off, whatever policy stands next to it.
    private static bool RequiresPermission(RouteEndpoint endpoint) =>
        endpoint.Metadata.GetMetadata<IAllowAnonymous>() is null
        && endpoint.Metadata.GetOrderedMetadata<IAuthorizeData>()
            .Any(data => data.Policy is not null && Permissions.All.Contains(data.Policy));

    private static string Describe(RouteEndpoint endpoint)
    {
        var access = endpoint.Metadata.GetMetadata<IAllowAnonymous>() is null ? "any user with a tenant" : "anonymous";
        var route = endpoint.RoutePattern.RawText!;

        // The method is part of the exception: a PUT on a listed GET route is a different endpoint.
        var methods = endpoint.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods ?? ["ANY"];

        // The Scalar package maps its page and assets itself; their names may change with its version.
        return $"{string.Join(',', methods)} {(route.StartsWith("/scalar/", StringComparison.Ordinal) ? "/scalar/*" : route)}: {access}";
    }
}
