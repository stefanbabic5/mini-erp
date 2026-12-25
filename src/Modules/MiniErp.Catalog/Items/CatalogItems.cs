using Microsoft.EntityFrameworkCore;
using MiniErp.Catalog.Contracts;
using MiniErp.Platform.Database;
using MiniErp.Platform.Security;

namespace MiniErp.Catalog.Items;

/// <summary>Catalog's implementation of <see cref="ICatalogItems"/>, on top of its own DbContext and tenant filter.</summary>
internal sealed class CatalogItems(CatalogDbContext db, CrossModuleTransaction transaction, ITenantContext tenant) : ICatalogItems
{
    public Task<IReadOnlyDictionary<Guid, CatalogItem>> FindAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken) =>
        ReadAsync(db.Items.Where(item => ids.Contains(item.Id)), cancellationToken);

    public async Task<IReadOnlyDictionary<Guid, CatalogItem>> FindAndLockAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken)
    {
        await transaction.JoinAsync(db, cancellationToken);

        // EF Core cannot express a row lock. The statement names the tenant itself, so it never locks another
        // tenant's row (ADR-0003). FOR SHARE: releases of the same item do not wait for each other, a change does.
        var idArray = ids.ToArray();
        return await ReadAsync(
            db.Items.FromSql($"SELECT *, xmin FROM catalog.items WHERE tenant_id = {tenant.TenantId} AND id = ANY({idArray}) FOR SHARE"),
            cancellationToken);
    }

    // One query for all ids; the tenant filter limits it to the caller's tenant.
    private static async Task<IReadOnlyDictionary<Guid, CatalogItem>> ReadAsync(IQueryable<Item> items, CancellationToken cancellationToken) =>
        await items.AsNoTracking().ToDictionaryAsync(
            item => item.Id,
            item => new CatalogItem(
                item.Id, item.Sku, item.Name, item.IsBlocked, item.UnitPrice, item.VatRate.ToString(), (decimal)item.VatRate),
            cancellationToken);
}
