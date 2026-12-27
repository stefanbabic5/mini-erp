using MiniErp.Platform.Amounts;

namespace MiniErp.Sales.Orders;

/// <summary>
/// The amounts of a whole order in RSD (BR-10), calculated like an invoice's (<see cref="Vat.PerRate"/>). The
/// VAT can therefore differ by a few para from the sum of the lines' own VAT, which is only information. BC also
/// spreads that difference over the lines when the order is released.
/// </summary>
internal sealed record SalesOrderAmounts(decimal Net, decimal Vat, decimal Gross)
{
    /// <summary>The amounts, or null when they are too large to store.</summary>
    public static SalesOrderAmounts? Calculate(IEnumerable<VatLine> lines)
    {
        var rates = Platform.Amounts.Vat.PerRate(lines);
        var net = rates.Sum(rate => rate.NetAmount);
        var vat = rates.Sum(rate => rate.VatAmount);
        var gross = net + vat;
        return gross > SalesLineAmounts.Max ? null : new SalesOrderAmounts(net, vat, gross);
    }
}
