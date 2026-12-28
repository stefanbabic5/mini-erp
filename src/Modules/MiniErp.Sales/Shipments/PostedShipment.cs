using MiniErp.Platform.Database;
using MiniErp.Sales.Orders;

namespace MiniErp.Sales.Shipments;

/// <summary>
/// A posted shipment: what left the warehouse for a sales order. Immutable once posted (BR-06), so it keeps
/// its own copy of the customer and the items (BR-08) and does not depend on the order's row, which can
/// change. Inventory writes one ledger entry per line. BC: Posted Sales Shipment.
/// </summary>
internal sealed class PostedShipment : ITenantOwned
{
    public const int MaxNoLength = 20;
    public const int MaxPostedByLength = 255; // Keycloak allows user names up to 255 characters

    private readonly List<PostedShipmentLine> _lines = [];

    // For EF Core, which materialises rows through this constructor and private setters.
    private PostedShipment()
    {
        No = string.Empty;
        SalesOrderNo = string.Empty;
        CustomerName = string.Empty;
        CustomerTaxId = string.Empty;
        CustomerAddress = string.Empty;
        CustomerPostalCode = string.Empty;
        CustomerCity = string.Empty;
        PostedBy = string.Empty;
    }

    public PostedShipment(string no, SalesOrder order, DateTimeOffset postedAt, string postedBy)
    {
        Id = Guid.CreateVersion7();
        No = no;
        SalesOrderId = order.Id;
        SalesOrderNo = order.No;
        CustomerId = order.CustomerId;
        CustomerName = order.CustomerName;
        CustomerTaxId = order.CustomerTaxId;
        CustomerAddress = order.CustomerAddress;
        CustomerPostalCode = order.CustomerPostalCode;
        CustomerCity = order.CustomerCity;
        WarehouseId = order.WarehouseId;
        PostedAt = postedAt;
        PostedBy = postedBy;
    }

    public Guid Id { get; private set; }

    /// <summary>Set by the tenant interceptor when the row is inserted.</summary>
    public Guid TenantId { get; private set; }

    /// <summary>Number from the tenant's SHIP series, e.g. SHIP-00001.</summary>
    public string No { get; private set; }

    public Guid SalesOrderId { get; private set; }

    public string SalesOrderNo { get; private set; }

    public Guid CustomerId { get; private set; }

    public string CustomerName { get; private set; }

    public string CustomerTaxId { get; private set; }

    public string CustomerAddress { get; private set; }

    public string CustomerPostalCode { get; private set; }

    public string CustomerCity { get; private set; }

    /// <summary>The warehouse the goods left. It lives in Inventory.</summary>
    public Guid WarehouseId { get; private set; }

    public DateTimeOffset PostedAt { get; private set; }

    /// <summary>User name from the access token of the user who posted the shipment.</summary>
    public string PostedBy { get; private set; }

    public IReadOnlyList<PostedShipmentLine> Lines => _lines;

    public void AddLine(SalesOrderLine orderLine, decimal quantity) =>
        _lines.Add(new PostedShipmentLine(Id, _lines.Count + 1, orderLine, quantity));
}

/// <summary>One line of a posted shipment: the item, with a copy of its SKU and name (BR-08), and how much of it left.</summary>
internal sealed class PostedShipmentLine : ITenantOwned
{
    // For EF Core, which materialises rows through this constructor and private setters.
    private PostedShipmentLine()
    {
        Sku = string.Empty;
        ItemName = string.Empty;
    }

    public PostedShipmentLine(Guid shipmentId, int lineNo, SalesOrderLine orderLine, decimal quantity)
    {
        Id = Guid.CreateVersion7();
        ShipmentId = shipmentId;
        LineNo = lineNo;
        SalesOrderLineId = orderLine.Id;
        ItemId = orderLine.ItemId;
        Sku = orderLine.Sku;
        ItemName = orderLine.ItemName;
        Quantity = quantity;
    }

    public Guid Id { get; private set; }

    /// <summary>Set by the tenant interceptor when the row is inserted.</summary>
    public Guid TenantId { get; private set; }

    public Guid ShipmentId { get; private set; }

    public int LineNo { get; private set; }

    public Guid SalesOrderLineId { get; private set; }

    public Guid ItemId { get; private set; }

    public string Sku { get; private set; }

    public string ItemName { get; private set; }

    /// <summary>Always positive; the ledger entry of the line has the opposite sign.</summary>
    public decimal Quantity { get; private set; }
}
