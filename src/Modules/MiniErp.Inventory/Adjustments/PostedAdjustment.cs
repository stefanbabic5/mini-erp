using MiniErp.Inventory.Ledger;
using MiniErp.Platform.Database;

namespace MiniErp.Inventory.Adjustments;

/// <summary>Which way a line of an adjustment moves stock (D2-23). BC: the Entry Type of an Item Journal line.</summary>
internal enum AdjustmentEntryType
{
    PositiveAdjustment,
    NegativeAdjustment,
}

/// <summary>
/// A posted stock adjustment: stock found or lost in a warehouse outside any other document, with the
/// reason it was posted (D2-24). Immutable once posted (BR-06). Each line also becomes one
/// <see cref="InventoryLedgerEntry"/>. BC: an Item Journal posted with positive and negative adjustments.
/// </summary>
internal sealed class PostedAdjustment : ITenantOwned
{
    public const string DocumentType = "Adjustment";
    public const int MaxReasonLength = 200;

    private readonly List<PostedAdjustmentLine> _lines = [];

    // For EF Core, which materialises rows through this constructor and private setters.
    private PostedAdjustment()
    {
        No = string.Empty;
        Reason = string.Empty;
        PostedBy = string.Empty;
    }

    public PostedAdjustment(string no, Guid warehouseId, string reason, DateTimeOffset postedAt, string postedBy)
    {
        Id = Guid.CreateVersion7();
        No = no;
        WarehouseId = warehouseId;
        Reason = reason;
        PostedAt = postedAt;
        PostedBy = postedBy;
    }

    public Guid Id { get; private set; }

    /// <summary>Set by the tenant interceptor when the row is inserted.</summary>
    public Guid TenantId { get; private set; }

    /// <summary>Number from the tenant's ADJ series, e.g. ADJ-00001.</summary>
    public string No { get; private set; }

    public Guid WarehouseId { get; private set; }

    /// <summary>Why the stock was adjusted, written when it was posted (D2-24).</summary>
    public string Reason { get; private set; }

    public DateTimeOffset PostedAt { get; private set; }

    public string PostedBy { get; private set; }

    public IReadOnlyList<PostedAdjustmentLine> Lines => _lines;

    public PostedAdjustmentLine AddLine(Guid itemId, string sku, string itemName, AdjustmentEntryType entryType, decimal quantity)
    {
        var line = new PostedAdjustmentLine(Id, _lines.Count + 1, itemId, sku, itemName, entryType, quantity);
        _lines.Add(line);
        return line;
    }
}

/// <summary>
/// One line of a posted adjustment: the item (with a copy of its SKU and name, BR-08), which way the
/// stock moved, and the quantity, always positive.
/// </summary>
internal sealed class PostedAdjustmentLine : ITenantOwned
{
    // For EF Core, which materialises rows through this constructor and private setters.
    private PostedAdjustmentLine()
    {
        Sku = string.Empty;
        ItemName = string.Empty;
    }

    public PostedAdjustmentLine(
        Guid adjustmentId, int lineNo, Guid itemId, string sku, string itemName, AdjustmentEntryType entryType, decimal quantity)
    {
        Id = Guid.CreateVersion7();
        AdjustmentId = adjustmentId;
        LineNo = lineNo;
        ItemId = itemId;
        Sku = sku;
        ItemName = itemName;
        EntryType = entryType;
        Quantity = quantity;
    }

    public Guid Id { get; private set; }

    /// <summary>Set by the tenant interceptor when the row is inserted.</summary>
    public Guid TenantId { get; private set; }

    public Guid AdjustmentId { get; private set; }

    public int LineNo { get; private set; }

    public Guid ItemId { get; private set; }

    public string Sku { get; private set; }

    public string ItemName { get; private set; }

    public AdjustmentEntryType EntryType { get; private set; }

    /// <summary>Always positive; <see cref="EntryType"/> says which way the stock moved.</summary>
    public decimal Quantity { get; private set; }

    /// <summary>The quantity as the ledger and the balance see it: negative for a negative adjustment.</summary>
    public decimal SignedQuantity => Signed(EntryType, Quantity);

    public static decimal Signed(AdjustmentEntryType entryType, decimal quantity) =>
        entryType == AdjustmentEntryType.NegativeAdjustment ? -quantity : quantity;

    public LedgerEntryType LedgerEntryType => EntryType == AdjustmentEntryType.NegativeAdjustment
        ? LedgerEntryType.NegativeAdjustment
        : LedgerEntryType.PositiveAdjustment;
}
