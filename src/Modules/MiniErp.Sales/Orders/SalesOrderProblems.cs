using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using MiniErp.Inventory.Contracts;
using MiniErp.Platform.Http;

namespace MiniErp.Sales.Orders;

/// <summary>Answers shared by the endpoints that change an existing order.</summary>
internal static class SalesOrderProblems
{
    /// <summary>Null when If-Match carries the order's current version; otherwise the 428 or 412 answer.</summary>
    public static ProblemHttpResult? CheckVersion(HttpRequest httpRequest, SalesOrder order)
    {
        if (!ConcurrencyHeaders.TryReadIfMatch(httpRequest, out var expectedVersion, out var problem))
        {
            return problem;
        }

        return order.Version == expectedVersion ? null : ConcurrencyHeaders.PreconditionFailed();
    }

    /// <summary>
    /// Null when If-Match carries the order's current version and the order is still a draft: only a draft
    /// can be changed or released (BR-07). Otherwise the 428, 412 or 409 answer.
    /// </summary>
    public static ProblemHttpResult? CheckDraft(HttpRequest httpRequest, SalesOrder order)
    {
        if (CheckVersion(httpRequest, order) is { } versionProblem)
        {
            return versionProblem;
        }

        return order.Status == SalesOrderStatus.Draft
            ? null
            : Conflict("sales.order_not_draft", "The order is not a draft.", $"The order is {order.Status}; only a draft can be released or get another date or other lines (BR-07).");
    }

    /// <summary>A 409 with a stable <c>code</c>. Each means that nothing was changed.</summary>
    public static ProblemHttpResult Conflict(string code, string title, string detail) =>
        TypedResults.Problem(
            statusCode: StatusCodes.Status409Conflict,
            title: title,
            detail: $"{detail} Nothing was changed.",
            extensions: new Dictionary<string, object?> { ["code"] = code });

    /// <summary>
    /// The release needs more than is available (BR-02). The same code and shape as Inventory's own answer
    /// for a document that lacks stock (ADR-0008).
    /// </summary>
    public static ProblemHttpResult InsufficientStock(IReadOnlyList<StockReservationShortage> shortages) =>
        TypedResults.Problem(
            statusCode: StatusCodes.Status409Conflict,
            title: "Not enough stock.",
            detail: "An order is released only when all of its lines can be reserved (BR-02). Nothing was reserved.",
            extensions: new Dictionary<string, object?>
            {
                ["code"] = "inventory.insufficient_stock",
                ["lines"] = shortages
                    .Select(shortage => new { itemId = shortage.ItemId, available = shortage.Available, requested = shortage.Requested })
                    .ToList(),
            });

    /// <summary>The same code as Inventory's own answer when a balance would not fit its column.</summary>
    public static ProblemHttpResult StockOutOfRange() =>
        Conflict("inventory.quantity_out_of_range", "The stock of an item would exceed the largest quantity that can be stored.", "The goods cannot be taken back into this stock.");

    /// <summary>Every attempt met a concurrent change of the same stock (ADR-0008).</summary>
    public static ProblemHttpResult ConcurrentStockUpdate() =>
        Conflict("inventory.concurrent_update", "The stock was changed by others at the same time.", "Repeat the request.");
}
