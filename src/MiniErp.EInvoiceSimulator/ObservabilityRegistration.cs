using Npgsql;
using OpenTelemetry;
using OpenTelemetry.Logs;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace MiniErp.EInvoiceSimulator;

/// <summary>
/// Logs and traces of the simulator, so that one trace shows a request from both sides (ADR-0028). They are exported
/// only when an OTLP endpoint is configured. The API has its own registration: the two share no code (ADR-0020).
/// </summary>
internal static class ObservabilityRegistration
{
    public const string ServiceName = "e-invoice-simulator";

    public static void AddObservability(this WebApplicationBuilder builder)
    {
        builder.Logging.AddOpenTelemetry(logging => logging.IncludeFormattedMessage = true);

        var openTelemetry = builder.Services.AddOpenTelemetry()
            .ConfigureResource(resource => resource.AddService(ServiceName))
            .WithTracing(tracing => tracing
                .AddAspNetCoreInstrumentation()
                .AddNpgsql());

        if (!string.IsNullOrWhiteSpace(builder.Configuration["OTEL_EXPORTER_OTLP_ENDPOINT"]))
        {
            openTelemetry.UseOtlpExporter();
        }
    }
}
