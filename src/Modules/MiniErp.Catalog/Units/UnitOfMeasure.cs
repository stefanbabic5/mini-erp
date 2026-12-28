using MiniErp.Platform.Database;

namespace MiniErp.Catalog.Units;

/// <summary>
/// What an item is counted in (BR-25): the tenant's own code, which is printed, and the official code for e-invoices.
/// BC: Unit of Measure with its International Standard Code. The own code is fixed once created. There is no delete
/// endpoint: items refer to it. Quantities are never converted from one unit to another.
/// </summary>
internal sealed class UnitOfMeasure : ITenantOwned
{
    public const int MaxCodeLength = 10;
    public const int MaxOfficialCodeLength = 3;

    // For EF Core, which materialises rows through this constructor and private setters.
    private UnitOfMeasure()
    {
        Code = string.Empty;
        OfficialCode = string.Empty;
    }

    public UnitOfMeasure(string code, string officialCode)
    {
        Id = Guid.CreateVersion7();
        Code = code;
        OfficialCode = officialCode;
        CreatedAt = UpdatedAt = DateTimeOffset.UtcNow;
    }

    public Guid Id { get; private set; }

    /// <summary>Set by the tenant interceptor when the row is inserted.</summary>
    public Guid TenantId { get; private set; }

    /// <summary>What the tenant calls it, e.g. kom, unique per tenant.</summary>
    public string Code { get; private set; }

    /// <summary>The code of UN/ECE Recommendation 20, e.g. H87 for a piece. Only its form is checked.</summary>
    public string OfficialCode { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    /// <summary>PostgreSQL's row version (xmin). Sent to clients as the ETag (ADR-0002).</summary>
    public uint Version { get; private set; }

    /// <summary>Counts for order lines added from now on; the others have their own copy (BR-08), except lines from before BR-25 until their first invoice.</summary>
    public void Update(string officialCode)
    {
        OfficialCode = officialCode;
        UpdatedAt = DateTimeOffset.UtcNow;
    }
}
