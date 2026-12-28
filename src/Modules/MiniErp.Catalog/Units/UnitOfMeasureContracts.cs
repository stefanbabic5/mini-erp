using System.Text.RegularExpressions;

namespace MiniErp.Catalog.Units;

// Request and response shapes of /api/catalog/units-of-measure. Nullable request fields let validation report a
// missing value as a field error instead of a deserialisation failure.

internal sealed record CreateUnitOfMeasureRequest(string? Code, string? OfficialCode);

// The code is fixed once created (it is not part of an update).
internal sealed record UpdateUnitOfMeasureRequest(string? OfficialCode);

internal sealed record UnitOfMeasureResponse(Guid Id, string Code, string OfficialCode, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt)
{
    public static UnitOfMeasureResponse From(UnitOfMeasure unit) => new(unit.Id, unit.Code, unit.OfficialCode, unit.CreatedAt, unit.UpdatedAt);
}

internal sealed record UnitOfMeasurePage(IReadOnlyList<UnitOfMeasureResponse> UnitsOfMeasure, int Skip, int Take, int Total);

/// <summary>Field rules for units of measure. Errors are keyed by field name for a 400 validation problem.</summary>
internal static partial class UnitOfMeasureValidation
{
    public static Dictionary<string, string[]> Validate(CreateUnitOfMeasureRequest request)
    {
        var errors = Validate(new UpdateUnitOfMeasureRequest(request.OfficialCode));

        // Stored and printed as it is written, not in upper case like other codes: "kom", "kg", "m²".
        var code = request.Code?.Trim();
        if (string.IsNullOrEmpty(code) || code.Length > UnitOfMeasure.MaxCodeLength || code.Any(char.IsControl))
        {
            errors["code"] = [$"Code is required, at most {UnitOfMeasure.MaxCodeLength} characters."];
        }

        return errors;
    }

    public static Dictionary<string, string[]> Validate(UpdateUnitOfMeasureRequest request)
    {
        var errors = new Dictionary<string, string[]>();
        if (request.OfficialCode is null || !OfficialCodePattern().IsMatch(request.OfficialCode.Trim()))
        {
            errors["officialCode"] = ["Official code must be a code of UN/ECE Recommendation 20 like H87 (piece) or KGM (kilogram): 2 or 3 letters A-Z or digits (BR-25)."];
        }

        return errors;
    }

    [GeneratedRegex(@"^[0-9A-Z]{2,3}\z")]
    private static partial Regex OfficialCodePattern();
}
