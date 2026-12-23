namespace MiniErp.Inventory.Receipts;

// Request and response shapes of /api/inventory/receipts. Nullable request fields let validation
// report a missing value as a field error instead of a deserialisation failure.

internal sealed record PostReceiptRequest(Guid? WarehouseId, IReadOnlyList<PostReceiptLineRequest>? Lines);

internal sealed record PostReceiptLineRequest(Guid? ItemId, decimal? Quantity);

internal sealed record ReceiptLineResponse(int LineNo, Guid ItemId, string Sku, string ItemName, decimal Quantity);

internal sealed record ReceiptResponse(
    Guid Id,
    string No,
    Guid WarehouseId,
    DateTimeOffset PostedAt,
    string PostedBy,
    IReadOnlyList<ReceiptLineResponse> Lines)
{
    public static ReceiptResponse From(PostedReceipt receipt) => new(
        receipt.Id,
        receipt.No,
        receipt.WarehouseId,
        receipt.PostedAt,
        receipt.PostedBy,
        receipt.Lines
            .OrderBy(line => line.LineNo)
            .Select(line => new ReceiptLineResponse(line.LineNo, line.ItemId, line.Sku, line.ItemName, line.Quantity))
            .ToList());
}
