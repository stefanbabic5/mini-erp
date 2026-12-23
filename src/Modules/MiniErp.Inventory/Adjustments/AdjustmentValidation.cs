using Microsoft.EntityFrameworkCore;
using MiniErp.Catalog.Contracts;
using MiniErp.Inventory.Ledger;

namespace MiniErp.Inventory.Adjustments;

/// <summary>
/// Rules for a stock adjustment. Errors are keyed by field name (<c>lines[2].entryType</c>) for a 400
/// validation problem. An unknown id and another tenant's id give the same error, so nothing is
/// revealed about other tenants (D2-14, BR-13). Whether there is enough stock is decided later, from a
/// fresh read of the balances (BR-03).
/// </summary>
internal static class AdjustmentValidation
{
    public const int MaxLines = 100;

    /// <summary>Shape of the request: required fields, reason, entry types, quantities, number of lines.</summary>
    public static Dictionary<string, string[]> ValidateShape(PostAdjustmentRequest request)
    {
        var errors = new Dictionary<string, string[]>();

        if (request.WarehouseId is null || request.WarehouseId == Guid.Empty)
        {
            errors["warehouseId"] = ["Warehouse is required."];
        }

        var reason = request.Reason?.Trim();
        if (string.IsNullOrEmpty(reason))
        {
            errors["reason"] = ["A reason is required: why the stock is adjusted."];
        }
        else if (reason.Length > PostedAdjustment.MaxReasonLength)
        {
            errors["reason"] = [$"Reason has at most {PostedAdjustment.MaxReasonLength} characters."];
        }

        if (request.Lines is null || request.Lines.Count == 0)
        {
            errors["lines"] = ["An adjustment needs at least one line."];
            return errors;
        }

        if (request.Lines.Count > MaxLines)
        {
            errors["lines"] = [$"An adjustment has at most {MaxLines} lines."];
            return errors;
        }

        for (var i = 0; i < request.Lines.Count; i++)
        {
            var line = request.Lines[i];

            if (line.ItemId is null || line.ItemId == Guid.Empty)
            {
                errors[$"lines[{i}].itemId"] = ["Item is required."];
            }

            if (line.EntryType is null || !Enum.IsDefined(line.EntryType.Value))
            {
                errors[$"lines[{i}].entryType"] = ["Entry type is required: PositiveAdjustment or NegativeAdjustment."];
            }

            if (StockQuantity.Validate(line.Quantity) is { } quantityError)
            {
                errors[$"lines[{i}].quantity"] = [quantityError];
            }
        }

        // Positive lines of the same item are added to one balance, so their total must fit too.
        if (errors.Count == 0
            && request.Lines
                .Where(line => line.EntryType == AdjustmentEntryType.PositiveAdjustment)
                .GroupBy(line => line.ItemId)
                .Any(item => item.Sum(line => line.Quantity!.Value) > StockQuantity.Max))
        {
            errors["lines"] = [$"The positive lines of one item add up to more than {StockQuantity.MaxText}."];
        }

        return errors;
    }

    /// <summary>The warehouse and every item must exist in the current tenant.</summary>
    public static async Task<Dictionary<string, string[]>> ValidateReferencesAsync(
        PostAdjustmentRequest request,
        InventoryDbContext db,
        IReadOnlyDictionary<Guid, CatalogItem> items,
        CancellationToken cancellationToken)
    {
        var errors = new Dictionary<string, string[]>();

        // The tenant filter hides another tenant's warehouse, so it is "not found" like an unknown one.
        if (!await db.Warehouses.AnyAsync(w => w.Id == request.WarehouseId, cancellationToken))
        {
            errors["warehouseId"] = ["Warehouse not found."];
        }

        for (var i = 0; i < request.Lines!.Count; i++)
        {
            if (!items.ContainsKey(request.Lines[i].ItemId!.Value))
            {
                errors[$"lines[{i}].itemId"] = ["Item not found."];
            }
        }

        return errors;
    }
}
