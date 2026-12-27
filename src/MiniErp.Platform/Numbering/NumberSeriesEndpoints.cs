using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using MiniErp.Platform.Security;
using MiniErp.Platform.Time;
using Npgsql;

namespace MiniErp.Platform.Numbering;

/// <summary>
/// <c>/api/platform/number-series</c>: an Admin sees and changes the format of the tenant's
/// number series. Numbers themselves are only handed out by <see cref="INumberSeriesService"/> and
/// <see cref="IGaplessNumberSeries"/>.
/// </summary>
internal static partial class NumberSeriesEndpoints
{
    public sealed record NumberSeriesResponse(string Code, int? Year, string Prefix, int Digits, long LastNo, string NextNumber);

    public sealed record UpdateNumberSeriesRequest(string? Prefix, int? Digits);

    public static IEndpointRouteBuilder MapNumberSeriesEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapModuleGroup("platform")
            .MapGroup("/number-series")
            .RequireAuthorization(Permissions.NumberSeriesManage);

        group.MapGet("/", ListAsync)
            .WithName("ListNumberSeries")
            .WithSummary("Every number series of the tenant, with defaults for those not used yet. A yearly series has one row per year.");

        group.MapPut("/{code}", UpdateAsync)
            .WithName("UpdateNumberSeries")
            .WithSummary("Changes the prefix and number of digits of a series. The counter is not changed.");

        group.MapPut("/{code}/{year:int}", UpdateYearAsync)
            .WithName("UpdateYearlyNumberSeries")
            .WithSummary("Changes the prefix and number of digits of a yearly series, for one year that has no numbers yet.");

        return endpoints;
    }

    private static async Task<Ok<List<NumberSeriesResponse>>> ListAsync(PlatformDbContext db, TimeProvider clock, CancellationToken cancellationToken)
    {
        // The tenant query filter limits this to the caller's tenant.
        var series = await db.NumberSeries.AsNoTracking().ToListAsync(cancellationToken);

        // What is not stored yet is shown as its first number will create it.
        foreach (var (code, defaults) in NumberSeriesCodes.Defaults)
        {
            var year = defaults.Yearly ? BusinessCalendar.Today(clock).Year : NumberSeries.NoYear;
            if (series.Any(s => s.Code == code && s.Year == year))
            {
                continue;
            }

            var previous = series.Where(s => s.Code == code && s.Year < year).MaxBy(s => s.Year);
            series.Add(new NumberSeries(code, previous?.Prefix ?? defaults.Prefix, previous?.Digits ?? defaults.Digits, year));
        }

        return TypedResults.Ok(series
            .OrderBy(s => s.Code, StringComparer.Ordinal)
            .ThenBy(s => s.Year)
            .Select(ToResponse)
            .ToList());
    }

    private static async Task<Results<Ok<NumberSeriesResponse>, ValidationProblem, NotFound>> UpdateAsync(
        string code,
        UpdateNumberSeriesRequest request,
        PlatformDbContext db,
        CancellationToken cancellationToken)
    {
        if (!NumberSeriesCodes.Defaults.TryGetValue(code, out var defaults))
        {
            return TypedResults.NotFound();
        }

        var errors = Validate(request);
        if (defaults.Yearly)
        {
            errors["code"] = [$"{code} has a format for every year: change it at /api/platform/number-series/{code}/{{year}}."];
        }

        if (errors.Count > 0)
        {
            return TypedResults.ValidationProblem(errors);
        }

        var series = await db.NumberSeries.SingleOrDefaultAsync(s => s.Code == code, cancellationToken);
        if (series is null)
        {
            series = new NumberSeries(code, request.Prefix!, request.Digits!.Value);
            db.NumberSeries.Add(series);
        }
        else
        {
            series.ChangeFormat(request.Prefix!, request.Digits!.Value);
        }

        await db.SaveChangesAsync(cancellationToken);
        return TypedResults.Ok(ToResponse(series));
    }

    private static async Task<Results<Ok<NumberSeriesResponse>, ValidationProblem, NotFound, ProblemHttpResult>> UpdateYearAsync(
        string code,
        int year,
        UpdateNumberSeriesRequest request,
        PlatformDbContext db,
        CancellationToken cancellationToken)
    {
        if (!NumberSeriesCodes.Defaults.TryGetValue(code, out var defaults) || !defaults.Yearly)
        {
            return TypedResults.NotFound();
        }

        var errors = Validate(request);
        if (year is not (>= NumberSeries.MinYear and <= NumberSeries.MaxYear))
        {
            errors["year"] = [$"Year must be between {NumberSeries.MinYear} and {NumberSeries.MaxYear}."];
        }

        if (errors.Count > 0)
        {
            return TypedResults.ValidationProblem(errors);
        }

        var series = new NumberSeries(code, request.Prefix!, request.Digits!.Value, year);
        if (await ChangeUnusedAsync(db, series, cancellationToken))
        {
            return TypedResults.Ok(ToResponse(series));
        }

        db.NumberSeries.Add(series);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
            return TypedResults.Ok(ToResponse(series));
        }
        catch (DbUpdateException exception) when (exception.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            // The year is stored: it has numbers, or a posting or another Admin created it a moment ago.
            // Rows are never deleted, so when this finds no unused row either, the year has numbers.
            db.ChangeTracker.Clear();
            return await ChangeUnusedAsync(db, series, cancellationToken) ? TypedResults.Ok(ToResponse(series)) : InUse(code, year);
        }
    }

    /// <summary>
    /// Changes the format of a year without numbers. The condition is part of the UPDATE, which waits for a
    /// posting that holds the row and then looks at it again, so no posting can slip in between a check and
    /// the change. False when the year is not stored or has numbers. The tenant query filter applies.
    /// </summary>
    private static async Task<bool> ChangeUnusedAsync(PlatformDbContext db, NumberSeries series, CancellationToken cancellationToken) =>
        await db.NumberSeries
            .Where(s => s.Code == series.Code && s.Year == series.Year && s.LastNo == 0)
            .ExecuteUpdateAsync(
                set => set
                    .SetProperty(s => s.Prefix, series.Prefix)
                    .SetProperty(s => s.Digits, series.Digits)
                    .SetProperty(s => s.UpdatedAt, series.UpdatedAt),
                cancellationToken) == 1;

    private static ProblemHttpResult InUse(string code, int year) =>
        TypedResults.Problem(
            statusCode: StatusCodes.Status409Conflict,
            title: "The series already has numbers in that year.",
            detail: $"All numbers of {code} in {year} keep one format (BR-09). It can be changed for a year without numbers.",
            extensions: new Dictionary<string, object?> { ["code"] = "platform.number_series_in_use" });

    private static Dictionary<string, string[]> Validate(UpdateNumberSeriesRequest request)
    {
        var errors = new Dictionary<string, string[]>();

        if (request.Prefix is null)
        {
            errors["prefix"] = ["Prefix is required (it may be empty)."];
        }
        else if (request.Prefix.Length > NumberSeries.MaxPrefixLength || !PrefixPattern().IsMatch(request.Prefix))
        {
            errors["prefix"] = [$"Prefix must be at most {NumberSeries.MaxPrefixLength} characters: A-Z, 0-9, '-' or '/'."];
        }

        if (request.Digits is not (>= NumberSeries.MinDigits and <= NumberSeries.MaxDigits))
        {
            errors["digits"] = [$"Digits must be between {NumberSeries.MinDigits} and {NumberSeries.MaxDigits}."];
        }

        return errors;
    }

    private static NumberSeriesResponse ToResponse(NumberSeries series) =>
        new(series.Code, series.Year == NumberSeries.NoYear ? null : series.Year, series.Prefix, series.Digits, series.LastNo, series.NextNumberPreview);

    [GeneratedRegex(@"^[A-Z0-9/-]*\z")]
    private static partial Regex PrefixPattern();
}
