using System.Globalization;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using MiniErp.Invoicing.Invoices;
using MiniErp.Platform.Time;

namespace MiniErp.Invoicing.EInvoicing;

/// <summary>
/// The posted invoice in UBL 2.1, as the Serbian specification for e-invoices (srbdt 2022, on top of EN 16931) wants
/// it. It is built from the invoice's own copies, so every attempt sends the same document. The comments name the
/// business terms (BT) of EN 16931.
/// </summary>
internal static class EInvoiceDocument
{
    private const string Currency = "RSD";
    private const string PibScheme = "9948";
    private const string StandardCategory = "S";
    private const string VatDueOnDelivery = "35";
    private const string CreditTransfer = "30";

    private static readonly XNamespace Root = "urn:oasis:names:specification:ubl:schema:xsd:Invoice-2";
    private static readonly XNamespace Cac = "urn:oasis:names:specification:ubl:schema:xsd:CommonAggregateComponents-2";
    private static readonly XNamespace Cbc = "urn:oasis:names:specification:ubl:schema:xsd:CommonBasicComponents-2";

    /// <summary>The invoice must be read together with its lines, their shipments and the VAT amounts.</summary>
    public static byte[] Create(PostedInvoice invoice, string? bankAccountNo)
    {
        var document = new XElement(Root + "Invoice",
            new XAttribute(XNamespace.Xmlns + "cac", Cac),
            new XAttribute(XNamespace.Xmlns + "cbc", Cbc),
            Basic("CustomizationID", "urn:cen.eu:en16931:2017#compliant#urn:mfin.gov.rs:srbdt:2022"),
            Basic("ID", invoice.No),
            Basic("IssueDate", Date(invoice.PostingDate)),
            Basic("DueDate", Date(invoice.DueDate)),
            Basic("InvoiceTypeCode", "380"),
            Basic("DocumentCurrencyCode", Currency),
            // When VAT becomes due (BT-8). It must not be there when none is charged.
            invoice.Lines.Any(line => line.VatPercent != 0) ? Aggregate("InvoicePeriod", Basic("DescriptionCode", VatDueOnDelivery)) : null,
            Aggregate("AccountingSupplierParty", Party(
                invoice.SellerName, invoice.SellerTaxId, invoice.SellerRegistrationNo, invoice.SellerAddress, invoice.SellerPostalCode, invoice.SellerCity)),
            Aggregate("AccountingCustomerParty", Party(
                invoice.CustomerName, invoice.CustomerTaxId, invoice.CustomerRegistrationNo, invoice.CustomerAddress, invoice.CustomerPostalCode, invoice.CustomerCity)),
            // One date for the whole invoice (BT-72): the last shipment it charges.
            Aggregate("Delivery", Basic("ActualDeliveryDate", Date(BusinessCalendar.DateOf(
                invoice.Lines.SelectMany(line => line.Shipments).Max(shipment => shipment.ShippedAt))))),
            // A credit transfer needs its account (BR-61 of EN 16931), and the whole part is optional.
            bankAccountNo is null ? null : Aggregate("PaymentMeans",
                Basic("PaymentMeansCode", CreditTransfer),
                Aggregate("PayeeFinancialAccount", Basic("ID", bankAccountNo))),
            Aggregate("TaxTotal", Amount("TaxAmount", invoice.VatAmount), VatSubtotals(invoice)),
            Aggregate("LegalMonetaryTotal",
                Amount("LineExtensionAmount", invoice.NetAmount),
                Amount("TaxExclusiveAmount", invoice.NetAmount),
                Amount("TaxInclusiveAmount", invoice.GrossAmount),
                Amount("PayableAmount", invoice.GrossAmount)),
            invoice.Lines.OrderBy(line => line.LineNo).Select(Line));

        using var stream = new MemoryStream();
        using (var writer = XmlWriter.Create(stream, new XmlWriterSettings { Encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false) }))
        {
            document.Save(writer);
        }

        return stream.ToArray();
    }

    private static XElement Party(string name, string taxId, string registrationNo, string address, string postalCode, string city) =>
        Aggregate("Party",
            new XElement(Cbc + "EndpointID", new XAttribute("schemeID", PibScheme), taxId),
            Aggregate("PartyName", Basic("Name", name)),
            Aggregate("PostalAddress",
                Basic("StreetName", address),
                Basic("CityName", city),
                Basic("PostalZone", postalCode),
                Aggregate("Country", Basic("IdentificationCode", "RS"))),
            Aggregate("PartyTaxScheme", Basic("CompanyID", $"RS{taxId}"), VatScheme()),
            Aggregate("PartyLegalEntity", Basic("RegistrationName", name), Basic("CompanyID", registrationNo)));

    /// <summary>One for every rate, and at 0 % one for every category with its reason, of which there is one (BR-26).</summary>
    private static IEnumerable<XElement> VatSubtotals(PostedInvoice invoice)
    {
        var charged = invoice.VatAmounts
            .Where(rate => rate.VatPercent != 0)
            .OrderByDescending(rate => rate.VatPercent)
            .Select(rate => Subtotal(rate.NetAmount, rate.VatAmount, StandardCategory, rate.VatPercent));
        var exempt = invoice.Lines
            .Where(line => line.VatPercent == 0)
            .OrderBy(line => line.LineNo)
            .GroupBy(Category)
            .Select(lines => Subtotal(lines.Sum(line => line.NetAmount), 0, lines.Key, 0,
                // The last line has the latest text when it was corrected between two lines.
                Basic("TaxExemptionReasonCode", lines.Last().VatExemptionCode!),
                Basic("TaxExemptionReason", lines.Last().VatExemptionTextSr!)));
        return charged.Concat(exempt);
    }

    private static XElement Subtotal(decimal netAmount, decimal vatAmount, string category, decimal percent, params XElement[] reason) =>
        Aggregate("TaxSubtotal",
            Amount("TaxableAmount", netAmount),
            Amount("TaxAmount", vatAmount),
            Aggregate("TaxCategory", Basic("ID", category), Basic("Percent", Number(percent)), reason, VatScheme()));

    private static XElement Line(PostedInvoiceLine line) =>
        Aggregate("InvoiceLine",
            Basic("ID", line.LineNo.ToString(CultureInfo.InvariantCulture)),
            new XElement(Cbc + "InvoicedQuantity",
                new XAttribute("unitCode", line.UnitOfMeasureOfficialCode ?? throw Missing(line, "unit of measure")), Number(line.Quantity)),
            Amount("LineExtensionAmount", line.NetAmount),
            Aggregate("Item",
                Basic("Name", line.ItemName),
                Aggregate("SellersItemIdentification", Basic("ID", line.Sku)),
                Aggregate("ClassifiedTaxCategory", Basic("ID", Category(line)), Basic("Percent", Number(line.VatPercent)), VatScheme())),
            Aggregate("Price", Amount("PriceAmount", line.UnitPrice)));

    private static string Category(PostedInvoiceLine line) =>
        line.VatPercent != 0 ? StandardCategory : line.VatExemptionCategory ?? throw Missing(line, "VAT category");

    /// <summary>An invoice is not posted without it (BR-23, BR-25), and one from before has no submission.</summary>
    private static InvalidOperationException Missing(PostedInvoiceLine line, string what) => new($"Line {line.LineNo} has no {what}.");

    private static XElement VatScheme() => Aggregate("TaxScheme", Basic("ID", "VAT"));

    private static XElement Aggregate(string name, params object?[] content) => new(Cac + name, content);

    // XML has no place for control characters, not even written as a code, and a name may contain one.
    private static XElement Basic(string name, string text) =>
        new(Cbc + name, new string(text.Where(c => XmlConvert.IsXmlChar(c) || char.IsSurrogate(c)).ToArray()));

    private static XElement Amount(string name, decimal amount) =>
        new(Cbc + name, new XAttribute("currencyID", Currency), amount.ToString("0.00", CultureInfo.InvariantCulture));

    private static string Number(decimal number) => number.ToString("0.###", CultureInfo.InvariantCulture);

    private static string Date(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
}
