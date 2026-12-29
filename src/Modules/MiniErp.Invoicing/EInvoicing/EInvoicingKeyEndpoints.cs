using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using MiniErp.Platform.Database;
using MiniErp.Platform.Http;
using MiniErp.Platform.Outbox;
using MiniErp.Platform.Security;
using MiniErp.Platform.Time;
using Npgsql;

namespace MiniErp.Invoicing.EInvoicing;

/// <summary>A nullable field lets validation report a missing value as a field error.</summary>
internal sealed record EInvoicingKeyRequest(string? ApiKey)
{
    /// <summary>A record prints its fields by default, and a request can end up in a log.</summary>
    public override string ToString() => nameof(EInvoicingKeyRequest);
}

/// <summary>That there is a key and since when, never the key.</summary>
internal sealed record EInvoicingKeyResponse(DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt);

/// <summary><c>/api/invoicing/e-invoicing-key</c>: the API key of SEF, which can be entered and replaced but not read.</summary>
internal static class EInvoicingKeyEndpoints
{
    public static RouteGroupBuilder MapEInvoicingKeyEndpoints(this RouteGroupBuilder invoicing)
    {
        var key = invoicing.MapGroup("/e-invoicing-key").RequireAuthorization(Permissions.CompanyManage);

        key.MapGet("/", GetAsync)
            .WithName("GetEInvoicingKey")
            .WithSummary("When the API key of SEF was entered. 404 until an Admin has entered it. The key itself is never returned.");

        key.MapPut("/", PutAsync)
            .WithName("PutEInvoicingKey")
            .WithSummary("Enters the API key of SEF the first time, replaces it afterwards. A change requires If-Match.");

        return invoicing;
    }

    private static async Task<Results<Ok<EInvoicingKeyResponse>, NotFound>> GetAsync(
        InvoicingDbContext db, HttpResponse response, CancellationToken cancellationToken)
    {
        // The tenant query filter leaves at most one row.
        var key = await db.EInvoicingKeys.AsNoTracking().SingleOrDefaultAsync(cancellationToken);
        if (key is null)
        {
            return TypedResults.NotFound();
        }

        ConcurrencyHeaders.SetETag(response, key.Version);
        return TypedResults.Ok(new EInvoicingKeyResponse(key.CreatedAt, key.UpdatedAt));
    }

    private static async Task<Results<Ok<EInvoicingKeyResponse>, ValidationProblem, ProblemHttpResult>> PutAsync(
        EInvoicingKeyRequest request,
        InvoicingDbContext db,
        EInvoicingKeyProtector protector,
        CrossModuleTransaction transaction,
        IOutbox outbox,
        TimeProvider clock,
        HttpRequest httpRequest,
        HttpResponse response,
        CancellationToken cancellationToken)
    {
        // It is sent as an HTTP header, which cannot carry anything but visible ASCII characters.
        var apiKey = request.ApiKey?.Trim();
        var isValid = !string.IsNullOrEmpty(apiKey) && apiKey.Length <= EInvoicingKey.MaxLength && !apiKey.Any(c => c is <= ' ' or > '~');

        EInvoicingKey? key = null;
        ProblemHttpResult? problem = null;
        CrossModuleOutcome outcome;
        try
        {
            outcome = await transaction.RunAsync(async () =>
            {
                problem = null;
                await transaction.JoinAsync(db, cancellationToken);
                key = await db.EInvoicingKeys.SingleOrDefaultAsync(cancellationToken);

                // As for the company itself: the first entry has no version to send.
                if (key is not null || httpRequest.Headers.IfMatch.Count > 0)
                {
                    if (!ConcurrencyHeaders.TryReadIfMatch(httpRequest, out var expectedVersion, out problem))
                    {
                        return false;
                    }

                    if (key?.Version != expectedVersion)
                    {
                        problem = ConcurrencyHeaders.PreconditionFailed();
                        return false;
                    }
                }

                if (!isValid)
                {
                    return false;
                }

                var now = clock.GetUtcNow();
                var firstDayToRead = BusinessCalendar.DateOf(now);
                if (key is null)
                {
                    key = new EInvoicingKey(protector.Encrypt(apiKey!), now);
                    db.EInvoicingKeys.Add(key);
                }
                else
                {
                    key.Change(protector.Encrypt(apiKey!), now);

                    // Only for a key from before BR-30. A day too old to be read, so that the invoices from before it are asked about.
                    firstDayToRead = firstDayToRead.AddDays(-EInvoiceStatusReading.MaxDaysBack - 1);
                }

                // With the first key the company starts to read what its buyers decide (BR-30).
                var startsReading = !await db.EInvoiceStatusReadings.AnyAsync(cancellationToken);
                if (startsReading)
                {
                    db.EInvoiceStatusReadings.Add(new EInvoiceStatusReading(firstDayToRead));
                }

                await db.SaveChangesAsync(cancellationToken);
                if (startsReading)
                {
                    await outbox.AddAsync(
                        ReadStatusChanges.MessageType, new ReadStatusChanges(firstDayToRead), EInvoiceStatusReading.DueAt(firstDayToRead), cancellationToken);
                }

                return true;
            }, cancellationToken);
        }
        catch (DbUpdateException exception) when (exception.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            // Someone else entered the key after our read. The tenant is the only unique key of both tables.
            return ConcurrencyHeaders.PreconditionFailed();
        }

        if (outcome == CrossModuleOutcome.Conflict)
        {
            return ConcurrencyHeaders.PreconditionFailed();
        }

        if (outcome == CrossModuleOutcome.Refused)
        {
            return problem is not null
                ? problem
                : TypedResults.ValidationProblem(new Dictionary<string, string[]>
                {
                    ["apiKey"] = [$"The API key is required, at most {EInvoicingKey.MaxLength} letters, digits and signs without spaces."],
                });
        }

        ConcurrencyHeaders.SetETag(response, key!.Version);
        return TypedResults.Ok(new EInvoicingKeyResponse(key.CreatedAt, key.UpdatedAt));
    }
}
