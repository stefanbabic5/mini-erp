namespace MiniErp.Sales.Shipments;

// Request and response shapes of a shipment. Nullable request fields let validation report a missing value
// as a field error instead of a deserialisation failure.

/// <summary>Only what is listed is shipped; there is no "ship everything" (a posted shipment cannot be changed).</summary>
internal sealed record PostShipmentRequest(IReadOnlyList<PostShipmentLineRequest?>? Lines);

internal sealed record PostShipmentLineRequest(Guid? SalesOrderLineId, decimal? Quantity);

internal sealed record ShipmentLineResponse(
    int LineNo, Guid SalesOrderLineId, Guid ItemId, string Sku, string ItemName, decimal Quantity, decimal QuantityReversed);

internal sealed record ShipmentResponse(
    Guid Id,
    string No,
    Guid SalesOrderId,
    string SalesOrderNo,
    Guid CustomerId,
    string CustomerName,
    string CustomerTaxId,
    string CustomerAddress,
    string CustomerPostalCode,
    string CustomerCity,
    Guid WarehouseId,
    DateTimeOffset PostedAt,
    string PostedBy,
    IReadOnlyList<ShipmentLineResponse> Lines)
{
    /// <summary>The shipment must be read together with its lines.</summary>
    /// <param name="shipment">The posted shipment.</param>
    /// <param name="reversed">What came back of it, by the id of its line (<see cref="ReversedQuantities"/>).</param>
    public static ShipmentResponse From(PostedShipment shipment, IReadOnlyDictionary<Guid, decimal> reversed) => new(
        shipment.Id,
        shipment.No,
        shipment.SalesOrderId,
        shipment.SalesOrderNo,
        shipment.CustomerId,
        shipment.CustomerName,
        shipment.CustomerTaxId,
        shipment.CustomerAddress,
        shipment.CustomerPostalCode,
        shipment.CustomerCity,
        shipment.WarehouseId,
        shipment.PostedAt,
        shipment.PostedBy,
        shipment.Lines
            .OrderBy(line => line.LineNo)
            .Select(line => new ShipmentLineResponse(line.LineNo, line.SalesOrderLineId, line.ItemId, line.Sku, line.ItemName, line.Quantity, reversed.GetValueOrDefault(line.Id)))
            .ToList());
}
