using MiniErp.Invoicing.Invoices;
using MiniErp.Platform.Amounts;
using MiniErp.Platform.Companies;
using MiniErp.Platform.Database;

namespace MiniErp.Invoicing.CreditMemos;

/// <summary>What a line of a credit memo takes back.</summary>
internal enum CreditKind
{
    /// <summary>A quantity, at the price that is left of it. The order can be invoiced for it again.</summary>
    Quantity,

    /// <summary>A part of the price of everything that is left on the line. The quantities stay as they are.</summary>
    Price,
}

/// <summary>What is credited of one invoice line.</summary>
internal sealed record Credit(CreditableLine Line, CreditKind Kind, decimal Quantity, decimal UnitPrice);

/// <summary>
/// A posted credit memo: takes back a part of a posted invoice, or all of it. Immutable once posted (BR-06), so it keeps
/// its own copy of what it says, as an invoice does. Its amounts are positive: that they lower what the customer owes
/// is what the document is for. BC: Posted Sales Credit Memo (Sales Cr.Memo Header).
/// </summary>
internal sealed class PostedCreditMemo : ITenantOwned
{
    public const int MaxReasonLength = 200;

    private readonly List<PostedCreditMemoLine> _lines = [];
    private readonly List<PostedCreditMemoVatAmount> _vatAmounts = [];

    // For EF Core, which materialises rows through this constructor and private setters.
    private PostedCreditMemo()
    {
        No = string.Empty;
        InvoiceNo = string.Empty;
        SalesOrderNo = string.Empty;
        Reason = string.Empty;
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

    /// <param name="seller">The company as it is now; the customer is the invoice's.</param>
    public PostedCreditMemo(
        string no, DateOnly postingDate, string reason, OwnCompany seller, PostedInvoice invoice, IEnumerable<Credit> credits, DateTimeOffset postedAt, string postedBy)
    {
        Id = Guid.CreateVersion7();
        No = no;
        PostingDate = postingDate;
        InvoiceId = invoice.Id;
        InvoiceNo = invoice.No;
        InvoicePostingDate = invoice.PostingDate;
        SalesOrderId = invoice.SalesOrderId;
        SalesOrderNo = invoice.SalesOrderNo;
        Reason = reason;
        SellerName = seller.Name;
        SellerTaxId = seller.TaxId;
        SellerRegistrationNo = seller.RegistrationNo;
        SellerAddress = seller.Address;
        SellerPostalCode = seller.PostalCode;
        SellerCity = seller.City;
        CustomerId = invoice.CustomerId;
        CustomerName = invoice.CustomerName;
        CustomerTaxId = invoice.CustomerTaxId;
        CustomerRegistrationNo = invoice.CustomerRegistrationNo;
        CustomerAddress = invoice.CustomerAddress;
        CustomerPostalCode = invoice.CustomerPostalCode;
        CustomerCity = invoice.CustomerCity;
        CustomerLanguage = invoice.CustomerLanguage;
        PostedAt = postedAt;
        PostedBy = postedBy;

        foreach (var credit in credits.OrderBy(credit => credit.Line.InvoiceLine.LineNo))
        {
            _lines.Add(new PostedCreditMemoLine(Id, _lines.Count + 1, credit));
        }

        // From its own lines, as every document does (BR-10).
        foreach (var rate in Vat.PerRate(_lines.Select(line => new VatLine(line.VatRate, line.VatPercent, line.NetAmount))))
        {
            _vatAmounts.Add(new PostedCreditMemoVatAmount(Id, rate));
        }

        NetAmount = _vatAmounts.Sum(rate => rate.NetAmount);
        VatAmount = _vatAmounts.Sum(rate => rate.VatAmount);
        GrossAmount = NetAmount + VatAmount;
    }

    public Guid Id { get; private set; }

    /// <summary>Set by the tenant interceptor when the row is inserted.</summary>
    public Guid TenantId { get; private set; }

    /// <summary>Number from the tenant's CM series for the year of the posting date, e.g. CM-26-00001. No gaps (BR-09).</summary>
    public string No { get; private set; }

    /// <summary>Not in the future and not before the invoice (BR-31).</summary>
    public DateOnly PostingDate { get; private set; }

    public Guid InvoiceId { get; private set; }

    public string InvoiceNo { get; private set; }

    public DateOnly InvoicePostingDate { get; private set; }

    /// <summary>The order lives in Sales.</summary>
    public Guid SalesOrderId { get; private set; }

    public string SalesOrderNo { get; private set; }

    /// <summary>Why the invoice is corrected, entered by the user.</summary>
    public string Reason { get; private set; }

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

    /// <summary>The language it is printed in; none means the default one.</summary>
    public string? CustomerLanguage { get; private set; }

    public decimal NetAmount { get; private set; }

    public decimal VatAmount { get; private set; }

    public decimal GrossAmount { get; private set; }

    public DateTimeOffset PostedAt { get; private set; }

    /// <summary>User name from the access token of the user who posted it.</summary>
    public string PostedBy { get; private set; }

    public IReadOnlyList<PostedCreditMemoLine> Lines => _lines;

    public IReadOnlyList<PostedCreditMemoVatAmount> VatAmounts => _vatAmounts;
}

/// <summary>What a credit memo takes back of one invoice line.</summary>
internal sealed class PostedCreditMemoLine : ITenantOwned
{
    private readonly List<PostedCreditMemoLineShipment> _shipments = [];

    // For EF Core, which materialises rows through this constructor and private setters.
    private PostedCreditMemoLine()
    {
        Sku = string.Empty;
        ItemName = string.Empty;
        VatRate = string.Empty;
    }

    public PostedCreditMemoLine(Guid creditMemoId, int lineNo, Credit credit)
    {
        var invoiceLine = credit.Line.InvoiceLine;
        Id = Guid.CreateVersion7();
        CreditMemoId = creditMemoId;
        LineNo = lineNo;
        InvoiceLineId = invoiceLine.Id;
        InvoiceLineNo = invoiceLine.LineNo;
        SalesOrderLineId = invoiceLine.SalesOrderLineId;
        ItemId = invoiceLine.ItemId;
        Sku = invoiceLine.Sku;
        ItemName = invoiceLine.ItemName;
        Kind = credit.Kind;
        Quantity = credit.Quantity;
        UnitOfMeasureCode = invoiceLine.UnitOfMeasureCode;
        UnitOfMeasureOfficialCode = invoiceLine.UnitOfMeasureOfficialCode;
        UnitPrice = credit.UnitPrice;
        VatRate = invoiceLine.VatRate;
        VatPercent = invoiceLine.VatPercent;
        VatExemptionCode = invoiceLine.VatExemptionCode;
        VatExemptionCategory = invoiceLine.VatExemptionCategory;
        VatExemptionTextSr = invoiceLine.VatExemptionTextSr;
        VatExemptionTextEn = invoiceLine.VatExemptionTextEn;
        NetAmount = Money.Round(Quantity * UnitPrice);
        if (Kind == CreditKind.Quantity)
        {
            _shipments.AddRange(credit.Line.GiveBack(Quantity).Select(shipment => new PostedCreditMemoLineShipment(Id, shipment)));
        }
    }

    public Guid Id { get; private set; }

    /// <summary>Set by the tenant interceptor when the row is inserted.</summary>
    public Guid TenantId { get; private set; }

    public Guid CreditMemoId { get; private set; }

    public int LineNo { get; private set; }

    public Guid InvoiceLineId { get; private set; }

    public int InvoiceLineNo { get; private set; }

    public Guid SalesOrderLineId { get; private set; }

    public Guid ItemId { get; private set; }

    public string Sku { get; private set; }

    public string ItemName { get; private set; }

    public CreditKind Kind { get; private set; }

    /// <summary>What is given back, or the quantity whose price is reduced.</summary>
    public decimal Quantity { get; private set; }

    /// <summary>What the quantity is in, by the tenant's own code; null only when the invoice has none either (BR-25).</summary>
    public string? UnitOfMeasureCode { get; private set; }

    public string? UnitOfMeasureOfficialCode { get; private set; }

    /// <summary>What is credited for one unit: its price after earlier reductions, or this reduction.</summary>
    public decimal UnitPrice { get; private set; }

    /// <summary>The name of the VAT category, e.g. Standard.</summary>
    public string VatRate { get; private set; }

    public decimal VatPercent { get; private set; }

    /// <summary>Official code of the reason why the line has no VAT; null for a line with VAT (BR-23).</summary>
    public string? VatExemptionCode { get; private set; }

    public string? VatExemptionCategory { get; private set; }

    public string? VatExemptionTextSr { get; private set; }

    public string? VatExemptionTextEn { get; private set; }

    public decimal NetAmount { get; private set; }

    /// <summary>Whose goods are not charged any more. Empty for a reduction of the price.</summary>
    public IReadOnlyList<PostedCreditMemoLineShipment> Shipments => _shipments;
}

/// <summary>How much of a credited quantity was delivered by one shipment.</summary>
internal sealed class PostedCreditMemoLineShipment : ITenantOwned
{
    // For EF Core, which materialises rows through this constructor and private setters.
    private PostedCreditMemoLineShipment()
    {
        ShipmentNo = string.Empty;
    }

    public PostedCreditMemoLineShipment(Guid creditMemoLineId, ChargedShipment shipment)
    {
        CreditMemoLineId = creditMemoLineId;
        ShipmentId = shipment.ShipmentId;
        ShipmentNo = shipment.ShipmentNo;
        ShippedAt = shipment.ShippedAt;
        Quantity = shipment.Quantity;
    }

    /// <summary>Set by the tenant interceptor when the row is inserted.</summary>
    public Guid TenantId { get; private set; }

    public Guid CreditMemoLineId { get; private set; }

    /// <summary>The posted shipment lives in Sales.</summary>
    public Guid ShipmentId { get; private set; }

    public string ShipmentNo { get; private set; }

    public DateTimeOffset ShippedAt { get; private set; }

    public decimal Quantity { get; private set; }
}

/// <summary>The net amount and the VAT of the credit memo's lines with one rate (BR-10). BC: VAT Amount Line.</summary>
internal sealed class PostedCreditMemoVatAmount : ITenantOwned
{
    // For EF Core, which materialises rows through this constructor and private setters.
    private PostedCreditMemoVatAmount()
    {
        VatRate = string.Empty;
    }

    public PostedCreditMemoVatAmount(Guid creditMemoId, VatRateAmounts amounts)
    {
        CreditMemoId = creditMemoId;
        VatRate = amounts.VatRate;
        VatPercent = amounts.VatPercent;
        NetAmount = amounts.NetAmount;
        VatAmount = amounts.VatAmount;
    }

    /// <summary>Set by the tenant interceptor when the row is inserted.</summary>
    public Guid TenantId { get; private set; }

    public Guid CreditMemoId { get; private set; }

    public string VatRate { get; private set; }

    public decimal VatPercent { get; private set; }

    public decimal NetAmount { get; private set; }

    public decimal VatAmount { get; private set; }
}
