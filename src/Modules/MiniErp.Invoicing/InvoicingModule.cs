using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using MiniErp.Invoicing.Invoices;
using MiniErp.Platform;
using MiniErp.Platform.Database;

namespace MiniErp.Invoicing;

/// <summary>
/// Entry point of the Invoicing module: the API host calls these two methods and nothing else.
/// </summary>
public static class InvoicingModule
{
    public const string Name = "invoicing";

    /// <summary>Registers the module's services in the dependency injection container.</summary>
    public static IServiceCollection AddInvoicingModule(this IServiceCollection services)
    {
        services.AddModuleDbContext<InvoicingDbContext>();
        return services;
    }

    /// <summary>Maps the module's endpoints under <c>/api/invoicing</c>, and posting an invoice under its sales order.</summary>
    public static IEndpointRouteBuilder MapInvoicingModule(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapModuleGroup(Name)
            .MapInvoiceEndpoints();
        endpoints.MapPostInvoice();

        return endpoints;
    }
}
