using MiniErp.Platform.Database;

namespace MiniErp.Catalog.VatExemptions;

/// <summary>
/// Why no VAT is charged on an item (BR-23): the official code for e-invoices and what an invoice says about it. BC:
/// VAT Clause. The code is fixed once created. There is no delete endpoint: items refer to it.
/// </summary>
internal sealed class VatExemptionReason : ITenantOwned
{
    public const int MaxCodeLength = 30;
    public const int MaxTextLength = 500;

    // For EF Core, which materialises rows through this constructor and private setters.
    private VatExemptionReason()
    {
        Code = string.Empty;
        TextSr = string.Empty;
        TextEn = string.Empty;
    }

    public VatExemptionReason(string code, string textSr, string textEn)
    {
        Id = Guid.CreateVersion7();
        Code = code;
        TextSr = textSr;
        TextEn = textEn;
        CreatedAt = UpdatedAt = DateTimeOffset.UtcNow;
    }

    public Guid Id { get; private set; }

    /// <summary>Set by the tenant interceptor when the row is inserted.</summary>
    public Guid TenantId { get; private set; }

    /// <summary>A code of the Ministry of Finance, e.g. PDV-RS-25-2-3a, unique per tenant. Only its form is checked.</summary>
    public string Code { get; private set; }

    /// <summary>The provision of the VAT law, as it is printed on an invoice in Serbian.</summary>
    public string TextSr { get; private set; }

    /// <summary>The same for an invoice in English.</summary>
    public string TextEn { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    /// <summary>PostgreSQL's row version (xmin). Sent to clients as the ETag (ADR-0002).</summary>
    public uint Version { get; private set; }

    /// <summary>Counts for order lines added from now on; the others have their own copy (BR-08).</summary>
    public void Update(string textSr, string textEn)
    {
        TextSr = textSr;
        TextEn = textEn;
        UpdatedAt = DateTimeOffset.UtcNow;
    }
}
