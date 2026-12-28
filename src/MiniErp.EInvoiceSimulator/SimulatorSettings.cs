using System.Text.Json.Serialization;

namespace MiniErp.EInvoiceSimulator;

/// <summary>
/// How badly the simulator behaves and how the simulated buyer decides. The configuration gives the values at
/// the start; <c>PATCH /simulator/settings</c> changes them until the next restart. Rates are from 0 to 1.
/// </summary>
internal sealed record SimulatorSettings
{
    public const string SectionName = "Simulator";

    /// <summary>The share of requests refused with 503 before anything is done.</summary>
    public double FailureRate { get; init; }

    /// <summary>The share of requests that are carried out, but whose answer never arrives.</summary>
    public double LostResponseRate { get; init; }

    /// <summary>The share of invoices that the simulated buyer rejects. It approves the others.</summary>
    public double RejectionRate { get; init; }

    /// <summary>How long every answer is held back after the work is done.</summary>
    public int LatencyMilliseconds { get; init; }

    /// <summary>How long after it was received the simulated buyer decides about an invoice.</summary>
    public int DecisionDelaySeconds { get; init; }

    /// <summary>What is wrong with these settings, or null. Written so that NaN is refused too.</summary>
    public string? FindError() => this switch
    {
        { FailureRate: not (>= 0 and <= 1) } => $"{nameof(FailureRate)} must be from 0 to 1.",
        { LostResponseRate: not (>= 0 and <= 1) } => $"{nameof(LostResponseRate)} must be from 0 to 1.",
        { RejectionRate: not (>= 0 and <= 1) } => $"{nameof(RejectionRate)} must be from 0 to 1.",
        { LatencyMilliseconds: not (>= 0 and <= 60_000) } => $"{nameof(LatencyMilliseconds)} must be from 0 to 60000.",
        { DecisionDelaySeconds: not (>= 0 and <= 86_400) } => $"{nameof(DecisionDelaySeconds)} must be from 0 to 86400.",
        _ when FailureRate + LostResponseRate > 1 => $"{nameof(FailureRate)} and {nameof(LostResponseRate)} together must not be more than 1.",
        _ => null,
    };
}

/// <summary>A change of the settings: a value that is not given stays as it is, an unknown name is refused.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record SettingsChange(
    double? FailureRate,
    double? LostResponseRate,
    double? RejectionRate,
    int? LatencyMilliseconds,
    int? DecisionDelaySeconds)
{
    public SimulatorSettings ApplyTo(SimulatorSettings settings) => new()
    {
        FailureRate = FailureRate ?? settings.FailureRate,
        LostResponseRate = LostResponseRate ?? settings.LostResponseRate,
        RejectionRate = RejectionRate ?? settings.RejectionRate,
        LatencyMilliseconds = LatencyMilliseconds ?? settings.LatencyMilliseconds,
        DecisionDelaySeconds = DecisionDelaySeconds ?? settings.DecisionDelaySeconds,
    };
}

/// <summary>The settings in use, shared by all requests.</summary>
internal sealed class CurrentSettings(SimulatorSettings initial)
{
    private readonly Lock _lock = new();
    private volatile SimulatorSettings _value = initial;

    public SimulatorSettings Value => _value;

    /// <summary>Applies the change, or changes nothing and returns what is wrong with it.</summary>
    public string? Change(SettingsChange change)
    {
        // The lock keeps two changes at the same time from undoing each other.
        lock (_lock)
        {
            var changed = change.ApplyTo(_value);
            var error = changed.FindError();
            if (error is null)
            {
                _value = changed;
            }

            return error;
        }
    }
}
