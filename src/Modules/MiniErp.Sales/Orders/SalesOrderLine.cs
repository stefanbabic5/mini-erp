using MiniErp.Catalog.Contracts;
using MiniErp.Platform.Database;
using MiniErp.Sales.Contracts;

namespace MiniErp.Sales.Orders;

/// <summary>
/// One line of a sales order: an item, how much of it and at what price. BC: Sales Line. The SKU,
/// name, price, unit, VAT rate and exemption are copied when the line is added, so later catalog changes do not change
/// the order (BR-08). The price starts as the item's and can be agreed per order, like Unit Price in BC.
/// Change it only through <see cref="SalesOrder"/>, which keeps the order's totals in step.
/// </summary>
internal sealed class SalesOrderLine : ITenantOwned
{
    public const int MaxSkuLength = 20;
    public const int MaxItemNameLength = 100;
    public const int MaxVatRateLength = 20;
    public const int MaxVatExemptionCodeLength = 30;
    public const int MaxVatExemptionCategoryLength = 2;
    public const int MaxVatExemptionTextLength = 500;
    public const int MaxUnitOfMeasureCodeLength = 10;
    public const int MaxUnitOfMeasureOfficialCodeLength = 3;

    /// <summary>The database's own guard for BR-04 and BR-16, whatever the code does: never more shipped and closed than ordered.</summary>
    public const string ShippedAndClosedWithinQuantityConstraint = "ck_sales_order_lines_shipped_and_closed_within_quantity";

    /// <summary>The database's own guard for BR-05: never more invoiced than shipped.</summary>
    public const string InvoicedWithinShippedConstraint = "ck_sales_order_lines_invoiced_within_shipped";

    // For EF Core, which materialises rows through this constructor and private setters.
    private SalesOrderLine()
    {
        Sku = string.Empty;
        ItemName = string.Empty;
        VatRate = string.Empty;
    }

    public SalesOrderLine(Guid orderId, int lineNo, CatalogItem item, decimal quantity, decimal unitPrice, SalesLineAmounts amounts)
    {
        Id = Guid.CreateVersion7();
        OrderId = orderId;
        LineNo = lineNo;
        ItemId = item.Id;
        Sku = item.Sku;
        ItemName = item.Name;
        VatRate = item.VatRate;
        VatPercent = item.VatPercent;
        VatExemptionCode = item.VatExemption?.Code;
        VatExemptionCategory = item.VatExemption?.Category;
        VatExemptionTextSr = item.VatExemption?.TextSr;
        VatExemptionTextEn = item.VatExemption?.TextEn;
        UnitOfMeasureCode = item.UnitOfMeasure?.Code;
        UnitOfMeasureOfficialCode = item.UnitOfMeasure?.OfficialCode;
        Change(quantity, unitPrice, amounts);
    }

    public Guid Id { get; private set; }

    /// <summary>Set by the tenant interceptor when the row is inserted.</summary>
    public Guid TenantId { get; private set; }

    public Guid OrderId { get; private set; }

    public int LineNo { get; private set; }

    /// <summary>The item lives in Catalog; it is on an order at most once (BR-18).</summary>
    public Guid ItemId { get; private set; }

    public string Sku { get; private set; }

    public string ItemName { get; private set; }

    public decimal Quantity { get; private set; }

    /// <summary>What the quantities are in, by the tenant's own code; null only on a line from before units existed (BR-25).</summary>
    public string? UnitOfMeasureCode { get; private set; }

    public string? UnitOfMeasureOfficialCode { get; private set; }

    /// <summary>How much of <see cref="Quantity"/> has left the warehouse, over all shipments, less what came back (BR-35).</summary>
    public decimal QuantityShipped { get; private set; }

    /// <summary>How much was given up: it was ordered and will not be shipped, because the remainder was closed
    /// or the order cancelled (BR-16), or because it came back after that (BR-35).</summary>
    public decimal QuantityClosed { get; private set; }

    /// <summary>How much of <see cref="QuantityShipped"/> is on posted invoices.</summary>
    public decimal QuantityInvoiced { get; private set; }

    /// <summary>What was shipped and is not invoiced yet (BR-05).</summary>
    public decimal QuantityToInvoice => QuantityShipped - QuantityInvoiced;

    /// <summary>What is still to be shipped. It is reserved from the release on (BR-16).</summary>
    public decimal QuantityOutstanding => Quantity - QuantityShipped - QuantityClosed;

    /// <summary>Price per unit in RSD, without VAT, 2 decimals (BR-10).</summary>
    public decimal UnitPrice { get; private set; }

    /// <summary>The VAT category by name, e.g. <c>Standard</c>. Amounts are calculated from <see cref="VatPercent"/>.</summary>
    public string VatRate { get; private set; }

    public decimal VatPercent { get; private set; }

    /// <summary>Official code of the reason why the line has no VAT; null for a line with VAT (BR-23).</summary>
    public string? VatExemptionCode { get; private set; }

    /// <summary>The official VAT category of the reason, e.g. E. Null also on an exempt line from before categories existed.</summary>
    public string? VatExemptionCategory { get; private set; }

    public string? VatExemptionTextSr { get; private set; }

    public string? VatExemptionTextEn { get; private set; }

    public decimal NetAmount { get; private set; }

    public decimal VatAmount { get; private set; }

    public decimal GrossAmount { get; private set; }

    public void Change(decimal quantity, decimal unitPrice, SalesLineAmounts amounts)
    {
        Quantity = quantity;
        UnitPrice = unitPrice;
        NetAmount = amounts.Net;
        VatAmount = amounts.Vat;
        GrossAmount = amounts.Gross;
    }

    public void Ship(decimal quantity) => QuantityShipped += quantity;

    /// <summary>
    /// Goods that were shipped are back (BR-35). They are to be shipped again, unless the order's remainder was closed:
    /// then nobody waits for them any more, and they are closed too (BR-16).
    /// </summary>
    public void Reverse(decimal quantity, bool isClosed)
    {
        QuantityShipped -= quantity;
        if (isClosed)
        {
            QuantityClosed += quantity;
        }
    }

    public void Invoice(decimal quantity) => QuantityInvoiced += quantity;

    /// <summary>A credit memo took the quantity off an invoice, so it can be invoiced again (BR-31).</summary>
    public void Credit(decimal quantity) => QuantityInvoiced -= quantity;

    /// <summary>Fills in what a line from before BR-23 or BR-25 lacks. What it already has stays.</summary>
    public void Complete(OrderLineUnitOfMeasure? unitOfMeasure, OrderLineVatExemption? vatExemption)
    {
        if (UnitOfMeasureCode is null)
        {
            UnitOfMeasureCode = unitOfMeasure?.Code;
            UnitOfMeasureOfficialCode = unitOfMeasure?.OfficialCode;
        }

        if (VatExemptionCode is null)
        {
            VatExemptionCode = vatExemption?.Code;
            VatExemptionTextSr = vatExemption?.TextSr;
            VatExemptionTextEn = vatExemption?.TextEn;
        }

        VatExemptionCategory ??= vatExemption?.Category;
    }

    /// <summary>Gives up what is still to be shipped.</summary>
    public void Close() => QuantityClosed += QuantityOutstanding;
}
