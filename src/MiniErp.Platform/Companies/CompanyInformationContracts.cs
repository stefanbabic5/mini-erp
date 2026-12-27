namespace MiniErp.Platform.Companies;

// Request and response shapes of /api/platform/company. Nullable request fields let validation report a
// missing value as a field error instead of a deserialisation failure.

internal sealed record CompanyInformationRequest(string? Name, string? TaxId, string? RegistrationNo, string? Address);

internal sealed record CompanyInformationResponse(
    string Name,
    string TaxId,
    string RegistrationNo,
    string Address,
    bool HasLogo,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt)
{
    public static CompanyInformationResponse From(CompanyInformation company) => new(
        company.Name,
        company.TaxId,
        company.RegistrationNo,
        company.Address,
        company.Logo is not null,
        company.CreatedAt,
        company.UpdatedAt);
}

/// <summary>Field rules for the company. Errors are keyed by field name for a 400 validation problem.</summary>
internal static class CompanyInformationValidation
{
    /// <summary>Validates and trims the request. The details are null when there are errors.</summary>
    public static (CompanyDetails? Details, Dictionary<string, string[]> Errors) Validate(CompanyInformationRequest request)
    {
        var errors = new Dictionary<string, string[]>();

        var name = request.Name?.Trim();
        if (string.IsNullOrEmpty(name))
        {
            errors["name"] = ["Name is required."];
        }
        else if (name.Length > CompanyInformation.MaxNameLength)
        {
            errors["name"] = [$"Name must be at most {CompanyInformation.MaxNameLength} characters."];
        }

        var taxId = request.TaxId?.Trim();
        if (!SerbianCompanyIds.IsValidTaxId(taxId))
        {
            errors["taxId"] = ["PIB must be 9 digits with a valid check digit (BR-15)."];
        }

        var registrationNo = request.RegistrationNo?.Trim();
        if (!SerbianCompanyIds.IsValidRegistrationNo(registrationNo))
        {
            errors["registrationNo"] = ["Registration number (matični broj) must be 8 digits (BR-15)."];
        }

        var address = request.Address?.Trim();
        if (string.IsNullOrEmpty(address))
        {
            errors["address"] = ["Address is required."];
        }
        else if (address.Length > CompanyInformation.MaxAddressLength)
        {
            errors["address"] = [$"Address must be at most {CompanyInformation.MaxAddressLength} characters."];
        }

        return errors.Count > 0
            ? (null, errors)
            : (new CompanyDetails(name!, taxId!, registrationNo!, address!), errors);
    }
}
