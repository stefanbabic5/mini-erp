namespace MiniErp.IntegrationTests;

/// <summary>A clock that always shows the same moment, so a test can put the API at, say, half past midnight.</summary>
internal sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
{
    public override DateTimeOffset GetUtcNow() => utcNow;
}

/// <summary>A clock that the test moves.</summary>
internal sealed class MovingTimeProvider(DateTimeOffset now) : TimeProvider
{
    public DateTimeOffset Now { get; set; } = now;

    public override DateTimeOffset GetUtcNow() => Now;
}
