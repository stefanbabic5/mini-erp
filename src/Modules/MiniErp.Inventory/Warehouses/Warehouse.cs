using MiniErp.Platform.Database;

namespace MiniErp.Inventory.Warehouses;

/// <summary>
/// A place where a tenant keeps stock. BC equivalent: Location. The code (BC: Code) is fixed once
/// created, because ledger entries and documents will refer to it; the name can change.
/// There is no delete endpoint; one with ledger entries can never be deleted (BR-12). A blocked warehouse
/// takes no new business, but corrections and promised shipments still post (BR-17).
/// </summary>
internal sealed class Warehouse : ITenantOwned
{
    public const int MaxCodeLength = 10;
    public const int MaxNameLength = 100;

    // For EF Core, which materialises rows through this constructor and private setters.
    private Warehouse()
    {
        Code = string.Empty;
        Name = string.Empty;
    }

    public Warehouse(string code, string name)
    {
        Id = Guid.CreateVersion7();
        Code = code;
        Name = name;
        CreatedAt = UpdatedAt = DateTimeOffset.UtcNow;
    }

    public Guid Id { get; private set; }

    /// <summary>Set by the tenant interceptor when the row is inserted.</summary>
    public Guid TenantId { get; private set; }

    /// <summary>Short code, e.g. MAIN: A-Z and 0-9, at most 10 characters, unique per tenant.</summary>
    public string Code { get; private set; }

    public string Name { get; private set; }

    /// <summary>
    /// A blocked warehouse refuses stock receipts, new sales orders and releases of drafts; adjustments and shipments of
    /// orders already released still post, so a closing warehouse can be emptied (BR-17).
    /// </summary>
    public bool IsBlocked { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    /// <summary>PostgreSQL's row version (xmin). Sent to clients as the ETag (ADR-0002).</summary>
    public uint Version { get; private set; }

    public void Rename(string name)
    {
        Name = name;
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    public void Block()
    {
        IsBlocked = true;
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    public void Unblock()
    {
        IsBlocked = false;
        UpdatedAt = DateTimeOffset.UtcNow;
    }
}
