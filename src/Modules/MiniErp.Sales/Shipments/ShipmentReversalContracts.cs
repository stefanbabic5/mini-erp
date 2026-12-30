namespace MiniErp.Sales.Shipments;

// Request and response shapes of a shipment reversal. Nullable request fields let validation report a missing value
// as a field error instead of a deserialisation failure.

/// <summary>Only what is listed comes back; the lines are named by their number on the shipment.</summary>
internal sealed record PostShipmentReversalRequest(string? Reason, IReadOnlyList<PostShipmentReversalLineRequest?>? Lines);

internal sealed record PostShipmentReversalLineRequest(int? ShipmentLineNo, decimal? Quantity);

internal sealed record ShipmentReversalLineResponse(
    int LineNo, int ShipmentLineNo, Guid SalesOrderLineId, Guid ItemId, string Sku, string ItemName, decimal Quantity);

internal sealed record ShipmentReversalResponse(
    Guid Id,
    string No,
    Guid ShipmentId,
    string ShipmentNo,
    Guid SalesOrderId,
    string SalesOrderNo,
    Guid WarehouseId,
    string Reason,
    DateTimeOffset PostedAt,
    string PostedBy,
    IReadOnlyList<ShipmentReversalLineResponse> Lines)
{
    /// <summary>The reversal must be read together with its lines.</summary>
    public static ShipmentReversalResponse From(PostedShipmentReversal reversal) => new(
        reversal.Id,
        reversal.No,
        reversal.ShipmentId,
        reversal.ShipmentNo,
        reversal.SalesOrderId,
        reversal.SalesOrderNo,
        reversal.WarehouseId,
        reversal.Reason,
        reversal.PostedAt,
        reversal.PostedBy,
        reversal.Lines
            .OrderBy(line => line.LineNo)
            .Select(line => new ShipmentReversalLineResponse(
                line.LineNo, line.ShipmentLineNo, line.SalesOrderLineId, line.ItemId, line.Sku, line.ItemName, line.Quantity))
            .ToList());
}
