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
    /// left to ship or to invoice. It must be called inside a cross-module transaction (ADR-0013), together with
    /// the posting of the invoice, and throws outside one. False, with nothing changed, when the order is no
    /// longer at <paramref name="version"/>. The caller has checked that no line invoices more than its
    /// <see cref="OrderLineToInvoice.QuantityToInvoice"/> at that version (BR-05).
    /// </summary>
    Task<bool> TryInvoiceAsync(Guid orderId, uint version, IReadOnlyDictionary<Guid, decimal> quantities, CancellationToken cancellationToken);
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

/// <summary>An order line with its copy of the item and price (BR-08), and everything that was shipped of it, the oldest shipment first.</summary>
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
    decimal QuantityToInvoice,
    IReadOnlyList<ShippedQuantity> Shipments);

/// <summary>Why a line has no VAT, as it was agreed on the order (BR-23): the official code and the text in both languages.</summary>
public sealed record OrderLineVatExemption(string Code, string TextSr, string TextEn);

/// <summary>How much of an order line one posted shipment took.</summary>
public sealed record ShippedQuantity(Guid ShipmentId, string ShipmentNo, DateTimeOffset ShippedAt, decimal Quantity);
