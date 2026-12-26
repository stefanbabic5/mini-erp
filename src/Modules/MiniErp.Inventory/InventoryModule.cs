using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using MiniErp.Inventory.Adjustments;
using MiniErp.Inventory.Contracts;
using MiniErp.Inventory.Ledger;
using MiniErp.Inventory.Receipts;
using MiniErp.Inventory.Reservations;
using MiniErp.Inventory.Shipments;
using MiniErp.Inventory.Warehouses;
using MiniErp.Platform;
using MiniErp.Platform.Database;

namespace MiniErp.Inventory;

/// <summary>
/// Entry point of the Inventory module: the API host calls these two methods and nothing else.
/// </summary>
public static class InventoryModule
{
    public const string Name = "inventory";

    /// <summary>Registers the module's services in the dependency injection container.</summary>
    public static IServiceCollection AddInventoryModule(this IServiceCollection services)
    {
        services.AddModuleDbContext<InventoryDbContext>();
        services.AddScoped<IInventoryWarehouses, InventoryWarehouses>();
        services.AddScoped<IStockReservations, StockReservations>();
        services.AddScoped<IStockShipments, StockShipments>();
        return services;
    }

    /// <summary>Maps the module's endpoints under <c>/api/inventory</c>.</summary>
    public static IEndpointRouteBuilder MapInventoryModule(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapModuleGroup(Name)
            .MapWarehouseEndpoints()
            .MapReceiptEndpoints()
            .MapAdjustmentEndpoints()
            .MapBalanceEndpoints();

        return endpoints;
    }
}
