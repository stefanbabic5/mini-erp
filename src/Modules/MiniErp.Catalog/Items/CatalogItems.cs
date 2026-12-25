using Microsoft.EntityFrameworkCore;
using MiniErp.Catalog.Contracts;

namespace MiniErp.Catalog.Items;

/// <summary>Catalog's implementation of <see cref="ICatalogItems"/>, on top of its own DbContext and tenant filter.</summary>
internal sealed class CatalogItems(CatalogDbContext db) : ICatalogItems
{
    public async Task<IReadOnlyDictionary<Guid, CatalogItem>> FindAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken)
    {
        if (ids.Count == 0)
        {
            return new Dictionary<Guid, CatalogItem>();
        }

        // One query for all ids; the tenant filter limits it to the caller's tenant.
        return await db.Items.AsNoTracking()
            .Where(item => ids.Contains(item.Id))
            .ToDictionaryAsync(
                item => item.Id,
                item => new CatalogItem(
                    item.Id, item.Sku, item.Name, item.IsBlocked, item.UnitPrice, item.VatRate.ToString(), (decimal)item.VatRate),
                cancellationToken);
    }
}
