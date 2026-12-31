using MiniErp.Platform.Database;

namespace MiniErp.Platform.Auditing;

/// <summary>
/// One changed row: who, when, and the old and the new values (BR-36). Written only by the trigger
/// <c>platform.record_change</c>, in the transaction of the change (ADR-0030); the application may only read it.
/// BC: Change Log Entry.
/// </summary>
internal sealed class AuditEntry : ITenantOwned
{
    public Guid Id { get; private set; }

    public Guid TenantId { get; private set; }

    public DateTimeOffset ChangedAt { get; private set; }

    /// <summary>
    /// <c>Request</c>: a user of the API. <c>Background</c>: an outbox message. <c>Database</c>: a change past the
    /// application, of which only the login is known.
    /// </summary>
    public string Origin { get; private set; } = string.Empty;

    public string? UserId { get; private set; }

    public string? UserName { get; private set; }

    /// <summary>The login of the database connection.</summary>
    public string DatabaseUser { get; private set; } = string.Empty;

    /// <summary>With its schema, for example <c>sales.customers</c>.</summary>
    public string TableName { get; private set; } = string.Empty;

    /// <summary>The key of the row, without the tenant. Parts are separated by a slash (<c>INV/2026</c>).</summary>
    public string RowId { get; private set; } = string.Empty;

    /// <summary>The document of a changed line.</summary>
    public Guid? ParentId { get; private set; }

    /// <summary><c>Insert</c>, <c>Update</c> or <c>Delete</c>.</summary>
    public string Action { get; private set; } = string.Empty;

    /// <summary>JSON: <c>{"unit_price": {"old": 100.00, "new": 120.00}}</c>, or <c>{"hidden": true}</c> for a secret or a picture.</summary>
    public string Changes { get; private set; } = string.Empty;
}
