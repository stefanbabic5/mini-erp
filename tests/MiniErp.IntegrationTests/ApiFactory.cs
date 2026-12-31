using System.Net.Http.Headers;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using MiniErp.Migrator;
using MiniErp.Platform;
using MiniErp.Platform.Database;
using MiniErp.Platform.Outbox;
using Npgsql;
using Testcontainers.PostgreSql;

[assembly: AssemblyFixture(typeof(MiniErp.IntegrationTests.ApiFactory))]

namespace MiniErp.IntegrationTests;

/// <summary>
/// Starts one PostgreSQL container for the whole test run, set up like compose.yaml: the same
/// image, the same init script creating the application role, the migrations applied by the
/// migrator as the owner. Hosts the real API in memory, connected as the application role and
/// trusting <see cref="TestTokens"/> instead of Keycloak. Tests receive it through their constructor.
/// </summary>
public sealed class ApiFactory : WebApplicationFactory<Program>, IAsyncLifetime
{
    private const string ApplicationRole = "mini_erp_app";
    private const string ApplicationRolePassword = "mini_erp_app_test";
    private const string SimulatorRole = "e_invoice_simulator";
    private const string SimulatorRolePassword = "e_invoice_simulator_test";

    // Same image and init script as compose.yaml, so tests run against the database used locally.
    // The script is copied next to the test assembly by the project file.
    private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder("postgres:18.7-alpine")
        .WithDatabase("mini_erp")
        .WithUsername("mini_erp")
        .WithPassword("mini_erp_test")
        .WithEnvironment("MINI_ERP_APP_PASSWORD", ApplicationRolePassword)
        .WithEnvironment("E_INVOICE_SIMULATOR_PASSWORD", SimulatorRolePassword)
        .WithResourceMapping(new DirectoryInfo(Path.Combine(AppContext.BaseDirectory, "postgres-init")), "/docker-entrypoint-initdb.d/")
        .Build();

    private readonly string _keyDirectory = Directory.CreateTempSubdirectory("mini-erp-tests-").FullName;

    public async ValueTask InitializeAsync()
    {
        await _postgres.StartAsync();
        await MigrateAsOwnerAsync();

        // Start the API once, here, before any test runs. Otherwise the first parallel tests each
        // trigger the lazy server start and two hosts start at the same time.
        _ = Server;
    }

    /// <summary>The API's connection string: the test database, logged in as the application role.</summary>
    internal string ApplicationConnectionString => new NpgsqlConnectionStringBuilder(_postgres.GetConnectionString())
    {
        Username = ApplicationRole,
        Password = ApplicationRolePassword,

        // Below what PostgreSQL accepts (100, a few of them reserved for superusers), so parallel tests wait
        // for a free connection. Npgsql's default of 100 would let them ask for more than there are.
        MaxPoolSize = 80,
    }.ConnectionString;

    /// <summary>The database of the e-invoice simulator, on the same server as in compose.yaml.</summary>
    internal string SimulatorConnectionString => new NpgsqlConnectionStringBuilder(_postgres.GetConnectionString())
    {
        Database = SimulatorRole,
        Username = SimulatorRole,
        Password = SimulatorRolePassword,
        MaxPoolSize = 10,
    }.ConnectionString;

    // The same code as `dotnet run --project src/MiniErp.Migrator`, on the owner's connection.
    private async Task MigrateAsOwnerAsync()
    {
        await using var services = CreateMigratorServices(OwnerConnectionString);
        await services.MigrateModuleDatabasesAsync();
    }

    /// <summary>The test database, logged in as its owner. Only for tests of the migrations themselves.</summary>
    internal string OwnerConnectionString => _postgres.GetConnectionString();

    /// <summary>
    /// A connection of the application role that works for the tenant, for raw SQL in tests. It says nothing about the user,
    /// so what it changes is recorded as changed past the application (ADR-0030).
    /// </summary>
    internal async Task<NpgsqlConnection> OpenConnectionForAsync(Guid tenant, CancellationToken cancellationToken)
    {
        var connection = await Services.GetRequiredService<NpgsqlDataSource>().OpenConnectionAsync(cancellationToken);
        await using var command = new NpgsqlCommand("SELECT set_config('app.tenant_id', $1, false)", connection);
        command.Parameters.Add(new() { Value = tenant.ToString() });
        await command.ExecuteNonQueryAsync(cancellationToken);
        return connection;
    }

    internal static ServiceProvider CreateMigratorServices(string ownerConnectionString)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                [$"ConnectionStrings:{MigratorRegistration.ConnectionStringName}"] = ownerConnectionString,
            })
            .Build();

        return new ServiceCollection()
            .AddMiniErpMigrator(configuration)
            .BuildServiceProvider();
    }

    /// <summary>For a test that migrates one module alone: its triggers call a function of Platform (ADR-0030).</summary>
    internal static Task MigratePlatformAsync(IServiceProvider scope, CancellationToken cancellationToken) =>
        scope.GetRequiredService<PlatformDbContext>().Database.MigrateAsync(cancellationToken);

    /// <summary>A client that sends a token for the given tenant and roles.</summary>
    public HttpClient CreateClientFor(Guid tenantId, params string[] roles) =>
        CreateClientWithToken(TestTokens.For(tenantId, roles));

    public HttpClient CreateClientWithToken(string token)
    {
        var client = CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Development");
        builder.UseSetting($"ConnectionStrings:{DatabaseRegistration.ConnectionStringName}", ApplicationConnectionString);

        // Not in the profile of whoever runs the tests, and one folder for all hosts: one encrypts what another reads.
        builder.UseSetting("DataProtection:KeyDirectory", _keyDirectory);

        // Many tests at once share the limit of requests without a token. RateLimitTests set their own.
        builder.UseSetting("RateLimiting:Burst", "100000");

        // No dispatcher in the hosts of the tests. They share one database, so each would take the messages of other
        // tests, and some have their clock in another year. Single: the API must register one.
        builder.ConfigureTestServices(services =>
            services.Remove(services.Single(service => service.ImplementationType == typeof(OutboxDispatcher))));

        builder.ConfigureTestServices(services =>
            services.PostConfigure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme, options =>
            {
                // A fixed configuration instead of Keycloak's discovery document: the API
                // validates tokens exactly as in production, only against the test issuer and key.
                // The handler reads keys through ConfigurationManager (which would call Keycloak),
                // so the test configuration is served by a static one.
                var configuration = new OpenIdConnectConfiguration { Issuer = TestTokens.Issuer };
                configuration.SigningKeys.Add(TestTokens.SigningKey);
                options.Configuration = configuration;
                options.ConfigurationManager = new StaticConfigurationManager<OpenIdConnectConfiguration>(configuration);
                options.TokenValidationParameters.ValidIssuer = TestTokens.Issuer;
                options.TokenValidationParameters.ValidAudience = TestTokens.Audience;
            }));
    }

    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();
        await _postgres.DisposeAsync();
        Directory.Delete(_keyDirectory, recursive: true);
    }
}
