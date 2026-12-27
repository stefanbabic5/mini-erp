namespace MiniErp.Platform.Amounts;

/// <summary>Rounding of money in RSD (BR-10).</summary>
public static class Money
{
    /// <summary>2 decimals, half away from zero.</summary>
    public static decimal Round(decimal amount) => decimal.Round(amount, 2, MidpointRounding.AwayFromZero);
}

/// <summary>
/// The one VAT calculation of the system (BR-10), so a sales order and its invoice cannot calculate differently.
/// </summary>
public static class Vat
{
    public static decimal Of(decimal net, decimal vatPercent) => Money.Round(net * vatPercent / 100m);

    /// <summary>
    /// VAT of a document: calculated and rounded once per rate, from the sum of the net amounts with that rate,
    /// as EN 16931 requires for invoices. Highest rate first. BC equivalent: VAT Amount Line.
    /// </summary>
    public static IReadOnlyList<VatRateAmounts> PerRate(IEnumerable<VatLine> lines) =>
        lines
            .GroupBy(line => (line.VatRate, line.VatPercent))
            .Select(rate =>
            {
                var net = rate.Sum(line => line.NetAmount);
                return new VatRateAmounts(rate.Key.VatRate, rate.Key.VatPercent, net, Of(net, rate.Key.VatPercent));
            })
            .OrderByDescending(rate => rate.VatPercent)
            .ToList();
}

/// <summary>What the calculation needs from a document line: its VAT category, its rate and its rounded net amount.</summary>
public sealed record VatLine(string VatRate, decimal VatPercent, decimal NetAmount);

/// <summary>The net amount and the VAT of all lines with one rate.</summary>
public sealed record VatRateAmounts(string VatRate, decimal VatPercent, decimal NetAmount, decimal VatAmount);
