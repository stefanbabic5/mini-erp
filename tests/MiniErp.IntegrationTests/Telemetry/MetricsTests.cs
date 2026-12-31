using System.Collections.Concurrent;
using System.Net;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using MiniErp.IntegrationTests.Sales;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using Shouldly;
using static MiniErp.IntegrationTests.Sales.SalesOrderTestData;

namespace MiniErp.IntegrationTests.Telemetry;

/// <summary>
/// The metrics of mini-erp itself (specification §9, ADR-0028). How long a submission took is tested in
/// <see cref="Invoicing.EInvoiceTests"/>, with the other attempts to send invoices.
/// </summary>
public class MetricsTests(ApiFactory api)
{
    private const string OrdersReleased = "mini_erp.sales.orders_released";

    private readonly SalesOrderTestData _orders = new(api);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_released_order_is_counted_once_and_a_refused_release_is_not()
    {
        await using var host = api.WithWebHostBuilder(_ => { });
        using var measured = new CollectedMeasurements(host.Services);
        var company = await _orders.CreateCompanyAsync();
        var item = await _orders.CreateItemWithStockAsync(company, "BOLT", 5m);
        var covered = await _orders.CreateOrderAsync(company, (item, 5m));
        var tooMuch = await _orders.CreateOrderAsync(company, (item, 1m));
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", TestTokens.For(company.Tenant, "Sales"));
        client.DefaultRequestHeaders.Add("Idempotency-Key", "one release");

        (await ReleaseAsync(client, covered.Id, covered.ETag)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await ReleaseAsync(client, covered.Id, covered.ETag)).StatusCode.ShouldBe(HttpStatusCode.OK); // the stored answer
        client.DefaultRequestHeaders.Remove("Idempotency-Key");
        (await ReleaseAsync(client, tooMuch.Id, tooMuch.ETag)).StatusCode.ShouldBe(HttpStatusCode.Conflict);

        var (name, value, tags) = measured.All.ShouldHaveSingleItem();
        (name, value).ShouldBe((OrdersReleased, 1));
        tags.ShouldBeEmpty(); // no tenant
    }

    [Fact]
    public async Task The_api_exports_its_own_metrics()
    {
        var exported = new Names();
        await using var host = api.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.ConfigureOpenTelemetryMeterProvider(metrics => metrics.AddReader(new BaseExportingMetricReader(exported)))));
        var company = await _orders.CreateCompanyAsync();
        var order = await _orders.CreateOrderAsync(company, (await _orders.CreateItemWithStockAsync(company, "BOLT", 5m), 5m));
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", TestTokens.For(company.Tenant, "Sales"));

        (await ReleaseAsync(client, order.Id, order.ETag)).StatusCode.ShouldBe(HttpStatusCode.OK);
        host.Services.GetRequiredService<MeterProvider>().ForceFlush();

        exported.All.Keys.ShouldContain(OrdersReleased);
    }

    private sealed class Names : BaseExporter<Metric>
    {
        public ConcurrentDictionary<string, bool> All { get; } = new();

        public override ExportResult Export(in Batch<Metric> batch)
        {
            foreach (var metric in batch)
            {
                All[metric.Name] = true;
            }

            return ExportResult.Success;
        }
    }
}
