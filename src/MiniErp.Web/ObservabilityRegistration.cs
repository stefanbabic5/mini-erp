using OpenTelemetry;
using OpenTelemetry.Logs;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace MiniErp.Web;

/// <summary>
/// Logs and traces of this program. A trace begins here and continues in the API (ADR-0028): without this registration the
/// API would be told that the trace is not recorded, and would not record its own part either. They are exported only when
/// an OTLP endpoint is configured.
/// </summary>
internal static class ObservabilityRegistration
{
    public const string ServiceName = "mini-erp-web";

    public static void AddObservability(this WebApplicationBuilder builder)
    {
        builder.Logging.AddOpenTelemetry(logging => logging.IncludeFormattedMessage = true);

        var openTelemetry = builder.Services.AddOpenTelemetry()
            .ConfigureResource(resource => resource.AddService(ServiceName))
            .WithTracing(tracing => tracing
                .AddAspNetCoreInstrumentation()
                .AddHttpClientInstrumentation());

        if (!string.IsNullOrWhiteSpace(builder.Configuration["OTEL_EXPORTER_OTLP_ENDPOINT"]))
        {
            openTelemetry.UseOtlpExporter();
        }
    }
}
