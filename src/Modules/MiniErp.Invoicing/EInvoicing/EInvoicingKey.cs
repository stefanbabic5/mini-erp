using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using MiniErp.Platform.Database;
using MiniErp.Platform.Security;

namespace MiniErp.Invoicing.EInvoicing;

/// <summary>
/// The key with which the tenant's company signs in to SEF, encrypted (ADR-0021). At most one per tenant, because the
/// tenant is the key of the row. No answer of the API contains it.
/// </summary>
internal sealed class EInvoicingKey : ITenantOwned
{
    public const int MaxLength = 100;
    public const int MaxEncryptedLength = 1000;

    // For EF Core, which materialises rows through this constructor and private setters.
    private EInvoicingKey()
    {
        Encrypted = string.Empty;
    }

    public EInvoicingKey(string encrypted, DateTimeOffset now)
    {
        Encrypted = encrypted;
        CreatedAt = UpdatedAt = now;
    }

    /// <summary>The key of the row. Set by the tenant interceptor when it is inserted.</summary>
    public Guid TenantId { get; private set; }

    /// <summary>Written and read only through <see cref="EInvoicingKeyProtector"/>.</summary>
    public string Encrypted { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    /// <summary>PostgreSQL's row version (xmin). Sent to clients as the ETag (ADR-0002).</summary>
    public uint Version { get; private set; }

    public void Change(string encrypted, DateTimeOffset now)
    {
        Encrypted = encrypted;
        UpdatedAt = now;
    }
}

/// <summary>Finds the key of the current tenant for a request to SEF.</summary>
internal sealed class EInvoicingKeyReader(InvoicingDbContext db, EInvoicingKeyProtector protector)
{
    public const string Unreadable = "The saved API key cannot be read: the encryption keys are missing. If they are lost, an Admin has to enter it again.";

    /// <summary>Null when there is none, or when it was encrypted with keys that this installation does not have.</summary>
    public async Task<string?> FindAsync(CancellationToken cancellationToken)
    {
        var key = await db.EInvoicingKeys.AsNoTracking().SingleOrDefaultAsync(cancellationToken);
        try
        {
            return key is null ? null : protector.Decrypt(key.Encrypted);
        }
        catch (CryptographicException)
        {
            return null;
        }
    }
}

/// <summary>
/// Encrypts the API key with ASP.NET Core Data Protection, whose own keys are outside the database: a copy of the
/// database alone does not give the API key away.
/// </summary>
internal sealed class EInvoicingKeyProtector(IDataProtectionProvider dataProtection, ITenantContext tenant)
{
    public string Encrypt(string apiKey) => Protector().Protect(apiKey);

    /// <summary>Throws <see cref="CryptographicException"/> when the keys that encrypted it are gone.</summary>
    public string Decrypt(string encrypted) => Protector().Unprotect(encrypted);

    // The tenant is part of the encryption, so a row copied to another tenant cannot be read there.
    private IDataProtector Protector() => dataProtection.CreateProtector("MiniErp.EInvoicing.ApiKey", tenant.TenantId.ToString());
}
