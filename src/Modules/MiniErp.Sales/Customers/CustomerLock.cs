using Microsoft.EntityFrameworkCore;
using MiniErp.Platform.Security;

namespace MiniErp.Sales.Customers;

/// <summary>Reads a customer so that nobody can block it before the running transaction ends (ADR-0014).</summary>
internal static class CustomerLock
{
    /// <summary>
    /// The customer of an existing order. It stays locked until the transaction ends; a block in progress is
    /// waited for. Other transactions may take the same lock, so they do not wait for each other.
    /// </summary>
    public static Task<Customer> ReadAndLockAsync(
        SalesDbContext db, ITenantContext tenant, Guid customerId, CancellationToken cancellationToken) =>
        // Raw SQL, because EF Core cannot express a row lock; it names the tenant itself (ADR-0003).
        db.Customers
            .FromSql($"SELECT *, xmin FROM sales.customers WHERE tenant_id = {tenant.TenantId} AND id = {customerId} FOR SHARE")
            .AsNoTracking()
            .SingleAsync(cancellationToken);
}
