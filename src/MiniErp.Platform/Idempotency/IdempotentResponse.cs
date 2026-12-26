using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MiniErp.Platform.Database;
using Npgsql;

namespace MiniErp.Platform.Idempotency;

/// <summary>
/// Remembers the response of the current request under its <c>Idempotency-Key</c> (BR-14, ADR-0015).
/// Registered per request. An endpoint marked with <c>AcceptsIdempotencyKey()</c> calls
/// <c>StoreAsync</c> as the last step of its <see cref="CrossModuleTransaction"/>.
/// </summary>
public sealed class IdempotentResponse
{
    private readonly PlatformDbContext _db;
    private readonly CrossModuleTransaction _transaction;
    private readonly JsonSerializerOptions _json;

    private string? _key;
    private string _requestHash = string.Empty;
    private HttpResponse? _response;

    internal IdempotentResponse(PlatformDbContext db, CrossModuleTransaction transaction, IOptions<JsonOptions> json)
    {
        _db = db;
        _transaction = transaction;
        _json = json.Value.SerializerOptions;
    }

    /// <summary>
    /// Writes the response, with the ETag already set on it, in the running transaction. Does nothing when
    /// the request carries no key. Call it last: a request with the same key that is still running makes
    /// this one wait for its end, and then nothing of this one may be kept. There is an overload for each
    /// successful result an action returns, and none for a problem: a refused request is not remembered.
    /// </summary>
    public Task StoreAsync<T>(Created<T> result, CancellationToken cancellationToken) =>
        StoreAsync(result.StatusCode, result.Value, result.Location, cancellationToken);

    public Task StoreAsync<T>(Ok<T> result, CancellationToken cancellationToken) =>
        StoreAsync(result.StatusCode, result.Value, location: null, cancellationToken);

    public Task StoreAsync(NoContent result, CancellationToken cancellationToken) =>
        StoreAsync(result.StatusCode, value: null, location: null, cancellationToken);

    private async Task StoreAsync(int status, object? value, string? location, CancellationToken cancellationToken)
    {
        if (_key is null)
        {
            return;
        }

        await _transaction.JoinAsync(_db, cancellationToken);
        _db.IdempotencyRecords.Add(new IdempotencyRecord(
            _key,
            _requestHash,
            status,
            value is null ? null : JsonSerializer.Serialize(value, value.GetType(), _json),
            location,
            _response?.Headers.ETag));

        try
        {
            await _db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException exception) when (exception.InnerException is PostgresException
        {
            SqlState: PostgresErrorCodes.UniqueViolation,
            ConstraintName: IdempotencyRecord.PrimaryKey,
        })
        {
            throw new IdempotencyKeyTakenException(exception);
        }
    }

    /// <summary>From here on this request has a key, so <c>StoreAsync</c> writes.</summary>
    internal void Begin(string key, string requestHash, HttpResponse response)
    {
        _key = key;
        _requestHash = requestHash;
        _response = response;
    }

    internal Task<IdempotencyRecord?> FindAsync(string key, CancellationToken cancellationToken) =>
        _db.IdempotencyRecords.AsNoTracking().SingleOrDefaultAsync(record => record.Key == key, cancellationToken);

    internal static bool IsSuccess(int status) => status is >= 200 and < 300;

    /// <summary>The status of what a handler returned, also inside a <c>Results&lt;...&gt;</c> union.</summary>
    internal static int StatusOf(object? result) => Unwrap(result) switch
    {
        IStatusCodeHttpResult { StatusCode: { } status } => status,
        var other => throw new InvalidOperationException($"{other?.GetType().Name ?? "null"} has no status code; an endpoint with an idempotency key returns typed results."),
    };

    private static object? Unwrap(object? result)
    {
        while (result is INestedHttpResult nested)
        {
            result = nested.Result;
        }

        return result;
    }
}

/// <summary>
/// Another request with the same key was committed first. Thrown through the unit of work so that
/// everything this request wrote is rolled back; not a <see cref="DbUpdateException"/>, which handlers
/// translate into their own conflicts.
/// </summary>
internal sealed class IdempotencyKeyTakenException(Exception innerException)
    : Exception("Another request with this idempotency key was committed first.", innerException);
