using System.Globalization;
using MiniErp.Platform.Companies;
using MiniErp.Platform.Time;

namespace MiniErp.Invoicing.Invoices.Pdf;

/// <summary>
/// What the layout of an invoice can print (InvoiceLayout.html). Amounts and dates are already text, so a layout
/// decides only where something stands, never how it is calculated or rounded.
/// </summary>
internal sealed record InvoicePdfModel(
    InvoicePdfLabels Labels,
    string Logo, // the picture itself as a data: address, because the PDF loads nothing from outside; empty when there is none
    string No,
    string IssueDate,
    string DueDate,
    string PlaceOfIssue, // the seller's city; empty, like every other part of an address, on invoices from before BR-22
    string OrderNo,
    InvoicePdfSeller Seller,
    string BankAccount, // number and bank; empty when the seller has none
    InvoicePdfCustomer Customer,
    IReadOnlyList<InvoicePdfLine> Lines,
    IReadOnlyList<InvoicePdfVatAmount> VatAmounts,
    IReadOnlyList<InvoicePdfVatExemption> VatExemptions,
    string NetAmount,
    string VatAmount,
    string GrossAmount,
    IReadOnlyList<InvoicePdfShipment> Shipments)
{
    /// <summary>The invoice must be read together with its lines, their shipments and the VAT amounts.</summary>
    public static InvoicePdfModel From(PostedInvoice invoice, byte[]? logo, OwnBankAccount? bankAccount, InvoicePdfLabels labels) => new(
        labels,
        logo is null ? string.Empty : $"data:image/png;base64,{Convert.ToBase64String(logo)}",
        invoice.No,
        Date(invoice.PostingDate, labels),
        Date(invoice.DueDate, labels),
        invoice.SellerCity,
        invoice.SalesOrderNo,
        new InvoicePdfSeller(invoice.SellerName, invoice.SellerAddress, $"{invoice.SellerPostalCode} {invoice.SellerCity}".Trim(), invoice.SellerTaxId, invoice.SellerRegistrationNo),
        bankAccount is null ? string.Empty : $"{bankAccount.AccountNo}, {bankAccount.BankName}",
        new InvoicePdfCustomer(invoice.CustomerName, invoice.CustomerAddress, $"{invoice.CustomerPostalCode} {invoice.CustomerCity}".Trim(), invoice.CustomerTaxId, invoice.CustomerRegistrationNo),
        invoice.Lines
            .OrderBy(line => line.LineNo)
            .Select(line => new InvoicePdfLine(
                line.LineNo, line.Sku, line.ItemName, $"{Quantity(line.Quantity, labels)} {line.UnitOfMeasureCode}".Trim(), Amount(line.UnitPrice, labels), Percent(line.VatPercent, labels), Amount(line.NetAmount, labels)))
            .ToList(),
        invoice.VatAmounts
            .OrderByDescending(rate => rate.VatPercent)
            .Select(rate => new InvoicePdfVatAmount(Percent(rate.VatPercent, labels), Amount(rate.NetAmount, labels), Amount(rate.VatAmount, labels)))
            .ToList(),
        // One reason is printed once, with the numbers of all its lines. Two texts under one code are both printed: the
        // text was changed after the first line was added.
        invoice.Lines
            .Where(line => line.VatExemptionCode is not null)
            .GroupBy(line => (Code: line.VatExemptionCode!, Text: labels.VatExemptionText(line)!))
            .OrderBy(lines => lines.Min(line => line.LineNo))
            .Select(lines => new InvoicePdfVatExemption(lines.Key.Code, lines.Key.Text, string.Join(", ", lines.Select(line => line.LineNo).Order())))
            .ToList(),
        Amount(invoice.NetAmount, labels),
        Amount(invoice.VatAmount, labels),
        Amount(invoice.GrossAmount, labels),
        // One shipment can deliver several lines; it is listed once.
        invoice.Lines
            .SelectMany(line => line.Shipments)
            .DistinctBy(shipment => shipment.ShipmentId)
            .OrderBy(shipment => shipment.ShippedAt).ThenBy(shipment => shipment.ShipmentId)
            .Select(shipment => new InvoicePdfShipment(shipment.ShipmentNo, Date(BusinessCalendar.DateOf(shipment.ShippedAt), labels)))
            .ToList());

    private static string Amount(decimal amount, InvoicePdfLabels labels) => amount.ToString("#,##0.00", labels.Numbers);

    private static string Quantity(decimal quantity, InvoicePdfLabels labels) => quantity.ToString("#,##0.###", labels.Numbers);

    private static string Percent(decimal percent, InvoicePdfLabels labels) => percent.ToString("0.##", labels.Numbers) + "%";

    private static string Date(DateOnly date, InvoicePdfLabels labels) => date.ToString(labels.DateFormat, CultureInfo.InvariantCulture);
}

internal sealed record InvoicePdfSeller(string Name, string Address, string City, string TaxId, string RegistrationNo);

internal sealed record InvoicePdfCustomer(string Name, string Address, string City, string TaxId, string RegistrationNo);

/// <param name="Quantity">With its unit, e.g. "7 kom"; invoices from before units existed have none.</param>
internal sealed record InvoicePdfLine(
    int LineNo, string Sku, string ItemName, string Quantity, string UnitPrice, string VatPercent, string NetAmount);

internal sealed record InvoicePdfVatAmount(string VatPercent, string NetAmount, string VatAmount);

/// <param name="Lines">Numbers of the lines with this reason, e.g. "1, 3".</param>
internal sealed record InvoicePdfVatExemption(string Code, string Text, string Lines);

internal sealed record InvoicePdfShipment(string No, string Date);
