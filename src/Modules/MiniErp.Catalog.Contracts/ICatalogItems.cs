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

/// <summary>What another module may know about an item.</summary>
public sealed record CatalogItem(Guid Id, string Sku, string Name, bool IsBlocked);
