using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using MiniErp.Platform.Http;
using MiniErp.Platform.Security;
using Npgsql;

namespace MiniErp.Platform.Auditing;

/// <summary><c>/api/platform/audit</c>: the tenant's audit trail (BR-36) and its settings (BR-37).</summary>
internal static class AuditEndpoints
{
    private const int DefaultLimit = 50;
    private const int MaxLimit = 100;

    public sealed record AuditEntryResponse(
        Guid Id, DateTimeOffset ChangedAt, string Origin, string? UserId, string? UserName, string DatabaseUser,
        string Table, string RowId, Guid? ParentId, string Action, JsonElement Changes);

    public sealed record AuditEntryPage(IReadOnlyList<AuditEntryResponse> Entries, Guid? Next);

    public sealed record AuditSettingsRequest(bool? IsEnabled, int? KeepMonths);

    public sealed record AuditSettingsResponse(bool IsEnabled, int KeepMonths);

    public static IEndpointRouteBuilder MapAuditEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapModuleGroup("platform").MapGroup("/audit");

        group.MapGet("/entries", ListAsync)
            .RequireAuthorization(Permissions.AuditRead)
            .WithName("ListAuditEntries")
            .WithSummary("Changed rows with their old and new values, newest first. 'table' is a name such as sales.customers; 'rowId' also finds the lines of a document. Pass the previous page's 'next' as 'after' for the next page.");

        group.MapGet("/settings", GetSettingsAsync)
            .RequireAuthorization(Permissions.AuditRead)
            .WithName("GetAuditSettings")
            .WithSummary("Whether changes are recorded and for how many months. Without an ETag these are the defaults, which nobody has changed yet.");

        group.MapPut("/settings", PutSettingsAsync)
            .RequireAuthorization(Permissions.AuditManage)
            .WithName("PutAuditSettings")
            .WithSummary("Switches the trail for the whole tenant and sets how long entries are kept, 6 to 120 months. Requires If-Match once the settings have an ETag. Always recorded itself.");

        return endpoints;
    }

    private static async Task<Ok<AuditEntryPage>> ListAsync(
        PlatformDbContext db, string? table, string? rowId, Guid? after, int? limit, CancellationToken cancellationToken)
    {
        var size = Math.Clamp(limit ?? DefaultLimit, 1, MaxLimit);

        var query = db.AuditEntries.AsNoTracking();
        if (!string.IsNullOrWhiteSpace(table))
        {
            query = query.Where(entry => entry.TableName == table);
        }

        if (!string.IsNullOrWhiteSpace(rowId))
        {
            query = Guid.TryParse(rowId, out var id)
                ? query.Where(entry => entry.RowId == id.ToString() || entry.ParentId == id)
                : query.Where(entry => entry.RowId == rowId);
        }

        if (after is { } cursor)
        {
            query = query.Where(entry => entry.Id.CompareTo(cursor) < 0); // UUIDv7: ordered by creation time
        }

        // One more than the page size tells whether another page follows.
        var rows = await query.OrderByDescending(entry => entry.Id).Take(size + 1).ToListAsync(cancellationToken);

        var page = rows.Take(size).ToList();
        return TypedResults.Ok(new AuditEntryPage(page.Select(ToResponse).ToList(), rows.Count > size ? page[^1].Id : null));
    }

    private static async Task<Ok<AuditSettingsResponse>> GetSettingsAsync(
        PlatformDbContext db, HttpResponse response, CancellationToken cancellationToken)
    {
        var settings = await db.AuditSettings.AsNoTracking().SingleOrDefaultAsync(cancellationToken);
        if (settings is not null)
        {
            ConcurrencyHeaders.SetETag(response, settings.Version);
        }

        return TypedResults.Ok(ToResponse(settings ?? new AuditSettings()));
    }

    private static async Task<Results<Ok<AuditSettingsResponse>, ValidationProblem, ProblemHttpResult>> PutSettingsAsync(
        AuditSettingsRequest request,
        PlatformDbContext db,
        HttpRequest httpRequest,
        HttpResponse response,
        CancellationToken cancellationToken)
    {
        var settings = await db.AuditSettings.SingleOrDefaultAsync(cancellationToken);

        // As for the company: the first change has no version to send.
        if (settings is not null || httpRequest.Headers.IfMatch.Count > 0)
        {
            if (!ConcurrencyHeaders.TryReadIfMatch(httpRequest, out var expectedVersion, out var preconditionProblem))
            {
                return preconditionProblem!;
            }

            if (settings?.Version != expectedVersion)
            {
                return ConcurrencyHeaders.PreconditionFailed();
            }
        }

        var errors = new Dictionary<string, string[]>();
        if (request.IsEnabled is null)
        {
            errors["isEnabled"] = ["Say whether changes are recorded."];
        }

        if (request.KeepMonths is not (>= AuditSettings.MinKeepMonths and <= AuditSettings.MaxKeepMonths))
        {
            errors["keepMonths"] = [$"Entries are kept for {AuditSettings.MinKeepMonths} to {AuditSettings.MaxKeepMonths} months."];
        }

        if (errors.Count > 0)
        {
            return TypedResults.ValidationProblem(errors);
        }

        if (settings is null)
        {
            settings = new AuditSettings();
            db.AuditSettings.Add(settings);
        }

        settings.Change(request.IsEnabled!.Value, request.KeepMonths!.Value);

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
            // Someone else made the first change after our read. The tenant is the table's only unique key.
            return ConcurrencyHeaders.PreconditionFailed();
        }

        ConcurrencyHeaders.SetETag(response, settings.Version);
        return TypedResults.Ok(ToResponse(settings));
    }

    private static AuditSettingsResponse ToResponse(AuditSettings settings) => new(settings.IsEnabled, settings.KeepMonths);

    private static AuditEntryResponse ToResponse(AuditEntry entry) => new(
        entry.Id, entry.ChangedAt, entry.Origin, entry.UserId, entry.UserName, entry.DatabaseUser,
        entry.TableName, entry.RowId, entry.ParentId, entry.Action, JsonElement.Parse(entry.Changes));
}
