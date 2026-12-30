using MiniErp.Catalog.Contracts;
using MiniErp.Platform.Amounts;
using MiniErp.Platform.Database;
using MiniErp.Sales.Customers;
using MiniErp.Sales.Payments;
using MiniErp.Sales.Shipments;

namespace MiniErp.Sales.Orders;

/// <summary>Where a sales order is in its life (specification §5).</summary>
internal enum SalesOrderStatus
{
    /// <summary>Lines can be added, changed and removed; nothing is reserved.</summary>
    Draft,

    /// <summary>The whole quantity of every line is reserved, also after everything shipped came back (BR-35); lines cannot be changed (BR-07).</summary>
    Released,

    /// <summary>Some of the quantity has been shipped; the rest stays reserved (BR-16).</summary>
    PartiallyShipped,

    /// <summary>Nothing is left to ship: everything has been shipped, or the rest was closed (BR-16).</summary>
    Shipped,

    /// <summary>Nothing is left to ship and everything shipped is on posted invoices (BR-05). Only a credit memo makes it <see cref="Shipped"/> again (BR-31).</summary>
    Invoiced,

    /// <summary>Ended with nothing delivered; nothing is reserved. Final: a new order is needed instead.</summary>
    Cancelled,
}

/// <summary>
/// A sales order: what a customer orders from one warehouse. BC: Sales Header (document type Order).
/// The customer's name, tax id, address and language are copied when the order is created, so later changes to
/// the customer do not change the order (BR-08).
/// </summary>
internal sealed class SalesOrder : ITenantOwned
{
    public const int MaxNoLength = 20;
    public const int MaxLines = 100;

    private readonly List<SalesOrderLine> _lines = [];

    // For EF Core, which materialises rows through this constructor and private setters.
    private SalesOrder()
    {
        No = string.Empty;
        CustomerName = string.Empty;
        CustomerTaxId = string.Empty;
        CustomerRegistrationNo = string.Empty;
        CustomerAddress = string.Empty;
        CustomerPostalCode = string.Empty;
        CustomerCity = string.Empty;
    }

    /// <param name="paymentTerms">The customer's own payment terms, or null when it has none.</param>
    public SalesOrder(string no, Customer customer, PaymentTerms? paymentTerms, Guid warehouseId, DateOnly orderDate)
    {
        Id = Guid.CreateVersion7();
        No = no;
        CustomerId = customer.Id;
        CustomerName = customer.Name;
        CustomerTaxId = customer.TaxId;
        CustomerRegistrationNo = customer.RegistrationNo;
        CustomerAddress = customer.Address;
        CustomerPostalCode = customer.PostalCode;
        CustomerCity = customer.City;
        CustomerLanguage = customer.Language;
        PaymentTermsCode = paymentTerms?.Code;
        PaymentDueDays = paymentTerms?.DueDays ?? 0;
        WarehouseId = warehouseId;
        Status = SalesOrderStatus.Draft;
        OrderDate = orderDate;
        CreatedAt = UpdatedAt = DateTimeOffset.UtcNow;
    }

    /// <summary>UUIDv7: ordered by creation time, which the list's cursor relies on.</summary>
    public Guid Id { get; private set; }

    /// <summary>Set by the tenant interceptor when the row is inserted.</summary>
    public Guid TenantId { get; private set; }

    /// <summary>Number from the tenant's SO series, e.g. SO-00001.</summary>
    public string No { get; private set; }

    public Guid CustomerId { get; private set; }

    public string CustomerName { get; private set; }

    public string CustomerTaxId { get; private set; }

    public string CustomerRegistrationNo { get; private set; }

    public string CustomerAddress { get; private set; }

    public string CustomerPostalCode { get; private set; }

    public string CustomerCity { get; private set; }

    /// <summary>The language the invoice will be printed in; none means the default one.</summary>
    public string? CustomerLanguage { get; private set; }

    /// <summary>Code of the payment terms this order was given: the customer's, or others agreed for this order. Null for none.</summary>
    public string? PaymentTermsCode { get; private set; }

    /// <summary>Days from the date of an invoice to its due date (BR-20); 0 without payment terms.</summary>
    public int PaymentDueDays { get; private set; }

    /// <summary>Each order has exactly one warehouse, set on the header (BR-16). It lives in Inventory.</summary>
    public Guid WarehouseId { get; private set; }

    public SalesOrderStatus Status { get; private set; }

    public DateOnly OrderDate { get; private set; }

    /// <summary>
    /// The order's amounts are stored, so the list can show them without reading lines. They are
    /// calculated from the lines (<see cref="SalesOrderAmounts"/>, BR-10) and change together with them, in one
    /// transaction.
    /// </summary>
    public decimal NetAmount { get; private set; }

    public decimal VatAmount { get; private set; }

    public decimal GrossAmount { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    /// <summary>
    /// PostgreSQL's row version (xmin). Sent to clients as the ETag (ADR-0002). It covers the lines too:
    /// every change of a line also changes this row.
    /// </summary>
    public uint Version { get; private set; }

    /// <summary>Filled only when the query includes them.</summary>
    public IReadOnlyList<SalesOrderLine> Lines => _lines;

    /// <summary>A draft's date can be changed, like Order Date on an open order in BC.</summary>
    public void ChangeOrderDate(DateOnly orderDate)
    {
        OrderDate = orderDate;
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    /// <summary>
    /// Gives the order other payment terms, or none. Invoices posted before keep their due date. Allowed until the
    /// order is finished, also when it is released: like in BC, it changes nothing about the goods (BR-07).
    /// </summary>
    public void ChangePaymentTerms(PaymentTerms? paymentTerms)
    {
        PaymentTermsCode = paymentTerms?.Code;
        PaymentDueDays = paymentTerms?.DueDays ?? 0;
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    // The methods below need every line loaded: the line number and the totals come from all of them.

    /// <summary>
    /// Adds a line after the last one; numbers of the other lines never change. False, with nothing
    /// changed, when the amount of the line or of the order would be too large to store.
    /// </summary>
    public bool TryAddLine(CatalogItem item, decimal quantity, decimal unitPrice)
    {
        var amounts = SalesLineAmounts.Calculate(quantity, unitPrice, item.VatPercent);
        if (amounts is null)
        {
            return false;
        }

        var orderAmounts = SalesOrderAmounts.Calculate([.. _lines.Select(ToVatLine), new VatLine(item.VatRate, item.VatPercent, amounts.Net)]);
        if (orderAmounts is null)
        {
            return false;
        }

        var lineNo = _lines.Count == 0 ? 1 : _lines.Max(line => line.LineNo) + 1;
        _lines.Add(new SalesOrderLine(Id, lineNo, item, quantity, unitPrice, amounts));
        LinesChanged(orderAmounts);
        return true;
    }

    /// <summary>
    /// Changes a line's quantity and price; its copy of the item stays (BR-08). False, with nothing
    /// changed, when the amount of the line or of the order would be too large to store.
    /// </summary>
    public bool TryChangeLine(SalesOrderLine line, decimal quantity, decimal unitPrice)
    {
        var amounts = SalesLineAmounts.Calculate(quantity, unitPrice, line.VatPercent);
        if (amounts is null)
        {
            return false;
        }

        var otherLines = _lines.Where(other => other != line).Select(ToVatLine);
        var orderAmounts = SalesOrderAmounts.Calculate([.. otherLines, new VatLine(line.VatRate, line.VatPercent, amounts.Net)]);
        if (orderAmounts is null)
        {
            return false;
        }

        line.Change(quantity, unitPrice, amounts);
        LinesChanged(orderAmounts);
        return true;
    }

    public void RemoveLine(SalesOrderLine line)
    {
        _lines.Remove(line);

        // Never null: without the line the amounts are not larger than before.
        LinesChanged(SalesOrderAmounts.Calculate(_lines.Select(ToVatLine))!);
    }

    /// <summary>
    /// Changes the order's own row and nothing else. An operation that also changes lines saves this first:
    /// EF Core writes the lines before the order, so without it two operations on one order would meet at a
    /// line, where the second could break a check constraint before its version of the order is compared.
    /// </summary>
    public void Touch() => UpdatedAt = DateTimeOffset.UtcNow;

    /// <summary>The caller reserves the stock in the same transaction (ADR-0013).</summary>
    public void Release()
    {
        Status = SalesOrderStatus.Released;
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    /// <summary>Back to draft. The caller removes the reservations in the same transaction (ADR-0013).</summary>
    public void Reopen()
    {
        Status = SalesOrderStatus.Draft;
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    /// <summary>
    /// Ends the order: every line is given up, so nothing is left to ship (BR-16). The caller removes the
    /// reservations in the same transaction (ADR-0013).
    /// </summary>
    public void Cancel()
    {
        CloseLines();
        Status = SalesOrderStatus.Cancelled;
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    /// <summary>
    /// Gives up everything that is still to be shipped; it cannot be undone (BR-16). The amounts stay as ordered.
    /// The caller removes the reservations in the same transaction (ADR-0013). BC has no such action: there
    /// the order is reopened and the quantity lowered to what was shipped.
    /// </summary>
    public void CloseRemainder()
    {
        CloseLines();
        Status = EverythingShippedIsInvoiced ? SalesOrderStatus.Invoiced : SalesOrderStatus.Shipped;
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    /// <summary>
    /// Ships the given quantities, by line id, and returns the document that records it. The caller has checked
    /// that no line ships more than its outstanding quantity, and takes the stock out in the same transaction
    /// (ADR-0013).
    /// </summary>
    public PostedShipment Ship(IReadOnlyDictionary<Guid, decimal> quantities, string no, DateTimeOffset postedAt, string postedBy)
    {
        var shipment = new PostedShipment(no, this, postedAt, postedBy);
        foreach (var line in _lines.Where(line => quantities.ContainsKey(line.Id)).OrderBy(line => line.LineNo))
        {
            line.Ship(quantities[line.Id]);
            shipment.AddLine(line, quantities[line.Id]);
        }

        Status = _lines.All(line => line.QuantityOutstanding == 0) ? SalesOrderStatus.Shipped : SalesOrderStatus.PartiallyShipped;
        UpdatedAt = DateTimeOffset.UtcNow;
        return shipment;
    }

    /// <summary>
    /// The remainder was closed (BR-16). Then nothing is outstanding and something is closed on at least one line, and it
    /// stays so. It is about the whole order, also about a line that was shipped whole.
    /// </summary>
    public bool IsRemainderClosed => _lines.Any(line => line.QuantityClosed > 0);

    /// <summary>
    /// Takes back shipped quantities, by line id (BR-35). They wait to be shipped again, or are closed when the remainder
    /// was. With nothing delivered any more the order is as before its first shipment, or has ended. The caller has checked
    /// that they are not invoiced (BR-05), and brings the stock back in the same transaction (ADR-0013).
    /// </summary>
    public void Reverse(IReadOnlyDictionary<Guid, decimal> quantities)
    {
        var isClosed = IsRemainderClosed;
        foreach (var (lineId, quantity) in quantities)
        {
            _lines.Single(line => line.Id == lineId).Reverse(quantity, isClosed);
        }

        var isAnythingShipped = _lines.Any(line => line.QuantityShipped > 0);
        Status = (isClosed, isAnythingShipped) switch
        {
            (false, true) => SalesOrderStatus.PartiallyShipped,
            (false, false) => SalesOrderStatus.Released,
            (true, true) => EverythingShippedIsInvoiced ? SalesOrderStatus.Invoiced : SalesOrderStatus.Shipped,
            (true, false) => SalesOrderStatus.Cancelled,
        };
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    /// <summary>
    /// Records the invoiced quantities, by line id. The order is finished when nothing is left to ship or to
    /// invoice. The caller has checked that no line invoices more than was shipped (BR-05), and posts the
    /// invoice in the same transaction (ADR-0013).
    /// </summary>
    public void Invoice(IReadOnlyDictionary<Guid, decimal> quantities)
    {
        foreach (var (lineId, quantity) in quantities)
        {
            _lines.Single(line => line.Id == lineId).Invoice(quantity);
        }

        if (EverythingShippedIsInvoiced && _lines.All(line => line.QuantityOutstanding == 0))
        {
            Status = SalesOrderStatus.Invoiced;
        }

        UpdatedAt = DateTimeOffset.UtcNow;
    }

    /// <summary>
    /// Takes back invoiced quantities, by line id, after a credit memo (BR-31). A finished order is shipped again, not
    /// invoiced: the quantities can be invoiced anew. The caller has checked them against the invoice, and posts the
    /// credit memo in the same transaction (ADR-0013).
    /// </summary>
    public void Credit(IReadOnlyDictionary<Guid, decimal> quantities)
    {
        foreach (var (lineId, quantity) in quantities)
        {
            _lines.Single(line => line.Id == lineId).Credit(quantity);
        }

        if (Status == SalesOrderStatus.Invoiced && !EverythingShippedIsInvoiced)
        {
            Status = SalesOrderStatus.Shipped;
        }

        UpdatedAt = DateTimeOffset.UtcNow;
    }

    private bool EverythingShippedIsInvoiced => _lines.All(line => line.QuantityToInvoice == 0);

    private void CloseLines()
    {
        foreach (var line in _lines)
        {
            line.Close();
        }
    }

    private static VatLine ToVatLine(SalesOrderLine line) => new(line.VatRate, line.VatPercent, line.NetAmount);

    private void LinesChanged(SalesOrderAmounts amounts)
    {
        NetAmount = amounts.Net;
        VatAmount = amounts.Vat;
        GrossAmount = amounts.Gross;

        // Always a new value, so the order's row (and with it the ETag) changes even when the totals do not.
        UpdatedAt = DateTimeOffset.UtcNow;
    }
}
