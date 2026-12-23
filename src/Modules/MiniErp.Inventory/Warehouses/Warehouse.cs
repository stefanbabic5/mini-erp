using MiniErp.Platform.Database;

namespace MiniErp.Inventory.Warehouses;

/// <summary>
/// A place where a tenant keeps stock. BC equivalent: Location. The code (BC: Code) is fixed once
/// created, because ledger entries and documents will refer to it; the name can change.
/// There is no delete endpoint; one with ledger entries can never be deleted (BR-12). Blocking is not built yet.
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

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    /// <summary>PostgreSQL's row version (xmin). Sent to clients as the ETag (ADR-0002).</summary>
    public uint Version { get; private set; }

    public void Rename(string name)
    {
        Name = name;
        UpdatedAt = DateTimeOffset.UtcNow;
    }
}
