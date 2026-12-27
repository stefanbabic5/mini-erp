using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using MiniErp.Platform.Database;
using MiniErp.Platform.Http;
using MiniErp.Platform.Idempotency;
using MiniErp.Platform.Security;
using Npgsql;

namespace MiniErp.Platform.Companies;

/// <summary>
/// <c>/api/platform/company/bank-accounts</c>. There is always exactly one main account once a tenant has any (BR-21):
/// the first one becomes it, and it only ever moves to another account.
/// </summary>
internal static class BankAccountEndpoints
{
    public const string AccountNoIndex = "ix_bank_accounts_tenant_id_account_no";
    public const string MainIndex = "ix_bank_accounts_main";

    public static RouteGroupBuilder MapBankAccountEndpoints(this RouteGroupBuilder company)
    {
        var accounts = company.MapGroup("/bank-accounts");

        accounts.MapGet("/", ListAsync)
            .RequireAuthorization(Permissions.CompanyRead)
            .WithName("ListBankAccounts")
            .WithSummary("All bank accounts of the company, the main one first.");

        accounts.MapGet("/{id:guid}", GetAsync)
            .RequireAuthorization(Permissions.CompanyRead)
            .WithName("GetBankAccount")
            .WithSummary("One bank account. The ETag header is needed to update it.");

        accounts.MapPost("/", CreateAsync)
            .RequireAuthorization(Permissions.CompanyManage)
            .WithName("CreateBankAccount")
            .WithSummary("Enters an account in dinars. The first one becomes the main account.")
            .AcceptsIdempotencyKey();

        accounts.MapPut("/{id:guid}", UpdateAsync)
            .RequireAuthorization(Permissions.CompanyManage)
            .WithName("UpdateBankAccount")
            .WithSummary("Changes the bank's name and the number. Requires If-Match with the account's ETag.");

        accounts.MapPost("/{id:guid}/make-main", MakeMainAsync)
            .RequireAuthorization(Permissions.CompanyManage)
            .WithName("MakeBankAccountMain")
            .WithSummary("Makes this the account printed on invoices, instead of the current main one.")
            .AcceptsIdempotencyKey();

        return company;
    }

    private static async Task<Ok<BankAccountList>> ListAsync(PlatformDbContext db, CancellationToken cancellationToken)
    {
        // Not paged: a company has a handful of accounts.
        var accounts = await db.BankAccounts.AsNoTracking()
            .OrderByDescending(account => account.IsMain).ThenBy(account => account.AccountNo)
            .ToListAsync(cancellationToken);
        return TypedResults.Ok(new BankAccountList(accounts.Select(BankAccountResponse.From).ToList()));
    }

    private static async Task<Results<Ok<BankAccountResponse>, NotFound>> GetAsync(
        Guid id,
        PlatformDbContext db,
        HttpResponse response,
        CancellationToken cancellationToken)
    {
        var account = await db.BankAccounts.AsNoTracking().SingleOrDefaultAsync(a => a.Id == id, cancellationToken);
        if (account is null)
        {
            return TypedResults.NotFound();
        }

        ConcurrencyHeaders.SetETag(response, account.Version);
        return TypedResults.Ok(BankAccountResponse.From(account));
    }

    private static async Task<Results<Created<BankAccountResponse>, ValidationProblem, ProblemHttpResult>> CreateAsync(
        BankAccountRequest request,
        PlatformDbContext db,
        CrossModuleTransaction transaction,
        IdempotentResponse idempotentResponse,
        HttpResponse response,
        CancellationToken cancellationToken)
    {
        var (details, errors) = BankAccountValidation.Validate(request);
        if (details is null)
        {
            return TypedResults.ValidationProblem(errors);
        }

        Created<BankAccountResponse> created = null!;
        try
        {
            var outcome = await transaction.RunAsync(async () =>
            {
                await transaction.JoinAsync(db, cancellationToken);
                var isFirst = !await db.BankAccounts.AnyAsync(cancellationToken);
                var account = new BankAccount(details.BankName, details.AccountNo, isMain: isFirst);
                db.BankAccounts.Add(account);

                try
                {
                    await db.SaveChangesAsync(cancellationToken);
                }
                catch (DbUpdateException exception) when (IsUniqueViolation(exception, MainIndex))
                {
                    // Another first account was committed after our read. Run again: this one is not the first.
                    throw new DbUpdateConcurrencyException("The tenant got its first bank account at the same time.", exception);
                }

                ConcurrencyHeaders.SetETag(response, account.Version);
                created = TypedResults.Created($"/api/platform/company/bank-accounts/{account.Id}", BankAccountResponse.From(account));
                await idempotentResponse.StoreAsync(created, cancellationToken);
                return true;
            }, cancellationToken);

            return outcome == CrossModuleOutcome.Committed ? created : ConcurrencyHeaders.ConcurrentUpdate();
        }
        catch (DbUpdateException exception) when (IsUniqueViolation(exception, AccountNoIndex))
        {
            return Duplicate(details);
        }
    }

    private static async Task<Results<Ok<BankAccountResponse>, NotFound, ValidationProblem, ProblemHttpResult>> UpdateAsync(
        Guid id,
        BankAccountRequest request,
        PlatformDbContext db,
        HttpRequest httpRequest,
        HttpResponse response,
        CancellationToken cancellationToken)
    {
        var account = await db.BankAccounts.SingleOrDefaultAsync(a => a.Id == id, cancellationToken);
        if (account is null)
        {
            return TypedResults.NotFound();
        }

        if (!ConcurrencyHeaders.TryReadIfMatch(httpRequest, out var expectedVersion, out var preconditionProblem))
        {
            return preconditionProblem!;
        }

        if (account.Version != expectedVersion)
        {
            return ConcurrencyHeaders.PreconditionFailed();
        }

        var (details, errors) = BankAccountValidation.Validate(request);
        if (details is null)
        {
            return TypedResults.ValidationProblem(errors);
        }

        account.Update(details.BankName, details.AccountNo);

        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            return ConcurrencyHeaders.PreconditionFailed();
        }
        catch (DbUpdateException exception) when (IsUniqueViolation(exception, AccountNoIndex))
        {
            return Duplicate(details);
        }

        ConcurrencyHeaders.SetETag(response, account.Version);
        return TypedResults.Ok(BankAccountResponse.From(account));
    }

    private static async Task<Results<NoContent, NotFound, ProblemHttpResult>> MakeMainAsync(
        Guid id,
        PlatformDbContext db,
        CrossModuleTransaction transaction,
        IdempotentResponse idempotentResponse,
        CancellationToken cancellationToken)
    {
        // Both changes also compare the row versions, so after another change of the main account the unit runs again
        // from a fresh read (ADR-0013).
        var outcome = await transaction.RunAsync(async () =>
        {
            await transaction.JoinAsync(db, cancellationToken);
            var accounts = await db.BankAccounts.Where(a => a.Id == id || a.IsMain).ToListAsync(cancellationToken);
            var account = accounts.SingleOrDefault(a => a.Id == id);
            if (account is null)
            {
                return false;
            }

            if (!account.IsMain)
            {
                // Saved one after the other: the index allows no moment with two main accounts.
                accounts.Single(a => a.IsMain).SetMain(false);
                await db.SaveChangesAsync(cancellationToken);
                account.SetMain(true);
                await db.SaveChangesAsync(cancellationToken);
            }

            await idempotentResponse.StoreAsync(TypedResults.NoContent(), cancellationToken);
            return true;
        }, cancellationToken);

        return outcome switch
        {
            CrossModuleOutcome.Committed => TypedResults.NoContent(),
            CrossModuleOutcome.Refused => TypedResults.NotFound(),
            _ => ConcurrencyHeaders.ConcurrentUpdate(),
        };
    }

    private static bool IsUniqueViolation(DbUpdateException exception, string index) =>
        exception.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation } violation && violation.ConstraintName == index;

    private static ProblemHttpResult Duplicate(BankAccountDetails details) => TypedResults.Problem(
        statusCode: StatusCodes.Status409Conflict,
        title: "This bank account is already entered.",
        detail: $"Account '{SerbianBankAccountNo.Format(details.AccountNo)}' already exists in this tenant.",
        extensions: new Dictionary<string, object?> { ["code"] = "platform.duplicate_bank_account" });
}
