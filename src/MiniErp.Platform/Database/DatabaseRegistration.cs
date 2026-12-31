using System.Diagnostics;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using MiniErp.Platform.Companies;
using MiniErp.Platform.Idempotency;
using MiniErp.Platform.Numbering;
using MiniErp.Platform.Outbox;
using MiniErp.Platform.Security;
using Npgsql;

namespace MiniErp.Platform.Database;

public static class DatabaseRegistration
{
    /// <summary>
    /// Name of the API's connection string in configuration (<c>ConnectionStrings:MiniErp</c>). It logs in
    /// as the application role, which may read and write rows but never change the schema (ADR-0012).
    /// </summary>
    public const string ConnectionStringName = "MiniErp";

    /// <summary>
    /// How many connections one copy of the API opens at most, unless the connection string says otherwise. Far below what
    /// PostgreSQL accepts (100), so a request waits for a free connection and is not refused. The load test chose it: with
    /// more, invoices that wait for their number (ADR-0009) fill the pool, and everything is slower (load/README.md).
    /// </summary>
    private const int MaxPoolSize = 30;

    /// <summary>Health check tag for checks that decide whether the API can take traffic.</summary>
    public const string ReadyTag = "ready";

    /// <summary>
    /// Registers one shared <see cref="NpgsqlDataSource"/> (the connection pool) for the whole
    /// application, the tenant guard for SaveChanges, a readiness health check, and Platform's
    /// own tables (number series). The pool connects with the connection string named
    /// <paramref name="connectionStringName"/>: the API's by default, the owner's in the migrator.
    /// </summary>
    public static IServiceCollection AddMiniErpDatabase(
        this IServiceCollection services, IConfiguration configuration, string connectionStringName = ConnectionStringName)
    {
        var connectionString = configuration.GetConnectionString(connectionStringName);
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new InvalidOperationException(
                $"Connection string '{connectionStringName}' is missing. Set ConnectionStrings:{connectionStringName} " +
                $"in appsettings.Development.json or the ConnectionStrings__{connectionStringName} environment variable.");
        }

        // Only commands that belong to a request or to a message become spans. The dispatcher looks for messages every few
        // seconds, and a trace for every look would bury the others. An opened connection has no such filter, so it is
        // never a span: while PostgreSQL is down, every look tries to open one.
        // The limit comes first in the connection string, because the last value of a setting counts.
        services.AddNpgsqlDataSource($"Maximum Pool Size={MaxPoolSize};{connectionString}", dataSource => dataSource.ConfigureTracing(tracing => tracing
            .ConfigureCommandFilter(command => Activity.Current is not null && command.CommandText != DatabaseSession.IdentifySql)
            .ConfigureBatchFilter(_ => Activity.Current is not null)
            .EnablePhysicalOpenTracing(false)));
        services.AddSingleton<ModuleDbContextRegistry>();
        services.AddScoped<TenantSaveChangesInterceptor>();
        services.AddHttpContextAccessor();
        services.TryAddScoped<MessageTenant>();
        services.AddScoped<DatabaseSession>();
        services.AddScoped(provider => new CrossModuleTransaction(provider.GetRequiredService<DatabaseSession>()));

        services.AddHealthChecks()
            .AddCheck<DatabaseHealthCheck>("database", HealthStatus.Unhealthy, [ReadyTag]);

        services.AddModuleDbContext<PlatformDbContext>();
        services.AddScoped<INumberSeriesService, NumberSeriesService>();
        services.AddScoped<IGaplessNumberSeries, GaplessNumberSeries>();
        services.AddScoped<IOwnCompany, OwnCompanyReader>();
        // The migrator registers no clock of its own, and the container checks every constructor in Development.
        services.TryAddSingleton(TimeProvider.System);
        services.AddScoped<IOutbox, Outbox.Outbox>();
        services.AddScoped(provider => new IdempotentResponse(
            provider.GetRequiredService<PlatformDbContext>(),
            provider.GetRequiredService<CrossModuleTransaction>(),
            provider.GetRequiredService<IOptions<JsonOptions>>()));

        return services;
    }

    /// <summary>
    /// Registers a module's DbContext on the shared connection pool, with snake_case names and
    /// the tenant guard, and records it so the migrator applies its migrations (ADR-0012).
    /// </summary>
    public static IServiceCollection AddModuleDbContext<TContext>(this IServiceCollection services)
        where TContext : ModuleDbContext
    {
        services.AddDbContext<TContext>((provider, options) => options
            .UseNpgsql(provider.GetRequiredService<NpgsqlDataSource>())
            .UseSnakeCaseNamingConvention()
            .AddInterceptors(provider.GetRequiredService<TenantSaveChangesInterceptor>(), provider.GetRequiredService<DatabaseSession>()));

        ModuleDbContextRegistry.Register<TContext>(services);
        return services;
    }

    /// <summary>
    /// Applies pending migrations of every registered module DbContext, one after another. Only
    /// MiniErp.Migrator calls this, connected as the owner role; the API never changes the schema.
    /// </summary>
    public static async Task MigrateModuleDatabasesAsync(this IServiceProvider services, CancellationToken cancellationToken = default)
    {
        await using var scope = services.CreateAsyncScope();
        var registry = scope.ServiceProvider.GetRequiredService<ModuleDbContextRegistry>();

        foreach (var contextType in registry.ContextTypes)
        {
            var context = (DbContext)scope.ServiceProvider.GetRequiredService(contextType);
            await context.Database.MigrateAsync(cancellationToken);
        }
    }
}

/// <summary>The module DbContext types registered in this application, in registration order.</summary>
internal sealed class ModuleDbContextRegistry(IEnumerable<ModuleDbContextRegistry.Entry> entries)
{
    internal sealed record Entry(Type ContextType);

    public IReadOnlyList<Type> ContextTypes { get; } = entries.Select(entry => entry.ContextType).ToList();

    public static void Register<TContext>(IServiceCollection services) where TContext : ModuleDbContext =>
        services.AddSingleton(new Entry(typeof(TContext)));
}
