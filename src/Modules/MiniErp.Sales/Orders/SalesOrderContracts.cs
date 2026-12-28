using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;

namespace MiniErp.Sales.Orders;

// Request and response shapes of /api/sales/orders. Nullable request fields let validation report a
// missing value as a field error instead of a deserialisation failure.

/// <summary>Without an order date the order gets today's date in Belgrade.</summary>
internal sealed record CreateSalesOrderRequest(Guid? CustomerId, Guid? WarehouseId, DateOnly? OrderDate);

internal sealed record UpdateSalesOrderRequest(DateOnly? OrderDate);

/// <summary>
/// Null means no payment terms: invoices are due at once. The field must be sent also then, so a misspelled name
/// does not remove the terms.
/// </summary>
internal sealed record ChangeSalesOrderPaymentTermsRequest
{
    private readonly Guid? _paymentTermsId;

    [Required] // for the OpenAPI document only: null is a valid value
    public Guid? PaymentTermsId
    {
        get => _paymentTermsId;
        init
        {
            _paymentTermsId = value;
            IsSent = true; // the deserialiser sets only the fields that are in the body
        }
    }

    [JsonIgnore]
    public bool IsSent { get; private init; }
}

/// <summary>Without a unit price the line gets the item's price.</summary>
internal sealed record AddSalesOrderLineRequest(Guid? ItemId, decimal? Quantity, decimal? UnitPrice);

/// <summary>Both are required: a changed quantity never changes the price by itself.</summary>
internal sealed record UpdateSalesOrderLineRequest(decimal? Quantity, decimal? UnitPrice);

/// <summary>Why a line has no VAT (BR-23).</summary>
internal sealed record SalesOrderLineVatExemptionResponse(string Code, string? Category, string TextSr, string TextEn);

/// <summary>What the quantities of a line are in (BR-25).</summary>
internal sealed record SalesOrderLineUnitOfMeasureResponse(string Code, string OfficialCode);

internal sealed record SalesOrderLineResponse(
    Guid Id,
    int LineNo,
    Guid ItemId,
    string Sku,
    string ItemName,
    SalesOrderLineUnitOfMeasureResponse? UnitOfMeasure,
    decimal Quantity,
    decimal QuantityShipped,
    decimal QuantityClosed,
    decimal QuantityOutstanding,
    decimal QuantityInvoiced,
    decimal QuantityToInvoice,
    decimal UnitPrice,
    string VatRate,
    decimal VatPercent,
    SalesOrderLineVatExemptionResponse? VatExemption,
    decimal NetAmount,
    decimal VatAmount,
    decimal GrossAmount)
{
    public static SalesOrderLineResponse From(SalesOrderLine line) => new(
        line.Id,
        line.LineNo,
        line.ItemId,
        line.Sku,
        line.ItemName,
        line.UnitOfMeasureCode is null ? null : new SalesOrderLineUnitOfMeasureResponse(line.UnitOfMeasureCode, line.UnitOfMeasureOfficialCode!),
        line.Quantity,
        line.QuantityShipped,
        line.QuantityClosed,
        line.QuantityOutstanding,
        line.QuantityInvoiced,
        line.QuantityToInvoice,
        line.UnitPrice,
        line.VatRate,
        line.VatPercent,
        line.VatExemptionCode is null
            ? null
            : new SalesOrderLineVatExemptionResponse(line.VatExemptionCode, line.VatExemptionCategory, line.VatExemptionTextSr!, line.VatExemptionTextEn!),
        line.NetAmount,
        line.VatAmount,
        line.GrossAmount);
}

/// <summary>The whole order with its lines, in line number order.</summary>
internal sealed record SalesOrderResponse(
    Guid Id,
    string No,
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
    Guid WarehouseId,
    SalesOrderStatus Status,
    DateOnly OrderDate,
    decimal NetAmount,
    decimal VatAmount,
    decimal GrossAmount,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    IReadOnlyList<SalesOrderLineResponse> Lines)
{
    /// <summary>The order must be read together with its lines.</summary>
    public static SalesOrderResponse From(SalesOrder order) => new(
        order.Id,
        order.No,
        order.CustomerId,
        order.CustomerName,
        order.CustomerTaxId,
        order.CustomerRegistrationNo,
        order.CustomerAddress,
        order.CustomerPostalCode,
        order.CustomerCity,
        order.CustomerLanguage,
        order.PaymentTermsCode,
        order.PaymentDueDays,
        order.WarehouseId,
        order.Status,
        order.OrderDate,
        order.NetAmount,
        order.VatAmount,
        order.GrossAmount,
        order.CreatedAt,
        order.UpdatedAt,
        order.Lines.OrderBy(line => line.LineNo).Select(SalesOrderLineResponse.From).ToList());
}

/// <summary>An order as the list shows it: the header with its amounts, without lines.</summary>
internal sealed record SalesOrderSummary(
    Guid Id,
    string No,
    Guid CustomerId,
    string CustomerName,
    string CustomerTaxId,
    string CustomerRegistrationNo,
    string CustomerAddress,
    string CustomerPostalCode,
    string CustomerCity,
    Guid WarehouseId,
    SalesOrderStatus Status,
    DateOnly OrderDate,
    decimal NetAmount,
    decimal VatAmount,
    decimal GrossAmount,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt)
{
    public static SalesOrderSummary From(SalesOrder order) => new(
        order.Id,
        order.No,
        order.CustomerId,
        order.CustomerName,
        order.CustomerTaxId,
        order.CustomerRegistrationNo,
        order.CustomerAddress,
        order.CustomerPostalCode,
        order.CustomerCity,
        order.WarehouseId,
        order.Status,
        order.OrderDate,
        order.NetAmount,
        order.VatAmount,
        order.GrossAmount,
        order.CreatedAt,
        order.UpdatedAt);
}

/// <summary>
/// One page of orders, newest first. <see cref="Next"/> is the cursor for the next page (the id of the
/// last order on this one), or null on the last page.
/// </summary>
internal sealed record SalesOrderPage(IReadOnlyList<SalesOrderSummary> Orders, Guid? Next);
