namespace MiniErp.Platform.Numbering;

/// <summary>
/// The document number series the system knows (specification §4.5, ADR-0009), with the
/// format a tenant's series starts with. A tenant can change prefix and digits later.
/// </summary>
public static class NumberSeriesCodes
{
    public const string Customer = "CUST";
    public const string SalesOrder = "SO";
    public const string Shipment = "SHIP";
    public const string ShipmentReversal = "SHIPR";
    public const string StockReceipt = "RCPT";
    public const string StockAdjustment = "ADJ";
    public const string Invoice = "INV";
    public const string CreditMemo = "CM";

    /// <summary>
    /// A yearly series starts at 1 every year and has no gaps (<see cref="IGaplessNumberSeries"/>); the others
    /// count on and may have gaps (<see cref="INumberSeriesService"/>).
    /// </summary>
    public sealed record Format(string Prefix, int Digits, bool Yearly = false);

    public static readonly IReadOnlyDictionary<string, Format> Defaults = new Dictionary<string, Format>(StringComparer.Ordinal)
    {
        [Customer] = new("CUST-", 5),
        [SalesOrder] = new("SO-", 5),
        [Shipment] = new("SHIP-", 5),
        [ShipmentReversal] = new("SHIPR-", 5),
        [StockReceipt] = new("RCPT-", 5),
        [StockAdjustment] = new("ADJ-", 5),
        [Invoice] = new("INV-", 5, Yearly: true),
        [CreditMemo] = new("CM-", 5, Yearly: true),
    };
}
