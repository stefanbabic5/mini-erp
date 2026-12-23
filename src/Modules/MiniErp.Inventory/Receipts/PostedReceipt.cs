using MiniErp.Platform.Database;

namespace MiniErp.Inventory.Receipts;

/// <summary>
/// A posted stock receipt: what came into a warehouse, when and by whom (D2-13). Immutable once
/// posted. Each line also becomes one <see cref="Ledger.InventoryLedgerEntry"/>.
/// </summary>
internal sealed class PostedReceipt : ITenantOwned
{
    public const string DocumentType = "Receipt";

    private readonly List<PostedReceiptLine> _lines = [];

    // For EF Core, which materialises rows through this constructor and private setters.
    private PostedReceipt()
    {
        No = string.Empty;
        PostedBy = string.Empty;
    }

    public PostedReceipt(string no, Guid warehouseId, DateTimeOffset postedAt, string postedBy)
    {
        Id = Guid.CreateVersion7();
        No = no;
        WarehouseId = warehouseId;
        PostedAt = postedAt;
        PostedBy = postedBy;
    }

    public Guid Id { get; private set; }

    /// <summary>Set by the tenant interceptor when the row is inserted.</summary>
    public Guid TenantId { get; private set; }

    /// <summary>Number from the tenant's RCPT series, e.g. RCPT-00001.</summary>
    public string No { get; private set; }

    public Guid WarehouseId { get; private set; }

    public DateTimeOffset PostedAt { get; private set; }

    public string PostedBy { get; private set; }

    public IReadOnlyList<PostedReceiptLine> Lines => _lines;

    public PostedReceiptLine AddLine(Guid itemId, string sku, string itemName, decimal quantity)
    {
        var line = new PostedReceiptLine(Id, _lines.Count + 1, itemId, sku, itemName, quantity);
        _lines.Add(line);
        return line;
    }
}

/// <summary>
/// One line of a posted receipt. Keeps a copy of the item's SKU and name as they were when the
/// receipt was posted, as documents do (BR-08). Tenant-owned like every child row.
/// </summary>
internal sealed class PostedReceiptLine : ITenantOwned
{
    public const int MaxSkuLength = 20;
    public const int MaxItemNameLength = 100;

    // For EF Core, which materialises rows through this constructor and private setters.
    private PostedReceiptLine()
    {
        Sku = string.Empty;
        ItemName = string.Empty;
    }

    public PostedReceiptLine(Guid receiptId, int lineNo, Guid itemId, string sku, string itemName, decimal quantity)
    {
        Id = Guid.CreateVersion7();
        ReceiptId = receiptId;
        LineNo = lineNo;
        ItemId = itemId;
        Sku = sku;
        ItemName = itemName;
        Quantity = quantity;
    }

    public Guid Id { get; private set; }

    /// <summary>Set by the tenant interceptor when the row is inserted.</summary>
    public Guid TenantId { get; private set; }

    public Guid ReceiptId { get; private set; }

    public int LineNo { get; private set; }

    public Guid ItemId { get; private set; }

    public string Sku { get; private set; }

    public string ItemName { get; private set; }

    public decimal Quantity { get; private set; }
}
