namespace MiniErp.Platform;

/// <summary>Names of what mini-erp measures itself (ADR-0028). The API exports everything that begins with <see cref="Prefix"/>.</summary>
public static class Telemetry
{
    public const string Prefix = "MiniErp.";

    /// <summary>The spans of the outbox: one for every attempt of a message.</summary>
    internal const string Outbox = Prefix + "Outbox";
}
