namespace MiniErp.Inventory.Adjustments;

// Request and response shapes of /api/inventory/adjustments. Nullable request fields let validation
// report a missing value as a field error instead of a deserialisation failure.

internal sealed record PostAdjustmentRequest(Guid? WarehouseId, string? Reason, IReadOnlyList<PostAdjustmentLineRequest>? Lines);

internal sealed record PostAdjustmentLineRequest(Guid? ItemId, AdjustmentEntryType? EntryType, decimal? Quantity);

internal sealed record AdjustmentLineResponse(
    int LineNo, Guid ItemId, string Sku, string ItemName, AdjustmentEntryType EntryType, decimal Quantity);

internal sealed record AdjustmentResponse(
    Guid Id,
    string No,
    Guid WarehouseId,
    string Reason,
    DateTimeOffset PostedAt,
    string PostedBy,
    IReadOnlyList<AdjustmentLineResponse> Lines)
{
    public static AdjustmentResponse From(PostedAdjustment adjustment) => new(
        adjustment.Id,
        adjustment.No,
        adjustment.WarehouseId,
        adjustment.Reason,
        adjustment.PostedAt,
        adjustment.PostedBy,
        adjustment.Lines
            .OrderBy(line => line.LineNo)
            .Select(line => new AdjustmentLineResponse(line.LineNo, line.ItemId, line.Sku, line.ItemName, line.EntryType, line.Quantity))
            .ToList());
}
