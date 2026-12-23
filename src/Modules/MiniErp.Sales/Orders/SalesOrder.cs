using MiniErp.Platform.Database;
using MiniErp.Sales.Customers;

namespace MiniErp.Sales.Orders;

/// <summary>Where a sales order is in its life (specification §5).</summary>
internal enum SalesOrderStatus
{
    /// <summary>Lines can be added, changed and removed; nothing is reserved.</summary>
    Draft,
}

/// <summary>
/// A sales order: what a customer orders from one warehouse. BC: Sales Header (document type Order).
/// The customer's name, tax id and address are copied when the order is created, so later changes to
/// the customer do not change the order (BR-08).
/// </summary>
internal sealed class SalesOrder : ITenantOwned
{
    public const int MaxNoLength = 20;

    // For EF Core, which materialises rows through this constructor and private setters.
    private SalesOrder()
    {
        No = string.Empty;
        CustomerName = string.Empty;
        CustomerTaxId = string.Empty;
        CustomerAddress = string.Empty;
    }

    public SalesOrder(string no, Customer customer, Guid warehouseId, DateOnly orderDate)
    {
        Id = Guid.CreateVersion7();
        No = no;
        CustomerId = customer.Id;
        CustomerName = customer.Name;
        CustomerTaxId = customer.TaxId;
        CustomerAddress = customer.Address;
        WarehouseId = warehouseId;
        Status = SalesOrderStatus.Draft;
        OrderDate = orderDate;
        CreatedAt = UpdatedAt = DateTimeOffset.UtcNow;
    }

    /// <summary>UUIDv7: ordered by creation time, which the list's cursor relies on (D2-33).</summary>
    public Guid Id { get; private set; }

    /// <summary>Set by the tenant interceptor when the row is inserted.</summary>
    public Guid TenantId { get; private set; }

    /// <summary>Number from the tenant's SO series, e.g. SO-00001.</summary>
    public string No { get; private set; }

    public Guid CustomerId { get; private set; }

    public string CustomerName { get; private set; }

    public string CustomerTaxId { get; private set; }

    public string CustomerAddress { get; private set; }

    /// <summary>Each order has exactly one warehouse, set on the header (BR-16). It lives in Inventory.</summary>
    public Guid WarehouseId { get; private set; }

    public SalesOrderStatus Status { get; private set; }

    public DateOnly OrderDate { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    /// <summary>PostgreSQL's row version (xmin). Sent to clients as the ETag (ADR-0002).</summary>
    public uint Version { get; private set; }

    /// <summary>A draft's date can be changed, like Order Date on an open order in BC (D2-36).</summary>
    public void ChangeOrderDate(DateOnly orderDate)
    {
        OrderDate = orderDate;
        UpdatedAt = DateTimeOffset.UtcNow;
    }
}
