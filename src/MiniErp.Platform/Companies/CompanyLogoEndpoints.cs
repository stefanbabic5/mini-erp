using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using MiniErp.Platform.Http;
using MiniErp.Platform.Security;

namespace MiniErp.Platform.Companies;

/// <summary>
/// <c>/api/platform/company/logo</c>: the picture itself, not JSON. The logo is a column of the company, so a change of
/// it needs the company's ETag and gives the company a new one.
/// </summary>
internal static class CompanyLogoEndpoints
{
    public static RouteGroupBuilder MapCompanyLogoEndpoints(this RouteGroupBuilder company)
    {
        var logo = company.MapGroup("/logo");

        logo.MapGet("/", GetAsync)
            .RequireAuthorization(Permissions.CompanyRead)
            .WithName("GetCompanyLogo")
            .WithSummary("The company's logo as a PNG. 404 when it has none.")
            .Produces<byte[]>(StatusCodes.Status200OK, CompanyLogo.ContentType);

        logo.MapPut("/", PutAsync)
            .RequireAuthorization(Permissions.CompanyManage)
            .Accepts<byte[]>(CompanyLogo.ContentType)
            .WithName("PutCompanyLogo")
            .WithSummary("Uploads or replaces the logo printed on invoices: a PNG, at most 1 MB and 2000 x 2000 pixels. Requires If-Match with the company's ETag.");

        logo.MapDelete("/", DeleteAsync)
            .RequireAuthorization(Permissions.CompanyManage)
            .WithName("DeleteCompanyLogo")
            .WithSummary("Removes the logo. Requires If-Match with the company's ETag.");

        return company;
    }

    private static async Task<Results<FileContentHttpResult, NotFound>> GetAsync(
        PlatformDbContext db,
        HttpResponse response,
        CancellationToken cancellationToken)
    {
        var company = await db.CompanyInformation.AsNoTracking().SingleOrDefaultAsync(cancellationToken);
        if (company?.Logo is null)
        {
            return TypedResults.NotFound();
        }

        ConcurrencyHeaders.SetETag(response, company.Version);
        return TypedResults.File(company.Logo, CompanyLogo.ContentType);
    }

    private static async Task<Results<NoContent, NotFound, ValidationProblem, ProblemHttpResult>> PutAsync(
        PlatformDbContext db,
        HttpRequest httpRequest,
        HttpResponse response,
        CancellationToken cancellationToken)
    {
        var company = await db.CompanyInformation.SingleOrDefaultAsync(cancellationToken);
        if (company is null)
        {
            return TypedResults.NotFound();
        }

        if (!ConcurrencyHeaders.TryReadIfMatch(httpRequest, out var expectedVersion, out var preconditionProblem))
        {
            return preconditionProblem!;
        }

        if (company.Version != expectedVersion)
        {
            return ConcurrencyHeaders.PreconditionFailed();
        }

        var file = await CompanyLogo.ReadAsync(httpRequest, cancellationToken);
        var (logo, problem) = CompanyLogo.Create(file);
        if (logo is null)
        {
            return TypedResults.ValidationProblem(new Dictionary<string, string[]> { ["logo"] = [problem!] });
        }

        company.ChangeLogo(logo);
        return await SaveAsync(company, db, response, cancellationToken)
            ? TypedResults.NoContent()
            : ConcurrencyHeaders.PreconditionFailed();
    }

    private static async Task<Results<NoContent, NotFound, ProblemHttpResult>> DeleteAsync(
        PlatformDbContext db,
        HttpRequest httpRequest,
        HttpResponse response,
        CancellationToken cancellationToken)
    {
        var company = await db.CompanyInformation.SingleOrDefaultAsync(cancellationToken);
        if (company?.Logo is null)
        {
            return TypedResults.NotFound();
        }

        if (!ConcurrencyHeaders.TryReadIfMatch(httpRequest, out var expectedVersion, out var preconditionProblem))
        {
            return preconditionProblem!;
        }

        if (company.Version != expectedVersion)
        {
            return ConcurrencyHeaders.PreconditionFailed();
        }

        company.ChangeLogo(null);
        return await SaveAsync(company, db, response, cancellationToken)
            ? TypedResults.NoContent()
            : ConcurrencyHeaders.PreconditionFailed();
    }

    /// <summary>False when someone else changed the company after it was read.</summary>
    private static async Task<bool> SaveAsync(
        CompanyInformation company, PlatformDbContext db, HttpResponse response, CancellationToken cancellationToken)
    {
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            return false;
        }

        ConcurrencyHeaders.SetETag(response, company.Version);
        return true;
    }
}
