using MiniErp.Platform.Security;

namespace MiniErp.Platform.Database;

/// <summary>
/// The tenant context for code that builds module DbContexts outside a request: the migrator and
/// <c>dotnet ef</c>. Migrations never run queries with tenant filters, so the tenant is never read;
/// reading it anyway is a bug and throws.
/// </summary>
public sealed class NoTenantContext : ITenantContext
{
    public Guid TenantId => throw new InvalidOperationException(
        "There is no tenant outside a request: migrations and design-time tools run no tenant queries.");
}
