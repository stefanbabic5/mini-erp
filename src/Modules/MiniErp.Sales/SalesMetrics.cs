using System.Diagnostics.Metrics;
using MiniErp.Platform;

namespace MiniErp.Sales;

/// <summary>What Sales counts for the people who run the system. Without the tenant (ADR-0028).</summary>
internal sealed class SalesMetrics(IMeterFactory meters)
{
    private readonly Counter<long> _ordersReleased = meters.Create($"{Telemetry.Prefix}Sales")
        .CreateCounter<long>("mini_erp.sales.orders_released", "{order}", "Orders released with their stock reserved.");

    /// <summary>After the commit: a release that is rolled back or repeated must not count.</summary>
    public void OrderReleased() => _ordersReleased.Add(1);
}
