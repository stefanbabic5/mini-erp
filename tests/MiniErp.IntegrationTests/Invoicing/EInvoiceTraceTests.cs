using System.Diagnostics;
using System.Net;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using MiniErp.IntegrationTests.Telemetry;
using OpenTelemetry.Trace;
using Shouldly;
using static MiniErp.IntegrationTests.Invoicing.InvoiceTestData;

namespace MiniErp.IntegrationTests.Invoicing;

public partial class EInvoiceTests
{
    /// <summary>
    /// The acceptance criterion of phase 4 (ADR-0028). The simulator listens on a real port here: the trace travels in a
    /// header that only the real HTTP handler of .NET adds.
    /// </summary>
    [Fact]
    public async Task One_trace_connects_the_posting_of_an_invoice_with_the_request_at_the_simulator()
    {
        using var simulatorSpans = new CollectedSpans();
        await using var simulator = Simulator().WithWebHostBuilder(builder => builder.ConfigureTestServices(Collect(simulatorSpans)));
        simulator.UseKestrel(0);
        simulator.StartServer();
        var address = simulator.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();

        using var spans = new CollectedSpans();
        await using var host = api.WithWebHostBuilder(builder => builder
            .UseSetting("EInvoicing:BaseUrl", address)
            .ConfigureTestServices(Collect(spans)));
        var (company, _) = await CreateSellerAsync();
        await EnterKeyAsync(company);
        var order = await _invoices.ShippedOrderAsync(company, (await _invoices.CreateItemAsync(company, "BOLT", 1m, "Standard"), 1m));
        using var finance = ClientFor(host, company.Tenant, "Finance");

        (await InvoiceAsync(finance, order, null, (order.Lines[0].Id, 1m))).StatusCode.ShouldBe(HttpStatusCode.Created);
        await AttemptAsync(host);

        var posting = await spans.SingleAsync(
            s => s.Kind == ActivityKind.Server && $"/api/sales/orders/{order.Id}/invoices".Equals(s.GetTagItem("url.path")), Ct);
        spans.Where(s => s.Source.Name == "Npgsql" && s.TraceId == posting.TraceId && s.ParentSpanId == posting.SpanId).ShouldNotBeEmpty();
        var message = await spans.SingleAsync(s => s.Kind == ActivityKind.Consumer && s.TraceId == posting.TraceId, Ct);
        message.ParentSpanId.ShouldBe(posting.SpanId);
        var request = await spans.SingleAsync(s => s.Source.Name == "System.Net.Http" && s.TraceId == posting.TraceId, Ct);
        request.ParentSpanId.ShouldBe(message.SpanId);
        var received = await simulatorSpans.SingleAsync(s => s.Kind == ActivityKind.Server && s.ParentSpanId == request.SpanId, Ct);
        received.TraceId.ShouldBe(posting.TraceId);
        simulatorSpans.Where(s => s.Source.Name == "Npgsql" && s.ParentSpanId == received.SpanId).ShouldNotBeEmpty();
    }

    private static Action<IServiceCollection> Collect(CollectedSpans spans) =>
        services => services.ConfigureOpenTelemetryTracerProvider(tracing => tracing.AddProcessor(spans));
}
