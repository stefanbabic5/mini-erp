namespace MiniErp.IntegrationTests;

/// <summary>A clock that always shows the same moment, so a test can put the API at, say, half past midnight.</summary>
internal sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
{
    public override DateTimeOffset GetUtcNow() => utcNow;
}
