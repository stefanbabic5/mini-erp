namespace MiniErp.Sales.Orders;

/// <summary>
/// The amounts of one line in RSD (BR-10): the net amount is rounded, VAT is calculated from it and
/// rounded too, both to 2 decimals and away from zero.
/// </summary>
internal sealed record SalesLineAmounts(decimal Net, decimal Vat, decimal Gross)
{
    /// <summary>The largest amount a column of a line or an order (numeric(18,2)) can hold.</summary>
    public const decimal Max = 9_999_999_999_999_999.99m;

    /// <summary>The amounts, or null when they are too large to store.</summary>
    public static SalesLineAmounts? Calculate(decimal quantity, decimal unitPrice, decimal vatPercent)
    {
        // Checked by division: the product of two large numbers can be beyond the decimal type itself,
        // which would throw.
        if (unitPrice > 0 && quantity > Max / unitPrice)
        {
            return null;
        }

        var net = RoundMoney(quantity * unitPrice);
        var vat = VatOf(net, vatPercent);
        var gross = net + vat;
        return gross > Max ? null : new SalesLineAmounts(net, vat, gross);
    }

    public static decimal VatOf(decimal net, decimal vatPercent) => RoundMoney(net * vatPercent / 100m);

    private static decimal RoundMoney(decimal amount) => decimal.Round(amount, 2, MidpointRounding.AwayFromZero);
}
