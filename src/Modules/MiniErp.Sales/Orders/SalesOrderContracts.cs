namespace MiniErp.Sales.Orders;

// Request and response shapes of /api/sales/orders. Nullable request fields let validation report a
// missing value as a field error instead of a deserialisation failure.

/// <summary>Without an order date the order gets today's date in Belgrade (D2-36).</summary>
internal sealed record CreateSalesOrderRequest(Guid? CustomerId, Guid? WarehouseId, DateOnly? OrderDate);

internal sealed record UpdateSalesOrderRequest(DateOnly? OrderDate);

internal sealed record SalesOrderResponse(
    Guid Id,
    string No,
    Guid CustomerId,
    string CustomerName,
    string CustomerTaxId,
    string CustomerAddress,
    Guid WarehouseId,
    SalesOrderStatus Status,
    DateOnly OrderDate,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt)
{
    public static SalesOrderResponse From(SalesOrder order) => new(
        order.Id,
        order.No,
        order.CustomerId,
        order.CustomerName,
        order.CustomerTaxId,
        order.CustomerAddress,
        order.WarehouseId,
        order.Status,
        order.OrderDate,
        order.CreatedAt,
        order.UpdatedAt);
}

/// <summary>
/// One page of orders, newest first. <see cref="Next"/> is the cursor for the next page (the id of the
/// last order on this one), or null on the last page (D2-33).
/// </summary>
internal sealed record SalesOrderPage(IReadOnlyList<SalesOrderResponse> Orders, Guid? Next);
