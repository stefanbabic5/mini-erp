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
        // In the order of the ids, as in FixUnitsOfMeasureAsync, so the two never deadlock.
        var idArray = ids.ToArray();
        return await ReadAsync(
            db.Items.FromSql($"SELECT *, xmin FROM catalog.items WHERE tenant_id = {tenant.TenantId} AND id = ANY({idArray}) ORDER BY id FOR SHARE"),
            cancellationToken);
    }

    public async Task FixUnitsOfMeasureAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken)
    {
        await transaction.JoinAsync(db, cancellationToken);

        // Usually empty: only the first posting of an item finds it here.
        var notFixed = await db.Items
            .Where(item => ids.Contains(item.Id) && !item.HasLedgerEntries)
            .OrderBy(item => item.Id)
            .Select(item => item.Id)
            .ToListAsync(cancellationToken);

        // One after another, always in the same order: two postings of the same items wait, but never deadlock.
        // The second one finds the flag set and changes nothing, so parallel first postings do not conflict.
        foreach (var id in notFixed)
        {
            await db.Items
                .Where(item => item.Id == id && !item.HasLedgerEntries)
                .ExecuteUpdateAsync(item => item.SetProperty(i => i.HasLedgerEntries, true), cancellationToken);
        }
    }

    // One query for all ids, one for their units, and one for the exemption reasons when an item has one; the tenant
    // filter limits all of them to the caller's tenant.
    private async Task<IReadOnlyDictionary<Guid, CatalogItem>> ReadAsync(IQueryable<Item> query, CancellationToken cancellationToken)
    {
        var items = await query.AsNoTracking().ToListAsync(cancellationToken);
        var unitIds = items.Where(item => item.UnitOfMeasureId is not null).Select(item => item.UnitOfMeasureId!.Value).Distinct().ToList();
        var units = await db.UnitsOfMeasure.AsNoTracking()
            .Where(unit => unitIds.Contains(unit.Id))
            .ToDictionaryAsync(unit => unit.Id, unit => new CatalogUnitOfMeasure(unit.Code, unit.OfficialCode), cancellationToken);

        var reasonIds = items.Where(item => item.VatExemptionReasonId is not null).Select(item => item.VatExemptionReasonId!.Value).Distinct().ToList();
        var exemptions = reasonIds.Count == 0
            ? []
            : await db.VatExemptionReasons.AsNoTracking()
                .Where(reason => reasonIds.Contains(reason.Id))
                .ToDictionaryAsync(reason => reason.Id, reason => new CatalogVatExemption(reason.Code, reason.Category, reason.TextSr, reason.TextEn), cancellationToken);

        return items.ToDictionary(
            item => item.Id,
            item => new CatalogItem(
                item.Id, item.Sku, item.Name, item.IsBlocked, item.UnitPrice, item.VatRate.ToString(), (decimal)item.VatRate,
                item.VatExemptionReasonId is { } reasonId ? exemptions[reasonId] : null,
                item.UnitOfMeasureId is { } unitId ? units[unitId] : null));
    }
}
