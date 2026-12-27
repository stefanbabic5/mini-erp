using System.Text.RegularExpressions;

namespace MiniErp.Sales.Payments;

// Request and response shapes of /api/sales/payment-terms. Nullable request fields let validation report a
// missing value as a field error instead of a deserialisation failure.

internal sealed record CreatePaymentTermsRequest(string? Code, string? Name, int? DueDays);

// The code is fixed once created (it is not part of an update).
internal sealed record UpdatePaymentTermsRequest(string? Name, int? DueDays);

internal sealed record PaymentTermsResponse(
    Guid Id, string Code, string Name, int DueDays, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt)
{
    public static PaymentTermsResponse From(PaymentTerms terms) => new(
        terms.Id,
        terms.Code,
        terms.Name,
        terms.DueDays,
        terms.CreatedAt,
        terms.UpdatedAt);
}

internal sealed record PaymentTermsPage(IReadOnlyList<PaymentTermsResponse> PaymentTerms, int Skip, int Take, int Total);

/// <summary>Field rules for payment terms. Errors are keyed by field name for a 400 validation problem.</summary>
internal static partial class PaymentTermsValidation
{
    public static Dictionary<string, string[]> Validate(CreatePaymentTermsRequest request)
    {
        var errors = Validate(new UpdatePaymentTermsRequest(request.Name, request.DueDays));

        // Checked before upper-casing, which turns some other letters into A-Z (see WarehouseValidation).
        var code = request.Code?.Trim();
        if (string.IsNullOrEmpty(code))
        {
            errors["code"] = ["Code is required."];
        }
        else if (code.Length > PaymentTerms.MaxCodeLength || !CodePattern().IsMatch(code))
        {
            errors["code"] = [$"Code must be at most {PaymentTerms.MaxCodeLength} characters: letters A-Z and digits 0-9 (stored in upper case)."];
        }

        return errors;
    }

    public static Dictionary<string, string[]> Validate(UpdatePaymentTermsRequest request)
    {
        var errors = new Dictionary<string, string[]>();

        if (string.IsNullOrWhiteSpace(request.Name))
        {
            errors["name"] = ["Name is required."];
        }
        else if (request.Name.Trim().Length > PaymentTerms.MaxNameLength)
        {
            errors["name"] = [$"Name must be at most {PaymentTerms.MaxNameLength} characters."];
        }

        if (request.DueDays is null or < 0 or > PaymentTerms.MaxDueDays)
        {
            errors["dueDays"] = [$"Due days are required, from 0 to {PaymentTerms.MaxDueDays}."];
        }

        return errors;
    }

    [GeneratedRegex(@"^[A-Za-z0-9]+\z")]
    private static partial Regex CodePattern();
}
