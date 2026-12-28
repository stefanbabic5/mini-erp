namespace MiniErp.Invoicing.Invoices;

// Request and response shapes of an invoice. Nullable request fields let validation report a missing value
// as a field error instead of a deserialisation failure.

/// <summary>
/// Only what is listed is invoiced; there is no "invoice everything" (a posted invoice cannot be changed).
/// Without a posting date the invoice gets today's date.
/// </summary>
internal sealed record PostInvoiceRequest(DateOnly? PostingDate, IReadOnlyList<PostInvoiceLineRequest?>? Lines);

internal sealed record PostInvoiceLineRequest(Guid? SalesOrderLineId, decimal? Quantity);

internal sealed record InvoiceLineShipmentResponse(Guid ShipmentId, string ShipmentNo, DateTimeOffset ShippedAt, decimal Quantity);

/// <summary>Why a line has no VAT (BR-23).</summary>
internal sealed record InvoiceLineVatExemptionResponse(string Code, string? Category, string TextSr, string TextEn);

/// <summary>What the quantity of a line is in (BR-25).</summary>
internal sealed record InvoiceLineUnitOfMeasureResponse(string Code, string OfficialCode);

internal sealed record InvoiceLineResponse(
    int LineNo,
    Guid SalesOrderLineId,
    Guid ItemId,
    string Sku,
    string ItemName,
    decimal Quantity,
    InvoiceLineUnitOfMeasureResponse? UnitOfMeasure,
    decimal UnitPrice,
    string VatRate,
    decimal VatPercent,
    InvoiceLineVatExemptionResponse? VatExemption,
    decimal NetAmount,
    IReadOnlyList<InvoiceLineShipmentResponse> Shipments);

internal sealed record InvoiceVatAmountResponse(string VatRate, decimal VatPercent, decimal NetAmount, decimal VatAmount);

internal sealed record InvoiceResponse(
    Guid Id,
    string No,
    DateOnly PostingDate,
    Guid SalesOrderId,
    string SalesOrderNo,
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
    string? PaymentTermsCode,
    DateOnly DueDate,
    decimal NetAmount,
    decimal VatAmount,
    decimal GrossAmount,
    DateTimeOffset PostedAt,
    string PostedBy,
    IReadOnlyList<InvoiceLineResponse> Lines,
    IReadOnlyList<InvoiceVatAmountResponse> VatAmounts)
{
    /// <summary>The invoice must be read together with its lines, their shipments and the VAT amounts.</summary>
    public static InvoiceResponse From(PostedInvoice invoice) => new(
        invoice.Id,
        invoice.No,
        invoice.PostingDate,
        invoice.SalesOrderId,
        invoice.SalesOrderNo,
        invoice.SellerName,
        invoice.SellerTaxId,
        invoice.SellerRegistrationNo,
        invoice.SellerAddress,
        invoice.SellerPostalCode,
        invoice.SellerCity,
        invoice.CustomerId,
        invoice.CustomerName,
        invoice.CustomerTaxId,
        invoice.CustomerRegistrationNo,
        invoice.CustomerAddress,
        invoice.CustomerPostalCode,
        invoice.CustomerCity,
        invoice.CustomerLanguage,
        invoice.PaymentTermsCode,
        invoice.DueDate,
        invoice.NetAmount,
        invoice.VatAmount,
        invoice.GrossAmount,
        invoice.PostedAt,
        invoice.PostedBy,
        invoice.Lines
            .OrderBy(line => line.LineNo)
            .Select(line => new InvoiceLineResponse(
                line.LineNo,
                line.SalesOrderLineId,
                line.ItemId,
                line.Sku,
                line.ItemName,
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
                    .OrderBy(shipment => shipment.ShippedAt).ThenBy(shipment => shipment.ShipmentId)
                    .Select(shipment => new InvoiceLineShipmentResponse(shipment.ShipmentId, shipment.ShipmentNo, shipment.ShippedAt, shipment.Quantity))
                    .ToList()))
            .ToList(),
        invoice.VatAmounts
            .OrderByDescending(rate => rate.VatPercent)
            .Select(rate => new InvoiceVatAmountResponse(rate.VatRate, rate.VatPercent, rate.NetAmount, rate.VatAmount))
            .ToList());
}
