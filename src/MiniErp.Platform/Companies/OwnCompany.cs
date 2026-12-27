using Microsoft.EntityFrameworkCore;
using MiniErp.Platform.Database;

namespace MiniErp.Platform.Companies;

/// <summary>The current tenant's own company, for the documents it issues.</summary>
public interface IOwnCompany
{
    /// <summary>
    /// The company as it is now, or null when nobody has entered it yet. It is read in the running
    /// cross-module transaction (ADR-0013) and throws outside one. A document copies it (BR-08).
    /// </summary>
    Task<OwnCompany?> FindAsync(CancellationToken cancellationToken);
}

/// <summary>What a document says about the company that issues it.</summary>
public sealed record OwnCompany(string Name, string TaxId, string RegistrationNo, string Address);

internal sealed class OwnCompanyReader(PlatformDbContext db, CrossModuleTransaction transaction) : IOwnCompany
{
    public async Task<OwnCompany?> FindAsync(CancellationToken cancellationToken)
    {
        await transaction.JoinAsync(db, cancellationToken);

        // The tenant query filter leaves only the current tenant's row.
        return await db.CompanyInformation
            .Select(company => new OwnCompany(company.Name, company.TaxId, company.RegistrationNo, company.Address))
            .SingleOrDefaultAsync(cancellationToken);
    }
}
