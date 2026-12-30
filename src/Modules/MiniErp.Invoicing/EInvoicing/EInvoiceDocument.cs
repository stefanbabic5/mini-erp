using System.Globalization;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using MiniErp.Invoicing.CreditMemos;
using MiniErp.Invoicing.Invoices;
using MiniErp.Platform.Time;

namespace MiniErp.Invoicing.EInvoicing;

/// <summary>
/// The posted invoice or credit memo in UBL 2.1, as the Serbian specification for e-invoices (srbdt 2022, on top of EN 16931) wants
/// it. It is built from the document's own copies, so every attempt sends the same document. The comments name the
/// business terms (BT) of EN 16931.
/// </summary>
internal static class EInvoiceDocument
{
    private const string Currency = "RSD";
    private const string PibScheme = "9948";
    private const string StandardCategory = "S";
    private const string VatDueOnDelivery = "35";
    private const string CreditTransfer = "30";

    private static readonly XNamespace InvoiceRoot = "urn:oasis:names:specification:ubl:schema:xsd:Invoice-2";
    private static readonly XNamespace CreditNoteRoot = "urn:oasis:names:specification:ubl:schema:xsd:CreditNote-2";
    private static readonly XNamespace Cac = "urn:oasis:names:specification:ubl:schema:xsd:CommonAggregateComponents-2";
    private static readonly XNamespace Cbc = "urn:oasis:names:specification:ubl:schema:xsd:CommonBasicComponents-2";

    /// <summary>What an invoice line and a credit memo line have in common.</summary>
    private sealed record DocumentLine(
        int LineNo, string Sku, string ItemName, decimal Quantity, string? UnitCode, decimal UnitPrice, decimal NetAmount,
        decimal VatPercent, string? VatExemptionCode, string? VatExemptionCategory, string? VatExemptionText)
    {
        /// <summary>Neither document is posted without it (BR-23, BR-25), and an invoice from before has no submission.</summary>
        public string Category => VatPercent != 0 ? StandardCategory : VatExemptionCategory ?? throw Missing("VAT category");

        public string Unit => UnitCode ?? throw Missing("unit of measure");

        private InvalidOperationException Missing(string what) => new($"Line {LineNo} has no {what}.");
    }

    private sealed record VatRateTotal(decimal VatPercent, decimal NetAmount, decimal VatAmount);

    /// <summary>The invoice must be read together with its lines, their shipments and the VAT amounts.</summary>
    public static byte[] Create(PostedInvoice invoice, string? bankAccountNo)
    {
        var lines = invoice.Lines
            .OrderBy(line => line.LineNo)
            .Select(line => new DocumentLine(
                line.LineNo, line.Sku, line.ItemName, line.Quantity, line.UnitOfMeasureOfficialCode, line.UnitPrice, line.NetAmount,
                line.VatPercent, line.VatExemptionCode, line.VatExemptionCategory, line.VatExemptionTextSr))
            .ToList();
        return Save(Document(InvoiceRoot + "Invoice",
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
            Delivery(BusinessCalendar.DateOf(invoice.Lines.SelectMany(line => line.Shipments).Max(shipment => shipment.ShippedAt))),
            Payment(bankAccountNo),
            VatTotal(invoice.VatAmount, invoice.VatAmounts.Select(rate => new VatRateTotal(rate.VatPercent, rate.NetAmount, rate.VatAmount)), lines),
            Totals(invoice.NetAmount, invoice.GrossAmount),
            lines.Select(line => Line("InvoiceLine", "InvoicedQuantity", line))));
    }

    /// <summary>
    /// The document that lowers an invoice ("dokument o smanjenju"), with positive amounts. The memo must be read together with
    /// its lines and the VAT amounts.
    /// </summary>
    public static byte[] Create(PostedCreditMemo memo, string? bankAccountNo)
    {
        var lines = memo.Lines
            .OrderBy(line => line.LineNo)
            .Select(line => new DocumentLine(
                line.LineNo, line.Sku, line.ItemName, line.Quantity, line.UnitOfMeasureOfficialCode, line.UnitPrice, line.NetAmount,
                line.VatPercent, line.VatExemptionCode, line.VatExemptionCategory, line.VatExemptionTextSr))
            .ToList();
        return Save(Document(CreditNoteRoot + "CreditNote",
            Basic("ID", memo.No),
            Basic("IssueDate", Date(memo.PostingDate)),
            Basic("CreditNoteTypeCode", "381"),
            Basic("Note", memo.Reason),
            Basic("DocumentCurrencyCode", Currency),
            // The invoice it corrects (BT-25, BT-26).
            Aggregate("BillingReference", Aggregate("InvoiceDocumentReference", Basic("ID", memo.InvoiceNo), Basic("IssueDate", Date(memo.InvoicePostingDate)))),
            Aggregate("AccountingSupplierParty", Party(
                memo.SellerName, memo.SellerTaxId, memo.SellerRegistrationNo, memo.SellerAddress, memo.SellerPostalCode, memo.SellerCity)),
            Aggregate("AccountingCustomerParty", Party(
                memo.CustomerName, memo.CustomerTaxId, memo.CustomerRegistrationNo, memo.CustomerAddress, memo.CustomerPostalCode, memo.CustomerCity)),
            // In a credit note this is the day of the reduction.
            Delivery(memo.PostingDate),
            Payment(bankAccountNo),
            VatTotal(memo.VatAmount, memo.VatAmounts.Select(rate => new VatRateTotal(rate.VatPercent, rate.NetAmount, rate.VatAmount)), lines),
            Totals(memo.NetAmount, memo.GrossAmount),
            lines.Select(line => Line("CreditNoteLine", "CreditedQuantity", line))));
    }

    private static XElement Document(XName root, params object?[] content) =>
        new(root,
            new XAttribute(XNamespace.Xmlns + "cac", Cac),
            new XAttribute(XNamespace.Xmlns + "cbc", Cbc),
            Basic("CustomizationID", "urn:cen.eu:en16931:2017#compliant#urn:mfin.gov.rs:srbdt:2022"),
            content);

    private static byte[] Save(XElement document)
    {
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

    private static XElement Delivery(DateOnly date) => Aggregate("Delivery", Basic("ActualDeliveryDate", Date(date)));

    // A credit transfer needs its account (BR-61 of EN 16931), and the whole part is optional.
    private static XElement? Payment(string? bankAccountNo) =>
        bankAccountNo is null ? null : Aggregate("PaymentMeans",
            Basic("PaymentMeansCode", CreditTransfer),
            Aggregate("PayeeFinancialAccount", Basic("ID", bankAccountNo)));

    private static XElement VatTotal(decimal vatAmount, IEnumerable<VatRateTotal> rates, IReadOnlyList<DocumentLine> lines) =>
        Aggregate("TaxTotal", Amount("TaxAmount", vatAmount), VatSubtotals(rates, lines));

    private static XElement Totals(decimal netAmount, decimal grossAmount) =>
        Aggregate("LegalMonetaryTotal",
            Amount("LineExtensionAmount", netAmount),
            Amount("TaxExclusiveAmount", netAmount),
            Amount("TaxInclusiveAmount", grossAmount),
            Amount("PayableAmount", grossAmount));

    /// <summary>One for every rate, and at 0 % one for every category with its reason, of which there is one (BR-26).</summary>
    private static IEnumerable<XElement> VatSubtotals(IEnumerable<VatRateTotal> rates, IReadOnlyList<DocumentLine> lines)
    {
        var charged = rates
            .Where(rate => rate.VatPercent != 0)
            .OrderByDescending(rate => rate.VatPercent)
            .Select(rate => Subtotal(rate.NetAmount, rate.VatAmount, StandardCategory, rate.VatPercent));
        var exempt = lines
            .Where(line => line.VatPercent == 0)
            .GroupBy(line => line.Category)
            .Select(category => Subtotal(category.Sum(line => line.NetAmount), 0, category.Key, 0,
                // The last line has the latest text when it was corrected between two lines.
                Basic("TaxExemptionReasonCode", category.Last().VatExemptionCode!),
                Basic("TaxExemptionReason", category.Last().VatExemptionText!)));
        return charged.Concat(exempt);
    }

    private static XElement Subtotal(decimal netAmount, decimal vatAmount, string category, decimal percent, params XElement[] reason) =>
        Aggregate("TaxSubtotal",
            Amount("TaxableAmount", netAmount),
            Amount("TaxAmount", vatAmount),
            Aggregate("TaxCategory", Basic("ID", category), Basic("Percent", Number(percent)), reason, VatScheme()));

    private static XElement Line(string name, string quantityName, DocumentLine line) =>
        Aggregate(name,
            Basic("ID", line.LineNo.ToString(CultureInfo.InvariantCulture)),
            new XElement(Cbc + quantityName, new XAttribute("unitCode", line.Unit), Number(line.Quantity)),
            Amount("LineExtensionAmount", line.NetAmount),
            Aggregate("Item",
                Basic("Name", line.ItemName),
                Aggregate("SellersItemIdentification", Basic("ID", line.Sku)),
                Aggregate("ClassifiedTaxCategory", Basic("ID", line.Category), Basic("Percent", Number(line.VatPercent)), VatScheme())),
            Aggregate("Price", Amount("PriceAmount", line.UnitPrice)));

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
