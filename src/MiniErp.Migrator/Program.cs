using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using MiniErp.Platform.Database;

namespace MiniErp.Migrator;

/// <summary>
/// Brings the database schema up to date: <c>dotnet run --project src/MiniErp.Migrator</c>.
/// Settings come from appsettings.json next to the executable, appsettings.&lt;environment&gt;.json,
/// environment variables (<c>ConnectionStrings__MiniErpMigrations</c>) and the command line.
/// </summary>
/// <remarks>
/// A named class rather than top-level statements: the API's top-level <c>Program</c> is public
/// (for the integration tests' WebApplicationFactory), and the tests reference both projects.
/// </remarks>
internal static class Program
{
    private static async Task Main(string[] args)
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
        {
            Args = args,
            ContentRootPath = AppContext.BaseDirectory,
        });

        builder.Services.AddMiniErpMigrator(builder.Configuration);

        using var host = builder.Build();
        await host.Services.MigrateModuleDatabasesAsync();
    }
}
