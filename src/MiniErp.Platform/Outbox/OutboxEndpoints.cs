using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using MiniErp.Platform.Database;
using MiniErp.Platform.Http;
using MiniErp.Platform.Idempotency;
using MiniErp.Platform.Security;

namespace MiniErp.Platform.Outbox;

/// <summary>
/// <c>/api/platform/outbox</c>: the tenant's messages that failed, and their restart (BR-24). Every query goes
/// through the tenant filter. BC equivalent: Job Queue Entries with the status Error, and Restart.
/// </summary>
internal static class OutboxEndpoints
{
    private const int DefaultLimit = 50;
    private const int MaxLimit = 100;

    public sealed record FailedMessageResponse(
        Guid Id, string Type, JsonElement Payload, DateTimeOffset OccurredAt, DateTimeOffset FailedAt, int Attempts, string? LastError);

    public sealed record FailedMessagePage(IReadOnlyList<FailedMessageResponse> Messages, Guid? Next);

    public static IEndpointRouteBuilder MapOutboxEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapModuleGroup("platform")
            .MapGroup("/outbox")
            .RequireAuthorization(Permissions.OutboxManage);

        group.MapGet("/failed", ListFailedAsync)
            .WithName("ListFailedOutboxMessages")
            .WithSummary("Background work that failed at every attempt, newest first. Pass the previous page's 'next' as 'after' for the next page.");

        group.MapPost("/{id:guid}/restart", RestartAsync)
            .WithName("RestartOutboxMessage")
            .WithSummary("Gives a failed message all its attempts again, the first one at once.")
            .AcceptsIdempotencyKey();

        return endpoints;
    }

    private static async Task<Ok<FailedMessagePage>> ListFailedAsync(
        PlatformDbContext db, Guid? after, int? limit, CancellationToken cancellationToken)
    {
        var size = Math.Clamp(limit ?? DefaultLimit, 1, MaxLimit);

        var query = db.OutboxMessages.AsNoTracking().Where(message => message.FailedAt != null);
        if (after is { } cursor)
        {
            query = query.Where(message => message.Id.CompareTo(cursor) < 0); // UUIDv7: ordered by creation time
        }

        // One more than the page size tells whether another page follows.
        var rows = await query.OrderByDescending(message => message.Id).Take(size + 1).ToListAsync(cancellationToken);

        var page = rows.Take(size).ToList();
        return TypedResults.Ok(new FailedMessagePage(page.Select(ToResponse).ToList(), rows.Count > size ? page[^1].Id : null));
    }

    private static async Task<Results<NoContent, NotFound, ProblemHttpResult>> RestartAsync(
        Guid id,
        PlatformDbContext db,
        TimeProvider clock,
        CrossModuleTransaction transaction,
        IdempotentResponse idempotentResponse,
        CancellationToken cancellationToken)
    {
        var found = false;
        var outcome = await transaction.RunAsync(async () =>
        {
            await transaction.JoinAsync(db, cancellationToken);
            var message = await db.OutboxMessages.SingleOrDefaultAsync(m => m.Id == id, cancellationToken);
            found = message is not null;
            if (message?.FailedAt is null)
            {
                return false;
            }

            message.Restart(clock.GetUtcNow());
            await db.SaveChangesAsync(cancellationToken);
            await idempotentResponse.StoreAsync(TypedResults.NoContent(), cancellationToken);
            return true;
        }, cancellationToken);

        return outcome switch
        {
            CrossModuleOutcome.Committed => TypedResults.NoContent(),
            CrossModuleOutcome.Refused => found ? NotFailed() : TypedResults.NotFound(),
            _ => ConcurrencyHeaders.ConcurrentUpdate(),
        };
    }

    private static ProblemHttpResult NotFailed() => TypedResults.Problem(
        statusCode: StatusCodes.Status409Conflict,
        title: "The message has not failed.",
        detail: "Only a failed message can be restarted (BR-24). This one is processed, or is still being tried.",
        extensions: new Dictionary<string, object?> { ["code"] = "platform.outbox_message_not_failed" });

    private static FailedMessageResponse ToResponse(OutboxMessage message) => new(
        message.Id, message.Type, JsonElement.Parse(message.Payload), message.OccurredAt, message.FailedAt!.Value, message.Attempts, message.LastError);
}
