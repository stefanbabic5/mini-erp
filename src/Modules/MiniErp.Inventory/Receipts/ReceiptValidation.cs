using System.Globalization;
using Microsoft.EntityFrameworkCore;
using MiniErp.Catalog.Contracts;

namespace MiniErp.Inventory.Receipts;

/// <summary>
/// Rules for a stock receipt. Errors are keyed by field name (<c>lines[2].quantity</c>) for a 400
/// validation problem. An unknown id and another tenant's id give the same error, so nothing is
/// revealed about other tenants (D2-14, BR-13).
/// </summary>
internal static class ReceiptValidation
{
    public const int MaxLines = 100;
    /// <summary>The largest quantity a ledger entry or balance column (numeric(18,3)) can hold.</summary>
    public const decimal MaxQuantity = 999_999_999_999_999.999m;

    /// <summary>The maximum as clients read it, the same on every server culture (a dot, no separators).</summary>
    public static readonly string MaxQuantityText = MaxQuantity.ToString(CultureInfo.InvariantCulture);

    /// <summary>Shape of the request: required fields, quantities, number of lines.</summary>
    public static Dictionary<string, string[]> ValidateShape(PostReceiptRequest request)
    {
        var errors = new Dictionary<string, string[]>();

        if (request.WarehouseId is null || request.WarehouseId == Guid.Empty)
        {
            errors["warehouseId"] = ["Warehouse is required."];
        }

        if (request.Lines is null || request.Lines.Count == 0)
        {
            errors["lines"] = ["A receipt needs at least one line."];
            return errors;
        }

        if (request.Lines.Count > MaxLines)
        {
            errors["lines"] = [$"A receipt has at most {MaxLines} lines."];
            return errors;
        }

        for (var i = 0; i < request.Lines.Count; i++)
        {
            var line = request.Lines[i];

            if (line.ItemId is null || line.ItemId == Guid.Empty)
            {
                errors[$"lines[{i}].itemId"] = ["Item is required."];
            }

            if (line.Quantity is null)
            {
                errors[$"lines[{i}].quantity"] = ["Quantity is required."];
            }
            else if (line.Quantity <= 0)
            {
                errors[$"lines[{i}].quantity"] = ["Quantity must be greater than zero."];
            }
            else if (line.Quantity > MaxQuantity)
            {
                errors[$"lines[{i}].quantity"] = [$"Quantity must be at most {MaxQuantityText}."];
            }
            else if (decimal.Round(line.Quantity.Value, 3) != line.Quantity.Value)
            {
                errors[$"lines[{i}].quantity"] = ["Quantity has at most 3 decimals."];
            }
        }

        // Lines of the same item are summed into one balance, so their total must fit too.
        if (errors.Count == 0
            && request.Lines.GroupBy(line => line.ItemId).Any(item => item.Sum(line => line.Quantity!.Value) > MaxQuantity))
        {
            errors["lines"] = [$"The lines of one item add up to more than {MaxQuantityText}."];
        }

        return errors;
    }

    /// <summary>The warehouse and every item must exist in the current tenant.</summary>
    public static async Task<Dictionary<string, string[]>> ValidateReferencesAsync(
        PostReceiptRequest request,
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
