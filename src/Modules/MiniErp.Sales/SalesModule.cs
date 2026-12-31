using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using MiniErp.Platform;
using MiniErp.Platform.Database;
using MiniErp.Sales.Contracts;
using MiniErp.Sales.Customers;
using MiniErp.Sales.Orders;
using MiniErp.Sales.Payments;
using MiniErp.Sales.Shipments;

namespace MiniErp.Sales;

/// <summary>
/// Entry point of the Sales module: the API host calls these two methods and nothing else.
/// </summary>
public static class SalesModule
{
    public const string Name = "sales";

    /// <summary>Registers the module's services in the dependency injection container.</summary>
    public static IServiceCollection AddSalesModule(this IServiceCollection services)
    {
        services.AddModuleDbContext<SalesDbContext>();
        services.AddScoped<ISalesOrderInvoicing, SalesOrderInvoicing>();
        services.AddMetrics();
        services.AddSingleton<SalesMetrics>();
        return services;
    }

    /// <summary>Maps the module's endpoints under <c>/api/sales</c>.</summary>
    public static IEndpointRouteBuilder MapSalesModule(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapModuleGroup(Name)
            .MapCustomerEndpoints()
            .MapPaymentTermsEndpoints()
            .MapSalesOrderEndpoints()
            .MapSalesOrderLineEndpoints()
            .MapSalesOrderActionEndpoints()
            .MapShipmentEndpoints()
            .MapShipmentReversalEndpoints();

        return endpoints;
    }
}
