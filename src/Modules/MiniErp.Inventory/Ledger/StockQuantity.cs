using System.Globalization;

namespace MiniErp.Inventory.Ledger;

/// <summary>
/// The rules for a quantity on a stock document line: greater than zero, at most three decimals
/// (D2-08), and small enough for the ledger and balance columns (numeric(18,3)).
/// </summary>
internal static class StockQuantity
{
    /// <summary>The largest quantity a ledger entry or balance column (numeric(18,3)) can hold.</summary>
    public const decimal Max = 999_999_999_999_999.999m;

    /// <summary>The maximum as clients read it, the same on every server culture (a dot, no separators).</summary>
    public static readonly string MaxText = Max.ToString(CultureInfo.InvariantCulture);

    /// <summary>The error for a line's quantity, or null when it is valid.</summary>
    public static string? Validate(decimal? quantity)
    {
        if (quantity is null)
        {
            return "Quantity is required.";
        }

        if (quantity <= 0)
        {
            return "Quantity must be greater than zero.";
        }

        if (quantity > Max)
        {
            return $"Quantity must be at most {MaxText}.";
        }

        if (decimal.Round(quantity.Value, 3) != quantity.Value)
        {
            return "Quantity has at most 3 decimals.";
        }

        return null;
    }
}
