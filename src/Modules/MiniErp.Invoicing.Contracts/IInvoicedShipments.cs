namespace MiniErp.Invoicing.Contracts;

/// <summary>
/// What the invoices of the current tenant charge of posted shipments (ADR-0011). Sales knows how much of an order line is
/// invoiced, but not which shipments an invoice names.
/// </summary>
public interface IInvoicedShipments
{
    /// <summary>
    /// How much of every order line of the shipment is on invoices, less what credit memos took back (BR-05, BR-31). Lines
    /// of which nothing is invoiced can be missing. It must be called inside a cross-module transaction (ADR-0013) that has
    /// already changed the order's row, because then no invoice or credit memo of the order can be posted until it ends;
    /// it throws outside one.
    /// </summary>
    Task<IReadOnlyDictionary<Guid, decimal>> QuantitiesAsync(Guid shipmentId, CancellationToken cancellationToken);
}
