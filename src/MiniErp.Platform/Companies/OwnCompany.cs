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

    /// <summary>
    /// The company's current logo, a PNG, or null when it has none. For printing, so it needs no transaction. A
    /// document does not copy it.
    /// </summary>
    Task<byte[]?> FindLogoAsync(CancellationToken cancellationToken);

    /// <summary>
    /// The account the company is paid to now, or null when none is entered (BR-21). For printing, like the logo: a
    /// document does not copy it. Only the submission of an e-invoice keeps it (ADR-0021).
    /// </summary>
    Task<OwnBankAccount?> FindMainBankAccountAsync(CancellationToken cancellationToken);
}

/// <summary>What a document says about the company that issues it.</summary>
public sealed record OwnCompany(string Name, string TaxId, string RegistrationNo, string Address, string PostalCode, string City);

/// <summary>The number as it is printed, e.g. 840-0000714112843-10.</summary>
public sealed record OwnBankAccount(string BankName, string AccountNo);

internal sealed class OwnCompanyReader(PlatformDbContext db, CrossModuleTransaction transaction) : IOwnCompany
{
    public async Task<OwnCompany?> FindAsync(CancellationToken cancellationToken)
    {
        await transaction.JoinAsync(db, cancellationToken);

        // The tenant query filter leaves only the current tenant's row.
        return await db.CompanyInformation
            .Select(company => new OwnCompany(company.Name, company.TaxId, company.RegistrationNo, company.Address, company.PostalCode, company.City))
            .SingleOrDefaultAsync(cancellationToken);
    }

    public Task<byte[]?> FindLogoAsync(CancellationToken cancellationToken) =>
        db.CompanyInformation.Select(company => company.Logo).SingleOrDefaultAsync(cancellationToken);

    public async Task<OwnBankAccount?> FindMainBankAccountAsync(CancellationToken cancellationToken)
    {
        var account = await db.BankAccounts.AsNoTracking().SingleOrDefaultAsync(a => a.IsMain, cancellationToken);
        return account is null ? null : new OwnBankAccount(account.BankName, SerbianBankAccountNo.Format(account.AccountNo));
    }
}
