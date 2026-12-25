namespace MiniErp.Catalog.Contracts;

/// <summary>
/// Looks up items of the current tenant for other modules (ADR-0011). The tenant comes from the
/// caller's request, as everywhere else; another tenant's item is simply not found (BR-13).
/// </summary>
public interface ICatalogItems
{
    /// <summary>
    /// The items with the given ids that exist in the current tenant, keyed by id. Ids that are
    /// unknown or belong to another tenant are missing from the result.
    /// </summary>
    Task<IReadOnlyDictionary<Guid, CatalogItem>> FindAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken);
}

/// <summary>
/// What another module may know about an item. <paramref name="UnitPrice"/> is in RSD without VAT.
/// <paramref name="VatRate"/> is the category's name (e.g. <c>Standard</c>) and
/// <paramref name="VatPercent"/> what it means today (20); a document copies both (BR-08).
/// </summary>
public sealed record CatalogItem(
    Guid Id, string Sku, string Name, bool IsBlocked, decimal UnitPrice, string VatRate, decimal VatPercent);
