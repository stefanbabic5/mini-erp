using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using MiniErp.Invoicing.Contracts;
using MiniErp.Invoicing.CreditMemos;
using MiniErp.Invoicing.CreditMemos.Pdf;
using MiniErp.Invoicing.EInvoicing;
using MiniErp.Invoicing.Invoices;
using MiniErp.Invoicing.Invoices.Pdf;
using MiniErp.Platform;
using MiniErp.Platform.Database;
using MiniErp.Platform.Outbox;
using MiniErp.Platform.Printing;

namespace MiniErp.Invoicing;

/// <summary>
/// Entry point of the Invoicing module: the API host calls these methods and nothing else.
/// </summary>
public static class InvoicingModule
{
    public const string Name = "invoicing";

    /// <summary>Registers the module's services in the dependency injection container.</summary>
    public static IServiceCollection AddInvoicingModule(this IServiceCollection services)
    {
        services.AddModuleDbContext<InvoicingDbContext>();
        services.AddScoped<IInvoicedShipments, InvoicedShipments>();
        services.TryAddSingleton<HtmlToPdf>();
        services.AddSingleton<InvoicePdf>();
        services.AddSingleton<CreditMemoPdf>();
        return services;
    }

    /// <summary>
    /// Sends invoices to SEF (ADR-0021). Apart from the module's other services, because the migrator has neither the
    /// settings nor the encryption keys. The host registers Data Protection.
    /// </summary>
    public static IServiceCollection AddEInvoicing(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<EInvoicingOptions>()
            .Bind(configuration.GetSection(EInvoicingOptions.Section))
            .Validate(options => options.HasValidBaseUrl, $"{EInvoicingOptions.Section}:BaseUrl must be the address of SEF: https, or http on this computer.")
            .Validate(options => options.HasValidTimeout, $"{EInvoicingOptions.Section}:Timeout must be more than zero and at most a minute (hh:mm:ss).")
            .Validate(
                // Not IOptions<OutboxOptions>: that would report a wrong setting of the outbox a second time.
                options => options.FitsInto((configuration.GetSection(OutboxOptions.Section).Get<OutboxOptions>() ?? new OutboxOptions()).HandlerTimeout),
                $"{OutboxOptions.Section}:HandlerTimeout must be at least 5 seconds longer than {EInvoicingOptions.Section}:Timeout.")
            .ValidateOnStart();

        services.AddHttpClient<SefClient>((provider, http) =>
            {
                var options = provider.GetRequiredService<IOptions<EInvoicingOptions>>().Value;
                http.BaseAddress = options.BaseUrl;
                http.Timeout = options.Timeout;
                http.MaxResponseContentBufferSize = 10 * 1024 * 1024; // the longest answer is the list of a day's changes
            })
            // A redirect would carry the API key to another address.
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false })
            .RedactLoggedHeaders([SefClient.ApiKeyHeader]);

        services.AddMetrics();
        services.AddSingleton<EInvoicingMetrics>();
        services.AddSingleton<SefCircuits>();
        services.AddScoped<EInvoicingKeyProtector>();
        services.AddScoped<EInvoicingKeyReader>();
        services.AddScoped<EInvoiceStarter>();
        services.AddScoped<EInvoiceStatusChecker>();
        services.AddOutboxHandler<SubmitEInvoiceHandler>(SubmitEInvoice.MessageType);
        services.AddOutboxHandler<ReadStatusChangesHandler>(ReadStatusChanges.MessageType);
        services.AddOutboxHandler<CheckEInvoiceStatusHandler>(CheckEInvoiceStatus.MessageType);
        return services;
    }

    /// <summary>Maps the module's endpoints under <c>/api/invoicing</c>, and posting an invoice under its sales order.</summary>
    public static IEndpointRouteBuilder MapInvoicingModule(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapModuleGroup(Name)
            .MapInvoiceEndpoints()
            .MapCreditMemoEndpoints()
            .MapEInvoiceEndpoints()
            .MapEInvoiceStatusEndpoints()
            .MapCreditMemoEInvoiceEndpoints()
            .MapEInvoicingKeyEndpoints();
        endpoints.MapPostInvoice();

        return endpoints;
    }
}
