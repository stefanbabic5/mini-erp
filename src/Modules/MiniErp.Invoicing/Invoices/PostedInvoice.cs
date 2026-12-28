using MiniErp.Platform.Amounts;
using MiniErp.Platform.Companies;
using MiniErp.Platform.Database;
using MiniErp.Sales.Contracts;

namespace MiniErp.Invoicing.Invoices;

/// <summary>
/// A posted invoice: what a customer owes for goods that were shipped. Immutable once posted (BR-06), so it
/// keeps its own copy of the seller, the customer, the items and the prices (BR-08).
/// BC: Posted Sales Invoice (Sales Invoice Header).
/// </summary>
internal sealed class PostedInvoice : ITenantOwned
{
    public const int MaxNoLength = 35; // the longest prefix, "yy-" and the longest counter
    public const int MaxSalesOrderNoLength = 20;
    public const int MaxCompanyNameLength = 100;
    public const int MaxPaymentTermsCodeLength = 10;
    public const int MaxPostedByLength = 255; // Keycloak allows user names up to 255 characters

    private readonly List<PostedInvoiceLine> _lines = [];
    private readonly List<PostedInvoiceVatAmount> _vatAmounts = [];

    // For EF Core, which materialises rows through this constructor and private setters.
    private PostedInvoice()
    {
        No = string.Empty;
        SalesOrderNo = string.Empty;
        SellerName = string.Empty;
        SellerTaxId = string.Empty;
        SellerRegistrationNo = string.Empty;
        SellerAddress = string.Empty;
        SellerPostalCode = string.Empty;
        SellerCity = string.Empty;
        CustomerName = string.Empty;
        CustomerTaxId = string.Empty;
        CustomerRegistrationNo = string.Empty;
        CustomerAddress = string.Empty;
        CustomerPostalCode = string.Empty;
        CustomerCity = string.Empty;
        PostedBy = string.Empty;
    }

    /// <param name="charged">What is invoiced: the charged shipments by order line id (<see cref="ShipmentAllocation"/>).</param>
    public PostedInvoice(
        string no, DateOnly postingDate, OwnCompany seller, OrderToInvoice order,
        IReadOnlyDictionary<Guid, IReadOnlyList<ShippedQuantity>> charged, DateTimeOffset postedAt, string postedBy)
    {
        Id = Guid.CreateVersion7();
        No = no;
        PostingDate = postingDate;
        SalesOrderId = order.Id;
        SalesOrderNo = order.No;
        SellerName = seller.Name;
        SellerTaxId = seller.TaxId;
        SellerRegistrationNo = seller.RegistrationNo;
        SellerAddress = seller.Address;
        SellerPostalCode = seller.PostalCode;
        SellerCity = seller.City;
        CustomerId = order.CustomerId;
        CustomerName = order.CustomerName;
        CustomerTaxId = order.CustomerTaxId;
        CustomerRegistrationNo = order.CustomerRegistrationNo;
        CustomerAddress = order.CustomerAddress;
        CustomerPostalCode = order.CustomerPostalCode;
        CustomerCity = order.CustomerCity;
        CustomerLanguage = order.CustomerLanguage;
        PaymentTermsCode = order.PaymentTermsCode;
        DueDate = postingDate.AddDays(order.PaymentDueDays);
        PostedAt = postedAt;
        PostedBy = postedBy;

        foreach (var orderLine in order.Lines.Where(line => charged.ContainsKey(line.Id)).OrderBy(line => line.LineNo))
        {
            _lines.Add(new PostedInvoiceLine(Id, _lines.Count + 1, orderLine, charged[orderLine.Id]));
        }

        // From this invoice's own lines, also when the order is invoiced in parts (BR-10).
        foreach (var rate in Vat.PerRate(_lines.Select(line => new VatLine(line.VatRate, line.VatPercent, line.NetAmount))))
        {
            _vatAmounts.Add(new PostedInvoiceVatAmount(Id, rate));
        }

        NetAmount = _vatAmounts.Sum(rate => rate.NetAmount);
        VatAmount = _vatAmounts.Sum(rate => rate.VatAmount);
        GrossAmount = NetAmount + VatAmount;
    }

    public Guid Id { get; private set; }

    /// <summary>Set by the tenant interceptor when the row is inserted.</summary>
    public Guid TenantId { get; private set; }

    /// <summary>Number from the tenant's INV series for the year of the posting date, e.g. INV-26-00001. No gaps (BR-09).</summary>
    public string No { get; private set; }

    /// <summary>The date of the invoice: chosen by the user, never in the future and never before a shipment it charges (BR-19).</summary>
    public DateOnly PostingDate { get; private set; }

    /// <summary>The order lives in Sales.</summary>
    public Guid SalesOrderId { get; private set; }

    public string SalesOrderNo { get; private set; }

    public string SellerName { get; private set; }

    public string SellerTaxId { get; private set; }

    public string SellerRegistrationNo { get; private set; }

    public string SellerAddress { get; private set; }

    public string SellerPostalCode { get; private set; }

    public string SellerCity { get; private set; }

    public Guid CustomerId { get; private set; }

    public string CustomerName { get; private set; }

    public string CustomerTaxId { get; private set; }

    public string CustomerRegistrationNo { get; private set; }

    public string CustomerAddress { get; private set; }

    public string CustomerPostalCode { get; private set; }

    public string CustomerCity { get; private set; }

    /// <summary>The language the invoice is printed in; none means the default one.</summary>
    public string? CustomerLanguage { get; private set; }

    /// <summary>Code of the payment terms the order had when the invoice was posted; null for none.</summary>
    public string? PaymentTermsCode { get; private set; }

    /// <summary>When the customer has to pay (BR-20). BC: Due Date.</summary>
    public DateOnly DueDate { get; private set; }

    public decimal NetAmount { get; private set; }

    public decimal VatAmount { get; private set; }

    public decimal GrossAmount { get; private set; }

    public DateTimeOffset PostedAt { get; private set; }

    /// <summary>User name from the access token of the user who posted the invoice.</summary>
    public string PostedBy { get; private set; }

    public IReadOnlyList<PostedInvoiceLine> Lines => _lines;

    public IReadOnlyList<PostedInvoiceVatAmount> VatAmounts => _vatAmounts;
}

/// <summary>
/// One line of a posted invoice. It has no VAT amount of its own: VAT is calculated per rate for the whole
/// invoice (<see cref="PostedInvoiceVatAmount"/>), as EN 16931 requires.
/// </summary>
internal sealed class PostedInvoiceLine : ITenantOwned
{
    public const int MaxSkuLength = 20;
    public const int MaxItemNameLength = 100;
    public const int MaxVatRateLength = 20;
    public const int MaxVatExemptionCodeLength = 30;
    public const int MaxVatExemptionCategoryLength = 2;
    public const int MaxVatExemptionTextLength = 500;
    public const int MaxUnitOfMeasureCodeLength = 10;
    public const int MaxUnitOfMeasureOfficialCodeLength = 3;

    private readonly List<PostedInvoiceLineShipment> _shipments = [];

    // For EF Core, which materialises rows through this constructor and private setters.
    private PostedInvoiceLine()
    {
        Sku = string.Empty;
        ItemName = string.Empty;
        VatRate = string.Empty;
    }

    public PostedInvoiceLine(Guid invoiceId, int lineNo, OrderLineToInvoice orderLine, IReadOnlyList<ShippedQuantity> charged)
    {
        Id = Guid.CreateVersion7();
        InvoiceId = invoiceId;
        LineNo = lineNo;
        SalesOrderLineId = orderLine.Id;
        ItemId = orderLine.ItemId;
        Sku = orderLine.Sku;
        ItemName = orderLine.ItemName;
        Quantity = charged.Sum(shipment => shipment.Quantity);
        UnitOfMeasureCode = orderLine.UnitOfMeasure?.Code;
        UnitOfMeasureOfficialCode = orderLine.UnitOfMeasure?.OfficialCode;
        UnitPrice = orderLine.UnitPrice;
        VatRate = orderLine.VatRate;
        VatPercent = orderLine.VatPercent;
        VatExemptionCode = orderLine.VatExemption?.Code;
        VatExemptionCategory = orderLine.VatExemption?.Category;
        VatExemptionTextSr = orderLine.VatExemption?.TextSr;
        VatExemptionTextEn = orderLine.VatExemption?.TextEn;

        // Each part of an order line that is invoiced in parts is rounded on its own (BR-10).
        NetAmount = Money.Round(Quantity * UnitPrice);
        _shipments.AddRange(charged.Select(shipment => new PostedInvoiceLineShipment(Id, shipment)));
    }

    public Guid Id { get; private set; }

    /// <summary>Set by the tenant interceptor when the row is inserted.</summary>
    public Guid TenantId { get; private set; }

    public Guid InvoiceId { get; private set; }

    public int LineNo { get; private set; }

    public Guid SalesOrderLineId { get; private set; }

    public Guid ItemId { get; private set; }

    public string Sku { get; private set; }

    public string ItemName { get; private set; }

    public decimal Quantity { get; private set; }

    /// <summary>What the quantity is in, by the tenant's own code; null only on an invoice from before units existed (BR-25).</summary>
    public string? UnitOfMeasureCode { get; private set; }

    public string? UnitOfMeasureOfficialCode { get; private set; }

    public decimal UnitPrice { get; private set; }

    /// <summary>The name of the VAT category, e.g. Standard.</summary>
    public string VatRate { get; private set; }

    public decimal VatPercent { get; private set; }

    /// <summary>Official code of the reason why the line has no VAT; null for a line with VAT (BR-23).</summary>
    public string? VatExemptionCode { get; private set; }

    /// <summary>The official VAT category of the reason, e.g. E. Null also on an exempt line from before categories existed.</summary>
    public string? VatExemptionCategory { get; private set; }

    public string? VatExemptionTextSr { get; private set; }

    public string? VatExemptionTextEn { get; private set; }

    public decimal NetAmount { get; private set; }

    public IReadOnlyList<PostedInvoiceLineShipment> Shipments => _shipments;
}

/// <summary>How much of an invoice line was delivered by one shipment.</summary>
internal sealed class PostedInvoiceLineShipment : ITenantOwned
{
    public const int MaxShipmentNoLength = 20;

    // For EF Core, which materialises rows through this constructor and private setters.
    private PostedInvoiceLineShipment()
    {
        ShipmentNo = string.Empty;
    }

    public PostedInvoiceLineShipment(Guid invoiceLineId, ShippedQuantity shipment)
    {
        InvoiceLineId = invoiceLineId;
        ShipmentId = shipment.ShipmentId;
        ShipmentNo = shipment.ShipmentNo;
        ShippedAt = shipment.ShippedAt;
        Quantity = shipment.Quantity;
    }

    /// <summary>Set by the tenant interceptor when the row is inserted.</summary>
    public Guid TenantId { get; private set; }

    public Guid InvoiceLineId { get; private set; }

    /// <summary>The posted shipment lives in Sales.</summary>
    public Guid ShipmentId { get; private set; }

    public string ShipmentNo { get; private set; }

    public DateTimeOffset ShippedAt { get; private set; }

    public decimal Quantity { get; private set; }
}

/// <summary>The net amount and the VAT of the invoice's lines with one rate (BR-10). BC: VAT Amount Line.</summary>
internal sealed class PostedInvoiceVatAmount : ITenantOwned
{
    // For EF Core, which materialises rows through this constructor and private setters.
    private PostedInvoiceVatAmount()
    {
        VatRate = string.Empty;
    }

    public PostedInvoiceVatAmount(Guid invoiceId, VatRateAmounts amounts)
    {
        InvoiceId = invoiceId;
        VatRate = amounts.VatRate;
        VatPercent = amounts.VatPercent;
        NetAmount = amounts.NetAmount;
        VatAmount = amounts.VatAmount;
    }

    /// <summary>Set by the tenant interceptor when the row is inserted.</summary>
    public Guid TenantId { get; private set; }

    public Guid InvoiceId { get; private set; }

    public string VatRate { get; private set; }

    public decimal VatPercent { get; private set; }

    public decimal NetAmount { get; private set; }

    public decimal VatAmount { get; private set; }
}
