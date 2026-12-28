using MiniErp.Platform.Database;

namespace MiniErp.Platform.Companies;

/// <summary>
/// Who the tenant is: the company its documents are issued by. BC: Company Information. Exactly one per
/// tenant, because the tenant is the key; it exists from the first time an Admin enters it.
/// </summary>
internal sealed class CompanyInformation : ITenantOwned
{
    public const int MaxNameLength = 100;

    // For EF Core, which materialises rows through this constructor and private setters.
    private CompanyInformation()
    {
        Name = string.Empty;
        TaxId = string.Empty;
        RegistrationNo = string.Empty;
        Address = string.Empty;
        PostalCode = string.Empty;
        City = string.Empty;
    }

    public CompanyInformation(CompanyDetails details)
    {
        Name = details.Name;
        TaxId = details.TaxId;
        RegistrationNo = details.RegistrationNo;
        Address = details.Address.Street;
        PostalCode = details.Address.PostalCode;
        City = details.Address.City;
        CreatedAt = UpdatedAt = DateTimeOffset.UtcNow;
    }

    /// <summary>The key. Set by the tenant interceptor when the row is inserted.</summary>
    public Guid TenantId { get; private set; }

    public string Name { get; private set; }

    /// <summary>PIB: 9 digits with a check digit (BR-15).</summary>
    public string TaxId { get; private set; }

    /// <summary>Matični broj: 8 digits (BR-15).</summary>
    public string RegistrationNo { get; private set; }

    /// <summary>Street and number (BR-22).</summary>
    public string Address { get; private set; }

    public string PostalCode { get; private set; }

    public string City { get; private set; }

    /// <summary>
    /// The picture printed on the company's documents, a PNG (<see cref="CompanyLogo"/>). None is allowed. Documents
    /// do not copy it: they are printed with the current one.
    /// </summary>
    public byte[]? Logo { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    /// <summary>PostgreSQL's row version (xmin). Sent to clients as the ETag (ADR-0002).</summary>
    public uint Version { get; private set; }

    public void Update(CompanyDetails details)
    {
        Name = details.Name;
        TaxId = details.TaxId;
        RegistrationNo = details.RegistrationNo;
        Address = details.Address.Street;
        PostalCode = details.Address.PostalCode;
        City = details.Address.City;
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    /// <summary>Null removes the logo.</summary>
    public void ChangeLogo(byte[]? logo)
    {
        Logo = logo;
        UpdatedAt = DateTimeOffset.UtcNow;
    }
}

/// <summary>The fields of the company, already validated and trimmed.</summary>
internal sealed record CompanyDetails(string Name, string TaxId, string RegistrationNo, SerbianAddress Address);
