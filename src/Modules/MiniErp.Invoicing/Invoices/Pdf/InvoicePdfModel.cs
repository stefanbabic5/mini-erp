using System.Globalization;
using MiniErp.Platform.Time;

namespace MiniErp.Invoicing.Invoices.Pdf;

/// <summary>
/// What the layout of an invoice can print (InvoiceLayout.html). Amounts and dates are already text, so a layout
/// decides only where something stands, never how it is calculated or rounded.
/// </summary>
internal sealed record InvoicePdfModel(
    InvoicePdfLabels Labels,
    string No,
    string IssueDate,
    string OrderNo,
    InvoicePdfSeller Seller,
    InvoicePdfCustomer Customer,
    IReadOnlyList<InvoicePdfLine> Lines,
    IReadOnlyList<InvoicePdfVatAmount> VatAmounts,
    string NetAmount,
    string VatAmount,
    string GrossAmount,
    IReadOnlyList<InvoicePdfShipment> Shipments)
{
    // Written out instead of taken from a culture: the server may run without culture data (invariant globalization).
    private static readonly NumberFormatInfo Numbers = new() { NumberDecimalSeparator = ",", NumberGroupSeparator = "." };

    /// <summary>The invoice must be read together with its lines, their shipments and the VAT amounts.</summary>
    public static InvoicePdfModel From(PostedInvoice invoice, InvoicePdfLabels labels) => new(
        labels,
        invoice.No,
        Date(invoice.PostingDate),
        invoice.SalesOrderNo,
        new InvoicePdfSeller(invoice.SellerName, invoice.SellerAddress, invoice.SellerTaxId, invoice.SellerRegistrationNo),
        new InvoicePdfCustomer(invoice.CustomerName, invoice.CustomerAddress, invoice.CustomerTaxId),
        invoice.Lines
            .OrderBy(line => line.LineNo)
            .Select(line => new InvoicePdfLine(
                line.LineNo, line.Sku, line.ItemName, Quantity(line.Quantity), Amount(line.UnitPrice), Percent(line.VatPercent), Amount(line.NetAmount)))
            .ToList(),
        invoice.VatAmounts
            .OrderByDescending(rate => rate.VatPercent)
            .Select(rate => new InvoicePdfVatAmount(Percent(rate.VatPercent), Amount(rate.NetAmount), Amount(rate.VatAmount)))
            .ToList(),
        Amount(invoice.NetAmount),
        Amount(invoice.VatAmount),
        Amount(invoice.GrossAmount),
        // One shipment can deliver several lines; it is listed once.
        invoice.Lines
            .SelectMany(line => line.Shipments)
            .DistinctBy(shipment => shipment.ShipmentId)
            .OrderBy(shipment => shipment.ShippedAt).ThenBy(shipment => shipment.ShipmentId)
            .Select(shipment => new InvoicePdfShipment(shipment.ShipmentNo, Date(BusinessCalendar.DateOf(shipment.ShippedAt))))
            .ToList());

    private static string Amount(decimal amount) => amount.ToString("#,##0.00", Numbers);

    private static string Quantity(decimal quantity) => quantity.ToString("#,##0.###", Numbers);

    private static string Percent(decimal percent) => percent.ToString("0.##", Numbers) + "%";

    private static string Date(DateOnly date) => date.ToString("dd.MM.yyyy.", CultureInfo.InvariantCulture);
}

internal sealed record InvoicePdfSeller(string Name, string Address, string TaxId, string RegistrationNo);

internal sealed record InvoicePdfCustomer(string Name, string Address, string TaxId);

internal sealed record InvoicePdfLine(
    int LineNo, string Sku, string ItemName, string Quantity, string UnitPrice, string VatPercent, string NetAmount);

internal sealed record InvoicePdfVatAmount(string VatPercent, string NetAmount, string VatAmount);

internal sealed record InvoicePdfShipment(string No, string Date);
