using MiniErp.Platform.Database;

namespace MiniErp.Platform.Companies;

/// <summary>
/// An account the tenant is paid to. BC: Bank Account. The first one is the main one, and from then on exactly one is
/// (BR-21). Documents do not copy it: they are printed with the current main account.
/// </summary>
internal sealed class BankAccount : ITenantOwned
{
    public const int MaxBankNameLength = 100;

    // For EF Core, which materialises rows through this constructor and private setters.
    private BankAccount()
    {
        BankName = string.Empty;
        AccountNo = string.Empty;
    }

    public BankAccount(string bankName, string accountNo, bool isMain)
    {
        Id = Guid.CreateVersion7();
        BankName = bankName;
        AccountNo = accountNo;
        IsMain = isMain;
        CreatedAt = UpdatedAt = DateTimeOffset.UtcNow;
    }

    public Guid Id { get; private set; }

    /// <summary>Set by the tenant interceptor when the row is inserted.</summary>
    public Guid TenantId { get; private set; }

    public string BankName { get; private set; }

    /// <summary>18 digits (<see cref="SerbianBankAccountNo"/>), unique per tenant.</summary>
    public string AccountNo { get; private set; }

    /// <summary>The account printed on invoices. The database refuses a second one in a tenant.</summary>
    public bool IsMain { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    /// <summary>PostgreSQL's row version (xmin). Sent to clients as the ETag (ADR-0002).</summary>
    public uint Version { get; private set; }

    public void Update(string bankName, string accountNo)
    {
        BankName = bankName;
        AccountNo = accountNo;
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    /// <summary>Only together with the opposite change of another account, so that one main account remains.</summary>
    public void SetMain(bool isMain)
    {
        IsMain = isMain;
        UpdatedAt = DateTimeOffset.UtcNow;
    }
}
