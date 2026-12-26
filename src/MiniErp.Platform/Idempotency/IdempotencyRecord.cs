using MiniErp.Platform.Database;

namespace MiniErp.Platform.Idempotency;

/// <summary>
/// The answer to one successful request that carried an <c>Idempotency-Key</c> (BR-14, ADR-0015). Written in
/// the transaction of the work itself, so a record exists exactly when the work was committed. Never changed.
/// </summary>
internal sealed class IdempotencyRecord : ITenantOwned
{
    public const int MaxKeyLength = 100;

    public const string PrimaryKey = "pk_idempotency_records";

    // For EF Core, which materialises rows through this constructor and private setters.
    private IdempotencyRecord()
    {
        Key = string.Empty;
        RequestHash = string.Empty;
    }

    public IdempotencyRecord(string key, string requestHash, int responseStatus, string? responseBody, string? location, string? eTag)
    {
        Key = key;
        RequestHash = requestHash;
        ResponseStatus = responseStatus;
        ResponseBody = responseBody;
        ResponseLocation = location;
        ResponseETag = eTag;
        CreatedAt = DateTimeOffset.UtcNow;
    }

    /// <summary>Set by the tenant interceptor when the row is inserted.</summary>
    public Guid TenantId { get; private set; }

    /// <summary>Chosen by the client, one per attempt to do something; the same for every repeat of it.</summary>
    public string Key { get; private set; }

    /// <summary>SHA-256 of the method, the path and the body: tells a repeat from another request.</summary>
    public string RequestHash { get; private set; }

    public int ResponseStatus { get; private set; }

    /// <summary>The JSON body; null when the response had none.</summary>
    public string? ResponseBody { get; private set; }

    public string? ResponseLocation { get; private set; }

    public string? ResponseETag { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }
}
