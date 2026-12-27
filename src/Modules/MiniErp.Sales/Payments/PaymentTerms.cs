using MiniErp.Platform.Database;

namespace MiniErp.Sales.Payments;

/// <summary>
/// How long a customer has to pay, e.g. NET30: 30 days from the date of the invoice. BC: Payment Terms. A customer
/// has terms of its own or none; an order copies them when it is created (BR-08). The code is fixed once created.
/// There is no delete endpoint: customers refer to it.
/// </summary>
internal sealed class PaymentTerms : ITenantOwned
{
    public const int MaxCodeLength = 10;
    public const int MaxNameLength = 100;
    public const int MaxDueDays = 365;

    // For EF Core, which materialises rows through this constructor and private setters.
    private PaymentTerms()
    {
        Code = string.Empty;
        Name = string.Empty;
    }

    public PaymentTerms(string code, string name, int dueDays)
    {
        Id = Guid.CreateVersion7();
        Code = code;
        Name = name;
        DueDays = dueDays;
        CreatedAt = UpdatedAt = DateTimeOffset.UtcNow;
    }

    public Guid Id { get; private set; }

    /// <summary>Set by the tenant interceptor when the row is inserted.</summary>
    public Guid TenantId { get; private set; }

    /// <summary>Short code, e.g. NET30: A-Z and 0-9, unique per tenant.</summary>
    public string Code { get; private set; }

    public string Name { get; private set; }

    /// <summary>Days from the date of the invoice to its due date; 0 means that it is due at once (BR-20).</summary>
    public int DueDays { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    /// <summary>PostgreSQL's row version (xmin). Sent to clients as the ETag (ADR-0002).</summary>
    public uint Version { get; private set; }

    /// <summary>Counts for new orders; an order has its own copy of the days.</summary>
    public void Update(string name, int dueDays)
    {
        Name = name;
        DueDays = dueDays;
        UpdatedAt = DateTimeOffset.UtcNow;
    }
}
