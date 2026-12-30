using MiniErp.Invoicing.Invoices;

namespace MiniErp.Invoicing.CreditMemos;

// Request and response shapes of a credit memo. Nullable request fields let validation report a missing value as a
// field error instead of a deserialisation failure.

/// <summary>Only what is listed is credited. Without a posting date the credit memo gets today's date.</summary>
internal sealed record PostCreditMemoRequest(DateOnly? PostingDate, string? Reason, IReadOnlyList<PostCreditMemoLineRequest?>? Lines);

/// <summary>Either a quantity or a reduction of the price, never both.</summary>
/// <param name="Quantity">Given back, at the price the customer still owes for it.</param>
/// <param name="PriceReduction">For one unit, without VAT, of everything that is left on the invoice line.</param>
internal sealed record PostCreditMemoLineRequest(int? InvoiceLineNo, decimal? Quantity, decimal? PriceReduction);

internal sealed record CreditMemoLineShipmentResponse(Guid ShipmentId, string ShipmentNo, DateTimeOffset ShippedAt, decimal Quantity);

/// <param name="UnitPrice">What is credited for one unit.</param>
internal sealed record CreditMemoLineResponse(
    int LineNo,
    int InvoiceLineNo,
    Guid SalesOrderLineId,
    Guid ItemId,
    string Sku,
    string ItemName,
    CreditKind Kind,
    decimal Quantity,
    InvoiceLineUnitOfMeasureResponse? UnitOfMeasure,
    decimal UnitPrice,
    string VatRate,
    decimal VatPercent,
    InvoiceLineVatExemptionResponse? VatExemption,
    decimal NetAmount,
    IReadOnlyList<CreditMemoLineShipmentResponse> Shipments);

internal sealed record CreditMemoResponse(
    Guid Id,
    string No,
    DateOnly PostingDate,
    Guid InvoiceId,
    string InvoiceNo,
    DateOnly InvoicePostingDate,
    Guid SalesOrderId,
    string SalesOrderNo,
    string Reason,
    string SellerName,
    string SellerTaxId,
    string SellerRegistrationNo,
    string SellerAddress,
    string SellerPostalCode,
    string SellerCity,
    Guid CustomerId,
    string CustomerName,
    string CustomerTaxId,
    string CustomerRegistrationNo,
    string CustomerAddress,
    string CustomerPostalCode,
    string CustomerCity,
    string? CustomerLanguage,
    decimal NetAmount,
    decimal VatAmount,
    decimal GrossAmount,
    DateTimeOffset PostedAt,
    string PostedBy,
    IReadOnlyList<CreditMemoLineResponse> Lines,
    IReadOnlyList<InvoiceVatAmountResponse> VatAmounts)
{
    /// <summary>The credit memo must be read together with its lines, their shipments and the VAT amounts.</summary>
    public static CreditMemoResponse From(PostedCreditMemo memo) => new(
        memo.Id,
        memo.No,
        memo.PostingDate,
        memo.InvoiceId,
        memo.InvoiceNo,
        memo.InvoicePostingDate,
        memo.SalesOrderId,
        memo.SalesOrderNo,
        memo.Reason,
        memo.SellerName,
        memo.SellerTaxId,
        memo.SellerRegistrationNo,
        memo.SellerAddress,
        memo.SellerPostalCode,
        memo.SellerCity,
        memo.CustomerId,
        memo.CustomerName,
        memo.CustomerTaxId,
        memo.CustomerRegistrationNo,
        memo.CustomerAddress,
        memo.CustomerPostalCode,
        memo.CustomerCity,
        memo.CustomerLanguage,
        memo.NetAmount,
        memo.VatAmount,
        memo.GrossAmount,
        memo.PostedAt,
        memo.PostedBy,
        memo.Lines
            .OrderBy(line => line.LineNo)
            .Select(line => new CreditMemoLineResponse(
                line.LineNo,
                line.InvoiceLineNo,
                line.SalesOrderLineId,
                line.ItemId,
                line.Sku,
                line.ItemName,
                line.Kind,
                line.Quantity,
                line.UnitOfMeasureCode is null ? null : new InvoiceLineUnitOfMeasureResponse(line.UnitOfMeasureCode, line.UnitOfMeasureOfficialCode!),
                line.UnitPrice,
                line.VatRate,
                line.VatPercent,
                line.VatExemptionCode is null
                    ? null
                    : new InvoiceLineVatExemptionResponse(line.VatExemptionCode, line.VatExemptionCategory, line.VatExemptionTextSr!, line.VatExemptionTextEn!),
                line.NetAmount,
                line.Shipments
                    .OrderByDescending(shipment => shipment.ShippedAt).ThenByDescending(shipment => shipment.ShipmentId)
                    .Select(shipment => new CreditMemoLineShipmentResponse(shipment.ShipmentId, shipment.ShipmentNo, shipment.ShippedAt, shipment.Quantity))
                    .ToList()))
            .ToList(),
        memo.VatAmounts
            .OrderByDescending(rate => rate.VatPercent)
            .Select(rate => new InvoiceVatAmountResponse(rate.VatRate, rate.VatPercent, rate.NetAmount, rate.VatAmount))
            .ToList());
}
