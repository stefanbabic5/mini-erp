namespace MiniErp.Platform.Outbox;

/// <summary>Settings of the dispatcher, from the configuration section <c>Outbox</c>. Every one has a default.</summary>
internal sealed class OutboxOptions
{
    public const string Section = "Outbox";

    /// <summary>How long an idle dispatcher waits before it looks for messages again.</summary>
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>After this many failed attempts a message is failed. Eight take about 20 minutes.</summary>
    public int MaxAttempts { get; set; } = 8;

    /// <summary>How long one attempt may take.</summary>
    public TimeSpan HandlerTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>An hour is far more than either time needs. The limit is there because .NET reads "60" as 60 days.</summary>
    public bool IsValid => IsUpToAnHour(PollInterval) && IsUpToAnHour(HandlerTimeout) && MaxAttempts is >= 1 and <= 30;

    private static bool IsUpToAnHour(TimeSpan time) => time > TimeSpan.Zero && time <= TimeSpan.FromHours(1);
}
