using System.Text.Json.Serialization;
using Scalar.AspNetCore;

namespace MiniErp.EInvoiceSimulator;

/// <summary>
/// Stands in for SEF, the Serbian e-invoice system (ADR-0020): <c>dotnet run --project src/MiniErp.EInvoiceSimulator</c>.
/// For development and tests only. It accepts every API key, and anyone who reaches it can change its settings.
/// </summary>
internal sealed class Program
{
    public const string ConnectionStringName = "Simulator";

    private static async Task Main(string[] args)
    {
        var builder = WebApplication.CreateBuilder(args);

        var connectionString = builder.Configuration.GetConnectionString(ConnectionStringName)
            ?? throw new InvalidOperationException($"The connection string '{ConnectionStringName}' is missing.");
        var settings = builder.Configuration.GetSection(SimulatorSettings.SectionName).Get<SimulatorSettings>() ?? new SimulatorSettings();
        if (settings.FindError() is { } error)
        {
            throw new InvalidOperationException($"The section '{SimulatorSettings.SectionName}' of the configuration is not valid: {error}");
        }

        builder.AddObservability();
        builder.Services.AddNpgsqlDataSource(connectionString);
        builder.Services.AddSingleton<InvoiceStore>();
        builder.Services.AddSingleton(new CurrentSettings(settings));
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddSingleton(Random.Shared);
        builder.Services.AddProblemDetails();
        builder.Services.AddOpenApi();

        // An unreadable request is answered with 400 in Development too, where the default is an exception.
        builder.Services.Configure<RouteHandlerOptions>(options => options.ThrowOnBadRequest = false);
        builder.Services.ConfigureHttpJsonOptions(options =>
            options.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));

        var app = builder.Build();
        await app.Services.GetRequiredService<InvoiceStore>().CreateTableAsync();

        app.UseExceptionHandler();
        if (app.Environment.IsDevelopment())
        {
            app.MapOpenApi();
            app.MapScalarApiReference();
        }

        // Only the API of SEF fails on purpose, never the endpoints that control the simulator.
        app.UseWhen(
            context => context.Request.Path.StartsWithSegments(SefEndpoints.PathPrefix),
            sef => sef.UseMiddleware<PlannedFailures>());

        app.MapSefEndpoints();
        app.MapControlEndpoints();

        await app.RunAsync();
    }
}
