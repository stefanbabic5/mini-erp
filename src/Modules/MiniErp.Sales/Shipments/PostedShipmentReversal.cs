using MiniErp.Platform.Database;

namespace MiniErp.Sales.Shipments;

/// <summary>
/// Goods of a posted shipment that came back to the warehouse, all of them or a part (BR-35, ADR-0027). Immutable once
/// posted (BR-06), like the shipment, so the customer is read there and not copied. Inventory writes one ledger entry per
/// line. BC: Undo Shipment, which always takes back a whole line; a part comes back with a Sales Return Order there.
/// </summary>
internal sealed class PostedShipmentReversal : ITenantOwned
{
    public const int MaxNoLength = 20;
    public const int MaxReasonLength = 200;

    private readonly List<PostedShipmentReversalLine> _lines = [];

    // For EF Core, which materialises rows through this constructor and private setters.
    private PostedShipmentReversal()
    {
        No = string.Empty;
        ShipmentNo = string.Empty;
        SalesOrderNo = string.Empty;
        Reason = string.Empty;
        PostedBy = string.Empty;
    }

    /// <param name="shipment">Read together with its lines.</param>
    /// <param name="quantities">What comes back, by the number of the shipment's line. The caller has checked it (BR-35).</param>
    public PostedShipmentReversal(
        string no, PostedShipment shipment, IReadOnlyDictionary<int, decimal> quantities, string reason, DateTimeOffset postedAt, string postedBy)
    {
        Id = Guid.CreateVersion7();
        No = no;
        ShipmentId = shipment.Id;
        ShipmentNo = shipment.No;
        SalesOrderId = shipment.SalesOrderId;
        SalesOrderNo = shipment.SalesOrderNo;
        WarehouseId = shipment.WarehouseId;
        Reason = reason;
        PostedAt = postedAt;
        PostedBy = postedBy;
        foreach (var line in shipment.Lines.Where(line => quantities.ContainsKey(line.LineNo)).OrderBy(line => line.LineNo))
        {
            _lines.Add(new PostedShipmentReversalLine(Id, _lines.Count + 1, line, quantities[line.LineNo]));
        }
    }

    public Guid Id { get; private set; }

    /// <summary>Set by the tenant interceptor when the row is inserted.</summary>
    public Guid TenantId { get; private set; }

    /// <summary>Number from the tenant's SHIPR series, e.g. SHIPR-00001.</summary>
    public string No { get; private set; }

    public Guid ShipmentId { get; private set; }

    public string ShipmentNo { get; private set; }

    public Guid SalesOrderId { get; private set; }

    public string SalesOrderNo { get; private set; }

    /// <summary>The warehouse the goods left and came back to. It lives in Inventory.</summary>
    public Guid WarehouseId { get; private set; }

    /// <summary>Why the goods are back.</summary>
    public string Reason { get; private set; }

    public DateTimeOffset PostedAt { get; private set; }

    /// <summary>User name from the access token of the user who posted the reversal.</summary>
    public string PostedBy { get; private set; }

    public IReadOnlyList<PostedShipmentReversalLine> Lines => _lines;
}

/// <summary>How much of one line of the shipment came back, with the line's copy of the item (BR-08).</summary>
internal sealed class PostedShipmentReversalLine : ITenantOwned
{
    // For EF Core, which materialises rows through this constructor and private setters.
    private PostedShipmentReversalLine()
    {
        Sku = string.Empty;
        ItemName = string.Empty;
    }

    public PostedShipmentReversalLine(Guid reversalId, int lineNo, PostedShipmentLine shipmentLine, decimal quantity)
    {
        Id = Guid.CreateVersion7();
        ReversalId = reversalId;
        LineNo = lineNo;
        ShipmentLineId = shipmentLine.Id;
        ShipmentLineNo = shipmentLine.LineNo;
        SalesOrderLineId = shipmentLine.SalesOrderLineId;
        ItemId = shipmentLine.ItemId;
        Sku = shipmentLine.Sku;
        ItemName = shipmentLine.ItemName;
        Quantity = quantity;
    }

    public Guid Id { get; private set; }

    /// <summary>Set by the tenant interceptor when the row is inserted.</summary>
    public Guid TenantId { get; private set; }

    public Guid ReversalId { get; private set; }

    public int LineNo { get; private set; }

    public Guid ShipmentLineId { get; private set; }

    public int ShipmentLineNo { get; private set; }

    public Guid SalesOrderLineId { get; private set; }

    public Guid ItemId { get; private set; }

    public string Sku { get; private set; }

    public string ItemName { get; private set; }

    /// <summary>Always positive, like the ledger entry of the line.</summary>
    public decimal Quantity { get; private set; }
}
