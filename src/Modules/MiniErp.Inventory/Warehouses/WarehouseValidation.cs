using System.Text.RegularExpressions;

namespace MiniErp.Inventory.Warehouses;

/// <summary>Field rules for warehouses. Errors are keyed by field name for a 400 validation problem.</summary>
internal static partial class WarehouseValidation
{
    public static Dictionary<string, string[]> Validate(CreateWarehouseRequest request)
    {
        var errors = ValidateName(request.Name);

        // Checked before upper-casing: ToUpperInvariant turns some non-ASCII letters into ASCII
        // ones (the long s "ſ" becomes "S"), which must not slip through as a valid code.
        if (string.IsNullOrEmpty(request.Code))
        {
            errors["code"] = ["Code is required."];
        }
        else if (request.Code.Length > Warehouse.MaxCodeLength || !CodePattern().IsMatch(request.Code))
        {
            errors["code"] = [$"Code must be at most {Warehouse.MaxCodeLength} characters: letters A-Z and digits 0-9 (stored in upper case)."];
        }

        return errors;
    }

    public static Dictionary<string, string[]> Validate(UpdateWarehouseRequest request) => ValidateName(request.Name);

    private static Dictionary<string, string[]> ValidateName(string? name)
    {
        var errors = new Dictionary<string, string[]>();

        if (string.IsNullOrWhiteSpace(name))
        {
            errors["name"] = ["Name is required."];
        }
        else if (name.Trim().Length > Warehouse.MaxNameLength)
        {
            errors["name"] = [$"Name must be at most {Warehouse.MaxNameLength} characters."];
        }

        return errors;
    }

    [GeneratedRegex("^[A-Za-z0-9]+$")]
    private static partial Regex CodePattern();
}
