using MiniErp.Platform.Database;

namespace MiniErp.Platform.Auditing;

/// <summary>
/// Whether a tenant's changes are recorded and for how long they are kept (BR-37). A tenant without a row has the
/// defaults, which the trigger and the clean-up in the database know too. BC: Change Log Setup.
/// </summary>
internal sealed class AuditSettings : ITenantOwned
{
    public const int DefaultKeepMonths = 12;

    /// <summary>So that nobody can remove a fresh trace by shortening the time.</summary>
    public const int MinKeepMonths = 6;

    public const int MaxKeepMonths = 120;

    /// <summary>The key. Set by the tenant interceptor when the row is inserted.</summary>
    public Guid TenantId { get; private set; }

    public bool IsEnabled { get; private set; } = true;

    public int KeepMonths { get; private set; } = DefaultKeepMonths;

    /// <summary>PostgreSQL's row version (xmin). Sent to clients as the ETag (ADR-0002).</summary>
    public uint Version { get; private set; }

    public void Change(bool isEnabled, int keepMonths)
    {
        IsEnabled = isEnabled;
        KeepMonths = keepMonths;
    }
}
