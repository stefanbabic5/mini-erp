using System.Text.RegularExpressions;

namespace MiniErp.Catalog.VatExemptions;

// Request and response shapes of /api/catalog/vat-exemption-reasons. Nullable request fields let validation report a
// missing value as a field error instead of a deserialisation failure.

internal sealed record CreateVatExemptionReasonRequest(string? Code, string? Category, string? TextSr, string? TextEn);

// The code is fixed once created (it is not part of an update).
internal sealed record UpdateVatExemptionReasonRequest(string? Category, string? TextSr, string? TextEn);

internal sealed record VatExemptionReasonResponse(
    Guid Id, string Code, string? Category, string TextSr, string TextEn, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt)
{
    public static VatExemptionReasonResponse From(VatExemptionReason reason) => new(
        reason.Id,
        reason.Code,
        reason.Category,
        reason.TextSr,
        reason.TextEn,
        reason.CreatedAt,
        reason.UpdatedAt);
}

internal sealed record VatExemptionReasonPage(IReadOnlyList<VatExemptionReasonResponse> VatExemptionReasons, int Skip, int Take, int Total);

/// <summary>Field rules for exemption reasons. Errors are keyed by field name for a 400 validation problem.</summary>
internal static partial class VatExemptionReasonValidation
{
    public static Dictionary<string, string[]> Validate(CreateVatExemptionReasonRequest request)
    {
        var errors = Validate(new UpdateVatExemptionReasonRequest(request.Category, request.TextSr, request.TextEn));

        // Stored as it is written, not in upper case like other codes: official codes have small letters, e.g. 25-2-3a.
        var code = request.Code?.Trim();
        if (string.IsNullOrEmpty(code) || code.Length > VatExemptionReason.MaxCodeLength || !CodePattern().IsMatch(code))
        {
            errors["code"] = [$"Code must be an official code like PDV-RS-25-2-3a, at most {VatExemptionReason.MaxCodeLength} characters (BR-23)."];
        }

        return errors;
    }

    public static Dictionary<string, string[]> Validate(UpdateVatExemptionReasonRequest request)
    {
        var errors = new Dictionary<string, string[]>();
        if (request.Category is null || !VatExemptionReason.Categories.Contains(request.Category))
        {
            errors["category"] = [$"Category must be an official VAT category without VAT: {string.Join(", ", VatExemptionReason.Categories)} (BR-23)."];
        }

        ValidateText("textSr", request.TextSr, errors);
        ValidateText("textEn", request.TextEn, errors);
        return errors;
    }

    private static void ValidateText(string field, string? text, Dictionary<string, string[]> errors)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Trim().Length > VatExemptionReason.MaxTextLength)
        {
            errors[field] = [$"The text for the invoice is required, at most {VatExemptionReason.MaxTextLength} characters."];
        }
    }

    [GeneratedRegex(@"^PDV-RS(-[0-9A-Za-z]+)+\z")]
    private static partial Regex CodePattern();
}
