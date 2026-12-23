using MiniErp.Platform.Database;

namespace MiniErp.Inventory.Ledger;

/// <summary>Why stock moved (specification §4.2).</summary>
internal enum LedgerEntryType
{
    Receipt,
    PositiveAdjustment,
    NegativeAdjustment,
    Shipment,
    ShipmentReversal,
}

/// <summary>
/// One movement of stock. BC equivalent: Item Ledger Entry. Append-only (BR-01, ADR-0004): there is
/// no method that changes an entry after it is created; a correction is a new entry.
/// </summary>
internal sealed class InventoryLedgerEntry : ITenantOwned
{
    public const int MaxDocumentTypeLength = 20;
    public const int MaxDocumentNoLength = 20;
    public const int MaxPostedByLength = 255; // Keycloak allows user names up to 255 characters

    // For EF Core, which materialises rows through this constructor and private setters.
    private InventoryLedgerEntry()
    {
        DocumentType = string.Empty;
        DocumentNo = string.Empty;
        PostedBy = string.Empty;
    }

    public InventoryLedgerEntry(
        Guid itemId,
        Guid warehouseId,
        LedgerEntryType entryType,
        decimal quantity,
        string documentType,
        string documentNo,
        DateTimeOffset postedAt,
        string postedBy)
    {
        Id = Guid.CreateVersion7();
        ItemId = itemId;
        WarehouseId = warehouseId;
        EntryType = entryType;
        Quantity = quantity;
        DocumentType = documentType;
        DocumentNo = documentNo;
        PostedAt = postedAt;
        PostedBy = postedBy;
    }

    public Guid Id { get; private set; }

    /// <summary>Set by the tenant interceptor when the row is inserted.</summary>
    public Guid TenantId { get; private set; }

    public Guid ItemId { get; private set; }

    public Guid WarehouseId { get; private set; }

    public LedgerEntryType EntryType { get; private set; }

    /// <summary>Signed: positive into the warehouse, negative out of it. Three decimals, to cover pieces, kilograms and metres.</summary>
    public decimal Quantity { get; private set; }

    public string DocumentType { get; private set; }

    public string DocumentNo { get; private set; }

    public DateTimeOffset PostedAt { get; private set; }

    /// <summary>User name from the access token of the user who posted the document.</summary>
    public string PostedBy { get; private set; }
}
