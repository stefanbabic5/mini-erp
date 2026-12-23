using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;

namespace MiniErp.Inventory.Ledger;

/// <summary>
/// The 409 answers of documents that post stock. Each has a stable <c>code</c>, and each means that
/// nothing was posted.
/// </summary>
internal static class StockProblems
{
    /// <summary>A new balance would not fit numeric(18,3).</summary>
    public static ProblemHttpResult QuantityOutOfRange() =>
        TypedResults.Problem(
            statusCode: StatusCodes.Status409Conflict,
            title: "The stock of an item would exceed the largest quantity that can be stored.",
            detail: $"No balance can exceed {StockQuantity.MaxText}. Nothing was posted.",
            extensions: new Dictionary<string, object?> { ["code"] = "inventory.quantity_out_of_range" });

    /// <summary>Every attempt of <see cref="StockWriteRetry"/> met a concurrent change (ADR-0008).</summary>
    public static ProblemHttpResult ConcurrentUpdate() =>
        TypedResults.Problem(
            statusCode: StatusCodes.Status409Conflict,
            title: "The stock was changed by other postings at the same time.",
            detail: "Nothing was posted. Repeat the request.",
            extensions: new Dictionary<string, object?> { ["code"] = "inventory.concurrent_update" });

    /// <summary>
    /// The warehouse is blocked and takes no new business (BR-17). 409, not 400: the warehouse exists,
    /// and the same request posts once it is unblocked (D2-28).
    /// </summary>
    public static ProblemHttpResult WarehouseBlocked() =>
        TypedResults.Problem(
            statusCode: StatusCodes.Status409Conflict,
            title: "The warehouse is blocked.",
            detail: "A blocked warehouse takes no new stock receipts or sales orders (BR-17). Nothing was posted.",
            extensions: new Dictionary<string, object?> { ["code"] = "inventory.warehouse_blocked" });

    /// <summary>
    /// An item would lose more than its available quantity (BR-03). 409, not 400: the request is valid,
    /// but the stock does not allow it now (D2-25). The code is the one ADR-0008 names for stock
    /// reservation too. <paramref name="shortages"/> is empty when only the database's check found it.
    /// </summary>
    public static ProblemHttpResult InsufficientStock(IReadOnlyList<StockShortage> shortages) =>
        TypedResults.Problem(
            statusCode: StatusCodes.Status409Conflict,
            title: "Not enough stock.",
            detail: "An item cannot lose more than its available quantity (BR-03). Nothing was posted.",
            extensions: new Dictionary<string, object?>
            {
                ["code"] = "inventory.insufficient_stock",
                ["lines"] = shortages
                    .Select(shortage => new { itemId = shortage.ItemId, available = shortage.Available, requested = shortage.Requested })
                    .ToList(),
            });
}
