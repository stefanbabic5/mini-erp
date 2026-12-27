using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using MiniErp.Platform.Http;
using MiniErp.Platform.Security;
using Npgsql;

namespace MiniErp.Platform.Companies;

/// <summary>
/// <c>/api/platform/company</c>: the caller's own company. There is no id in the route, because a tenant
/// has one company and the tenant comes from the token.
/// </summary>
internal static class CompanyInformationEndpoints
{
    public static IEndpointRouteBuilder MapCompanyInformationEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapModuleGroup("platform").MapGroup("/company");

        group.MapGet("/", GetAsync)
            .RequireAuthorization(Permissions.CompanyRead)
            .WithName("GetCompany")
            .WithSummary("The tenant's own company. 404 until an Admin has entered it.");

        group.MapPut("/", PutAsync)
            .RequireAuthorization(Permissions.CompanyManage)
            .WithName("PutCompany")
            .WithSummary("Enters the tenant's company the first time, changes it afterwards. A change requires If-Match.");

        group.MapCompanyLogoEndpoints();
        group.MapBankAccountEndpoints();

        return endpoints;
    }

    private static async Task<Results<Ok<CompanyInformationResponse>, NotFound>> GetAsync(
        PlatformDbContext db,
        HttpResponse response,
        CancellationToken cancellationToken)
    {
        // The tenant query filter leaves at most one row.
        var company = await db.CompanyInformation.AsNoTracking().SingleOrDefaultAsync(cancellationToken);
        if (company is null)
        {
            return TypedResults.NotFound();
        }

        ConcurrencyHeaders.SetETag(response, company.Version);
        return TypedResults.Ok(CompanyInformationResponse.From(company));
    }

    private static async Task<Results<Ok<CompanyInformationResponse>, ValidationProblem, ProblemHttpResult>> PutAsync(
        CompanyInformationRequest request,
        PlatformDbContext db,
        HttpRequest httpRequest,
        HttpResponse response,
        CancellationToken cancellationToken)
    {
        var company = await db.CompanyInformation.SingleOrDefaultAsync(cancellationToken);

        // The first entry has no version to send. A client that sends one has seen a company, so it is
        // compared like any other change.
        if (company is not null || httpRequest.Headers.IfMatch.Count > 0)
        {
            if (!ConcurrencyHeaders.TryReadIfMatch(httpRequest, out var expectedVersion, out var preconditionProblem))
            {
                return preconditionProblem!;
            }

            if (company?.Version != expectedVersion)
            {
                return ConcurrencyHeaders.PreconditionFailed();
            }
        }

        var (details, errors) = CompanyInformationValidation.Validate(request);
        if (details is null)
        {
            return TypedResults.ValidationProblem(errors);
        }

        if (company is null)
        {
            company = new CompanyInformation(details);
            db.CompanyInformation.Add(company);
        }
        else
        {
            company.Update(details);
        }

        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            return ConcurrencyHeaders.PreconditionFailed();
        }
        catch (DbUpdateException exception) when (exception.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            // Someone else entered the company after our read. The tenant is the table's only unique key.
            return ConcurrencyHeaders.PreconditionFailed();
        }

        ConcurrencyHeaders.SetETag(response, company.Version);
        return TypedResults.Ok(CompanyInformationResponse.From(company));
    }
}
