namespace MiniErp.Sales.Orders;

/// <summary>
/// The amounts of a whole order in RSD (BR-10). VAT is calculated once per rate, from the sum of the net
/// amounts with that rate, as on an invoice (EN 16931). It can therefore differ by a few para from the sum of
/// the lines' own VAT, which is only information.
/// BC equivalent: VAT Amount Line, which also spreads the difference over the lines when the order is released.
/// </summary>
internal sealed record SalesOrderAmounts(decimal Net, decimal Vat, decimal Gross)
{
    /// <summary>The amounts, or null when they are too large to store.</summary>
    public static SalesOrderAmounts? Calculate(IEnumerable<(decimal Net, decimal VatPercent)> lines)
    {
        var net = 0m;
        var vat = 0m;
        foreach (var rate in lines.GroupBy(line => line.VatPercent))
        {
            var rateNet = rate.Sum(line => line.Net);
            net += rateNet;
            vat += SalesLineAmounts.VatOf(rateNet, rate.Key);
        }

        var gross = net + vat;
        return gross > SalesLineAmounts.Max ? null : new SalesOrderAmounts(net, vat, gross);
    }
}
