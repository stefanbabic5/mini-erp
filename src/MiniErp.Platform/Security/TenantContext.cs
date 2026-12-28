using Microsoft.AspNetCore.Http;

namespace MiniErp.Platform.Security;

/// <summary>
/// The tenant the current code works for. In a request it comes only from the access token, never from
/// the URL, a header or the body; in the background, from the outbox message that is processed (ADR-0003).
/// </summary>
public interface ITenantContext
{
    /// <summary>The current tenant. Throws when there is none, which is a bug: every
    /// non-anonymous endpoint requires a tenant through the fallback authorization policy, and
    /// background work sets the tenant of its message first.</summary>
    Guid TenantId { get; }
}

internal sealed class CurrentTenantContext(IHttpContextAccessor httpContextAccessor, MessageTenant messageTenant) : ITenantContext
{
    // A request never looks at the message's tenant, not even when its token has none.
    public Guid TenantId => httpContextAccessor.HttpContext is { } request
        ? request.User.FindTenantId() ?? throw new InvalidOperationException("The current request has no tenant.")
        : messageTenant.TenantId ?? throw new InvalidOperationException("There is no request and no outbox message, so there is no tenant.");
}

/// <summary>The tenant of the outbox message a background scope works on. Set only by the outbox processor.</summary>
internal sealed class MessageTenant
{
    public Guid? TenantId { get; set; }
}
