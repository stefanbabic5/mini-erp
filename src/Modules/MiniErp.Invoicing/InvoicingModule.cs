using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using MiniErp.Invoicing.Invoices;
using MiniErp.Invoicing.Invoices.Pdf;
using MiniErp.Platform;
using MiniErp.Platform.Database;
using MiniErp.Platform.Printing;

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
        services.TryAddSingleton<HtmlToPdf>();
        services.AddSingleton<InvoicePdf>();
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
