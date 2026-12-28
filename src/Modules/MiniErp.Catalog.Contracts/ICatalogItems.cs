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

    /// <summary>
    /// Like <see cref="FindAsync"/>, and nobody can change or block the items until the running cross-module
    /// transaction ends (ADR-0014). Waits for a change in progress. Throws outside such a transaction (ADR-0013).
    /// </summary>
    Task<IReadOnlyDictionary<Guid, CatalogItem>> FindAndLockAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken);

    /// <summary>
    /// From the commit of the running cross-module transaction on, the items keep their unit of measure (BR-28).
    /// Inventory calls it when it posts them; only the first posting of an item changes anything. Waits for a change of
    /// the item in progress. Throws outside such a transaction (ADR-0013).
    /// </summary>
    Task FixUnitsOfMeasureAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken);
}

/// <summary>
/// What another module may know about an item. <paramref name="UnitPrice"/> is in RSD without VAT.
/// <paramref name="VatRate"/> is the category's name (e.g. <c>Standard</c>) and
/// <paramref name="VatPercent"/> what it means today (20); a document copies both (BR-08).
/// <paramref name="VatExemption"/> is set for an exempt item, and a document copies it too (BR-23).
/// <paramref name="UnitOfMeasure"/> is null only for an item from before units existed; a document copies it (BR-25).
/// </summary>
public sealed record CatalogItem(
    Guid Id,
    string Sku,
    string Name,
    bool IsBlocked,
    decimal UnitPrice,
    string VatRate,
    decimal VatPercent,
    CatalogVatExemption? VatExemption,
    CatalogUnitOfMeasure? UnitOfMeasure);

/// <summary>What an item is counted in: the tenant's own code (e.g. kom) and the official one for e-invoices (e.g. H87).</summary>
public sealed record CatalogUnitOfMeasure(string Code, string OfficialCode);

/// <summary>
/// Why an item has no VAT: the official code, the official VAT category (e.g. <c>E</c>; null only while a reason from
/// before categories existed has none) and the text for an invoice in Serbian and in English.
/// </summary>
public sealed record CatalogVatExemption(string Code, string? Category, string TextSr, string TextEn);
