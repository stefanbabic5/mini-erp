using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MiniErp.Catalog;
using MiniErp.Inventory;
using MiniErp.Invoicing;
using MiniErp.Platform.Database;
using MiniErp.Platform.Security;
using MiniErp.Sales;

namespace MiniErp.Migrator;

/// <summary>
/// What the migrator needs to apply every module's migrations. The integration tests call this
/// too, so they build their database exactly as a developer does.
/// </summary>
public static class MigratorRegistration
{
    /// <summary>
    /// Name of the owner's connection string (<c>ConnectionStrings:MiniErpMigrations</c>). The owner
    /// creates and changes tables; only the migrator reads this setting.
    /// </summary>
    public const string ConnectionStringName = "MiniErpMigrations";

    /// <summary>
    /// Registers the database on the owner's connection and every module's DbContext. A module
    /// added to the API must be added here too, or its tables are never created.
    /// </summary>
    public static IServiceCollection AddMiniErpMigrator(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddMiniErpDatabase(configuration, ConnectionStringName);

        // Module DbContexts take a tenant context; migrations never read it.
        services.AddSingleton<ITenantContext, NoTenantContext>();

        services
            .AddCatalogModule()
            .AddInventoryModule()
            .AddSalesModule()
            .AddInvoicingModule();

        return services;
    }
}
