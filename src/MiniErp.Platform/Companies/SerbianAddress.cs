using System.Diagnostics.CodeAnalysis;

namespace MiniErp.Platform.Companies;

/// <summary>
/// The parts of an address in Serbia (BR-22), checked for customers and for the tenant's own company: the street and
/// number, the postal code and the city. BC: Address, Post Code, City.
/// </summary>
public sealed record SerbianAddress(string Street, string PostalCode, string City)
{
    public const int MaxAddressLength = 200;
    public const int PostalCodeLength = 5;
    public const int MaxCityLength = 100;

    /// <summary>
    /// Validates and trims the parts. Null when one is wrong, with the errors added under the names of the request's
    /// fields.
    /// </summary>
    public static SerbianAddress? Validate(string? address, string? postalCode, string? city, Dictionary<string, string[]> errors)
    {
        address = address?.Trim();
        postalCode = postalCode?.Trim();
        city = city?.Trim();

        var addressValid = HasText(address, MaxAddressLength);
        if (!addressValid)
        {
            errors["address"] = [$"Address (street and number) is required, at most {MaxAddressLength} characters."];
        }

        var postalCodeValid = postalCode is { Length: PostalCodeLength } && postalCode.All(char.IsAsciiDigit);
        if (!postalCodeValid)
        {
            errors["postalCode"] = [$"Postal code must be {PostalCodeLength} digits (BR-22)."];
        }

        var cityValid = HasText(city, MaxCityLength);
        if (!cityValid)
        {
            errors["city"] = [$"City is required, at most {MaxCityLength} characters."];
        }

        return addressValid && postalCodeValid && cityValid ? new SerbianAddress(address!, postalCode!, city!) : null;
    }

    /// <summary>
    /// False for a record entered when the address was one text: it has no postal code and city until it is changed.
    /// </summary>
    public static bool IsComplete(string postalCode, string city) => postalCode.Length > 0 && city.Length > 0;

    private static bool HasText([NotNullWhen(true)] string? text, int maxLength) => !string.IsNullOrEmpty(text) && text.Length <= maxLength;
}
