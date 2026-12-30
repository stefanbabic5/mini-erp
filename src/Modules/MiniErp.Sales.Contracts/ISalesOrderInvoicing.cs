namespace MiniErp.Sales.Contracts;

/// <summary>
/// What Invoicing needs from a sales order of the current tenant (ADR-0011). Sales keeps how much of every line
/// was invoiced and the order's status; it does not know what an invoice looks like.
/// </summary>
public interface ISalesOrderInvoicing
{
    /// <summary>The order with what can be invoiced, or null when the tenant has no such order.</summary>
    Task<OrderToInvoice?> FindAsync(Guid orderId, CancellationToken cancellationToken);

    /// <summary>
    /// Records that the given quantities, by order line id, are invoiced, and finishes the order when nothing is
    /// left to ship or to invoice. An invoiced line that lacked its unit or VAT exemption keeps the one in
    /// <paramref name="toInvoice"/>, so every later invoice says the same (BR-23, BR-25). It must be called inside a cross-module transaction (ADR-0013), together with
    /// the posting of the invoice, and throws outside one. False, with nothing changed, when the order is no
    /// longer at the version of <paramref name="toInvoice"/>. The caller has checked that no line invoices more than its
    /// <see cref="OrderLineToInvoice.QuantityToInvoice"/> at that version (BR-05).
    /// </summary>
    Task<bool> TryInvoiceAsync(OrderToInvoice toInvoice, IReadOnlyDictionary<Guid, decimal> quantities, CancellationToken cancellationToken);

    /// <summary>
    /// The first step of a credit memo: gives the order a new version and keeps it locked until the transaction ends, so
    /// no other invoice or credit memo of it can be posted meanwhile, also when only a price is credited (BR-31). It must
    /// be called inside a cross-module transaction (ADR-0013). False, with nothing changed, when the order is not at
    /// <paramref name="expectedVersion"/>.
    /// </summary>
    Task<bool> TryLockForCreditAsync(Guid orderId, uint expectedVersion, CancellationToken cancellationToken);

    /// <summary>
    /// Records that the given quantities, by order line id, are not invoiced any more, so they can be invoiced again
    /// (BR-31). After <see cref="TryLockForCreditAsync"/>, in the same transaction. The caller sees to it that no more is
    /// credited than was invoiced.
    /// </summary>
    Task CreditAsync(Guid orderId, IReadOnlyDictionary<Guid, decimal> quantities, CancellationToken cancellationToken);
}

/// <summary>The order's number, version (its ETag), its copy of the customer (BR-08) and its payment terms, with all of its lines.</summary>
public sealed record OrderToInvoice(
    Guid Id,
    string No,
    uint Version,
    Guid CustomerId,
    string CustomerName,
    string CustomerTaxId,
    string CustomerRegistrationNo,
    string CustomerAddress,
    string CustomerPostalCode,
    string CustomerCity,
    string? CustomerLanguage,
    string? PaymentTermsCode,
    int PaymentDueDays,
    IReadOnlyList<OrderLineToInvoice> Lines);

/// <summary>
/// An order line with its copy of the item and price (BR-08), and its shipments with what did not come back of them
/// (BR-35), the oldest first. <paramref name="UnitOfMeasure"/> is null only when neither the line nor its item has one (BR-25).
/// </summary>
public sealed record OrderLineToInvoice(
    Guid Id,
    int LineNo,
    Guid ItemId,
    string Sku,
    string ItemName,
    decimal UnitPrice,
    string VatRate,
    decimal VatPercent,
    OrderLineVatExemption? VatExemption,
    OrderLineUnitOfMeasure? UnitOfMeasure,
    decimal QuantityToInvoice,
    IReadOnlyList<ShippedQuantity> Shipments);

/// <summary>
/// Why a line has no VAT, as it was agreed on the order (BR-23): the official code and VAT category and the text in both
/// languages. The category is null only when neither the line nor its item's same reason has one.
/// </summary>
public sealed record OrderLineVatExemption(string Code, string? Category, string TextSr, string TextEn);

/// <summary>What a line's quantity is in: the tenant's own code (e.g. kom) and the official one for e-invoices (e.g. H87).</summary>
public sealed record OrderLineUnitOfMeasure(string Code, string OfficialCode);

/// <summary>
/// How much of an order line one posted shipment delivered: what it took out less <paramref name="QuantityReversed"/>, which
/// came back (BR-35). A shipment of which everything came back is listed too, with nothing delivered.
/// </summary>
public sealed record ShippedQuantity(Guid ShipmentId, string ShipmentNo, DateTimeOffset ShippedAt, decimal Quantity, decimal QuantityReversed);
