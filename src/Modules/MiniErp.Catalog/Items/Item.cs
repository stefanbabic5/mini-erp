using MiniErp.Platform.Database;

namespace MiniErp.Catalog.Items;

/// <summary>VAT rates in Serbia (specification §4.1). The percentage is part of the meaning, not data.</summary>
internal enum VatRate
{
    Standard = 20,
    Reduced = 10,
    Exempt = 0,
}

/// <summary>
/// Something a tenant sells. BC equivalent: Item. The SKU (BC: No.) is fixed once created,
/// because documents copy it (BR-08); name, price and VAT rate can change, the unit of measure until the first posting (BR-28).
/// </summary>
internal sealed class Item : ITenantOwned
{
    public const int MaxSkuLength = 20;
    public const int MaxNameLength = 100;

    // For EF Core, which materialises rows through this constructor and private setters.
    private Item()
    {
        Sku = string.Empty;
        Name = string.Empty;
    }

    public Item(string sku, string name, decimal unitPrice, VatRate vatRate, Guid? vatExemptionReasonId, Guid unitOfMeasureId)
    {
        Id = Guid.CreateVersion7();
        Sku = sku;
        Name = name;
        UnitPrice = unitPrice;
        VatRate = vatRate;
        VatExemptionReasonId = vatExemptionReasonId;
        UnitOfMeasureId = unitOfMeasureId;
        CreatedAt = UpdatedAt = DateTimeOffset.UtcNow;
    }

    public Guid Id { get; private set; }

    /// <summary>Set by the tenant interceptor when the row is inserted.</summary>
    public Guid TenantId { get; private set; }

    public string Sku { get; private set; }

    public string Name { get; private set; }

    /// <summary>Price per unit in RSD, without VAT, 2 decimals (BR-10).</summary>
    public decimal UnitPrice { get; private set; }

    public VatRate VatRate { get; private set; }

    /// <summary>Why an exempt item has no VAT; every other item has none (BR-23). BC: VAT Clause Code.</summary>
    public Guid? VatExemptionReasonId { get; private set; }

    /// <summary>
    /// What the item's quantities and price are in (BR-25). Null only on an item from before units existed; it gets on
    /// no order until it has one. BC: Base Unit of Measure.
    /// </summary>
    public Guid? UnitOfMeasureId { get; private set; }

    /// <summary>
    /// Inventory has posted the item at least once, so its unit is fixed (BR-28). A copy of what the ledger knows, kept
    /// here so that Catalog need not ask Inventory (ADR-0022). Never goes back to false: ledger entries stay.
    /// </summary>
    public bool HasLedgerEntries { get; private set; }

    /// <summary>A blocked item cannot be added to an order, and a draft with it cannot be released (BR-11). Items are blocked rather than deleted; one with ledger entries can never be deleted (BR-12).</summary>
    public bool IsBlocked { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    /// <summary>PostgreSQL's row version (xmin). Sent to clients as the ETag (ADR-0002).</summary>
    public uint Version { get; private set; }

    /// <summary>The ledger holds only quantities, so another unit would change what the old ones mean. An item without a unit can still get one.</summary>
    public bool CanHaveUnit(Guid unitOfMeasureId) => !HasLedgerEntries || UnitOfMeasureId is null || UnitOfMeasureId == unitOfMeasureId;

    public void Update(string name, decimal unitPrice, VatRate vatRate, Guid? vatExemptionReasonId, Guid unitOfMeasureId)
    {
        Name = name;
        UnitPrice = unitPrice;
        VatRate = vatRate;
        VatExemptionReasonId = vatExemptionReasonId;
        UnitOfMeasureId = unitOfMeasureId;
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    public void Block()
    {
        IsBlocked = true;
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    public void Unblock()
    {
        IsBlocked = false;
        UpdatedAt = DateTimeOffset.UtcNow;
    }
}
