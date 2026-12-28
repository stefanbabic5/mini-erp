using MiniErp.Platform.Database;

namespace MiniErp.Catalog.VatExemptions;

/// <summary>
/// Why no VAT is charged on an item (BR-23): the official code and VAT category for e-invoices and what an invoice says about it. BC:
/// VAT Clause. The code is fixed once created. There is no delete endpoint: items refer to it.
/// </summary>
internal sealed class VatExemptionReason : ITenantOwned
{
    public const int MaxCodeLength = 30;
    public const int MaxCategoryLength = 2;
    public const int MaxTextLength = 500;

    /// <summary>
    /// The categories of the Serbian e-invoice without VAT: Z exempt with and E without the right to deduct input VAT,
    /// R excluded from VAT, O and OE not subject to VAT, SS special schemes. AE10 and AE20 (the customer owes the VAT)
    /// are not supported: they carry a rate, and an exempt item has none.
    /// </summary>
    public static readonly IReadOnlyList<string> Categories = ["Z", "E", "R", "O", "OE", "SS"];

    // For EF Core, which materialises rows through this constructor and private setters.
    private VatExemptionReason()
    {
        Code = string.Empty;
        TextSr = string.Empty;
        TextEn = string.Empty;
    }

    public VatExemptionReason(string code, string category, string textSr, string textEn)
    {
        Id = Guid.CreateVersion7();
        Code = code;
        Category = category;
        TextSr = textSr;
        TextEn = textEn;
        CreatedAt = UpdatedAt = DateTimeOffset.UtcNow;
    }

    public Guid Id { get; private set; }

    /// <summary>Set by the tenant interceptor when the row is inserted.</summary>
    public Guid TenantId { get; private set; }

    /// <summary>A code of the Ministry of Finance, e.g. PDV-RS-25-2-3a, unique per tenant. Only its form is checked.</summary>
    public string Code { get; private set; }

    /// <summary>One of <see cref="Categories"/>; null only on a reason from before categories existed.</summary>
    public string? Category { get; private set; }

    /// <summary>The provision of the VAT law, as it is printed on an invoice in Serbian.</summary>
    public string TextSr { get; private set; }

    /// <summary>The same for an invoice in English.</summary>
    public string TextEn { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    /// <summary>PostgreSQL's row version (xmin). Sent to clients as the ETag (ADR-0002).</summary>
    public uint Version { get; private set; }

    /// <summary>Counts for order lines added from now on; the others have their own copy (BR-08), except lines from before BR-23 until their first invoice.</summary>
    public void Update(string category, string textSr, string textEn)
    {
        Category = category;
        TextSr = textSr;
        TextEn = textEn;
        UpdatedAt = DateTimeOffset.UtcNow;
    }
}
