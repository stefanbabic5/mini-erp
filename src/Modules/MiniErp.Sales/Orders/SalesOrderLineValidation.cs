using System.Globalization;

namespace MiniErp.Sales.Orders;

/// <summary>Field rules for an order line. Errors are keyed by field name for a 400 validation problem.</summary>
internal static class SalesOrderLineValidation
{
    // What the columns hold: numeric(18,3) and numeric(18,2).
    private const decimal MaxQuantity = 999_999_999_999_999.999m;
    private const decimal MaxUnitPrice = 9_999_999_999_999_999.99m;

    /// <summary>The unit price is optional: without it the line gets the item's price.</summary>
    public static Dictionary<string, string[]> Validate(AddSalesOrderLineRequest request)
    {
        var errors = new Dictionary<string, string[]>();
        if (request.ItemId is null || request.ItemId == Guid.Empty)
        {
            errors["itemId"] = ["Item is required."];
        }

        ValidateQuantity(request.Quantity, errors);
        if (request.UnitPrice is not null)
        {
            ValidateUnitPrice(request.UnitPrice.Value, errors);
        }

        return errors;
    }

    public static Dictionary<string, string[]> Validate(UpdateSalesOrderLineRequest request)
    {
        var errors = new Dictionary<string, string[]>();
        ValidateQuantity(request.Quantity, errors);
        if (request.UnitPrice is null)
        {
            errors["unitPrice"] = ["Unit price is required."];
        }
        else
        {
            ValidateUnitPrice(request.UnitPrice.Value, errors);
        }

        return errors;
    }

    /// <summary>The error for a quantity, ordered or shipped, or null when it is valid.</summary>
    public static string? QuantityError(decimal? quantity)
    {
        if (quantity is null)
        {
            return "Quantity is required.";
        }

        if (quantity <= 0)
        {
            return "Quantity must be greater than zero.";
        }

        if (quantity > MaxQuantity)
        {
            return $"Quantity must be at most {MaxQuantity.ToString(CultureInfo.InvariantCulture)}.";
        }

        return decimal.Round(quantity.Value, 3) == quantity.Value ? null : "Quantity has at most 3 decimals.";
    }

    private static void ValidateQuantity(decimal? quantity, Dictionary<string, string[]> errors)
    {
        if (QuantityError(quantity) is { } error)
        {
            errors["quantity"] = [error];
        }
    }

    private static void ValidateUnitPrice(decimal unitPrice, Dictionary<string, string[]> errors)
    {
        if (unitPrice < 0)
        {
            errors["unitPrice"] = ["Unit price must be zero or positive."];
        }
        else if (unitPrice > MaxUnitPrice)
        {
            errors["unitPrice"] = [$"Unit price must be at most {MaxUnitPrice.ToString(CultureInfo.InvariantCulture)}."];
        }
        else if (decimal.Round(unitPrice, 2) != unitPrice)
        {
            errors["unitPrice"] = ["Unit price has at most 2 decimals (BR-10)."];
        }
    }
}
