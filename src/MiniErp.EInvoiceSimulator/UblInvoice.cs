using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace MiniErp.EInvoiceSimulator;

/// <summary>Why a request was refused. Codes that start with "Simulator" are not codes of SEF.</summary>
internal sealed record Refusal(string Code, string Message);

/// <summary>
/// What the simulator reads from an invoice or a credit note in UBL. It checks that the basic fields are there and readable, not
/// the rules of the UBL schema, of EN 16931 or the amounts: an invoice accepted here may still be refused by SEF.
/// </summary>
/// <param name="SourceNumber">The invoice that a credit note corrects; null for an invoice.</param>
internal sealed partial record UblInvoice(string Number, string SellerPib, string BuyerPib, string? SourceNumber)
{
    private const int MaxNumberLength = 100;
    private const long MaxCharacters = 10_000_000;

    private static readonly XNamespace InvoiceRoot = "urn:oasis:names:specification:ubl:schema:xsd:Invoice-2";
    private static readonly XNamespace CreditNoteRoot = "urn:oasis:names:specification:ubl:schema:xsd:CreditNote-2";
    private static readonly XNamespace Cac = "urn:oasis:names:specification:ubl:schema:xsd:CommonAggregateComponents-2";
    private static readonly XNamespace Cbc = "urn:oasis:names:specification:ubl:schema:xsd:CommonBasicComponents-2";

    /// <summary>Exactly one of the two results is not null.</summary>
    public static async Task<(UblInvoice? Invoice, Refusal? Refusal)> ReadAsync(Stream body, CancellationToken cancellationToken)
    {
        XElement invoice;
        try
        {
            // No DTD: it could make a small document grow without end or read files of the server.
            using var reader = XmlReader.Create(body, new XmlReaderSettings
            {
                Async = true,
                DtdProcessing = DtdProcessing.Prohibit,
                MaxCharactersInDocument = MaxCharacters,
            });
            invoice = (await XDocument.LoadAsync(reader, LoadOptions.None, cancellationToken)).Root!;
        }
        catch (XmlException exception)
        {
            return (null, new Refusal("SimulatorInvalidXml", exception.Message));
        }

        var isCreditNote = invoice.Name == CreditNoteRoot + "CreditNote";
        if (!isCreditNote && invoice.Name != InvoiceRoot + "Invoice")
        {
            return Invalid("The document is neither a UBL invoice nor a UBL credit note.");
        }

        var number = invoice.Element(Cbc + "ID")?.Value.Trim();
        if (string.IsNullOrEmpty(number) || number.Length > MaxNumberLength)
        {
            return Invalid($"cbc:ID, the invoice number, is mandatory, with at most {MaxNumberLength} characters.");
        }

        if (ReadDate(invoice.Element(Cbc + "IssueDate")) is not { } issued)
        {
            return Invalid("cbc:IssueDate is mandatory, as yyyy-MM-dd.");
        }

        var (typeElement, type) = isCreditNote ? ("CreditNoteTypeCode", "381") : ("InvoiceTypeCode", "380");
        if (invoice.Element(Cbc + typeElement)?.Value != type)
        {
            return Invalid($"cbc:{typeElement} must be {type}: the simulator receives only invoices and credit notes.");
        }

        var sourceNumber = isCreditNote
            ? invoice.Element(Cac + "BillingReference")?.Element(Cac + "InvoiceDocumentReference")?.Element(Cbc + "ID")?.Value.Trim()
            : null;
        if (isCreditNote && string.IsNullOrEmpty(sourceNumber))
        {
            // A code of SEF itself.
            return (null, new Refusal("UBLMandatoryInvoiceDocumentReference", "A credit note names its invoice in cac:BillingReference/cac:InvoiceDocumentReference/cbc:ID."));
        }

        if (string.IsNullOrWhiteSpace(invoice.Element(Cbc + "DocumentCurrencyCode")?.Value))
        {
            return Invalid("cbc:DocumentCurrencyCode is mandatory.");
        }

        var seller = ReadPib(invoice.Element(Cac + "AccountingSupplierParty"));
        var buyer = ReadPib(invoice.Element(Cac + "AccountingCustomerParty"));
        if (seller is null || buyer is null)
        {
            return Invalid("The seller and the buyer each need a cbc:EndpointID with schemeID 9948 and a PIB of 9 digits.");
        }

        var deliveryDate = invoice.Element(Cac + "Delivery")?.Element(Cbc + "ActualDeliveryDate");
        if (deliveryDate is null)
        {
            // A code of SEF itself.
            return (null, new Refusal("InvoiceDeliveryDateMissing", "cac:Delivery/cbc:ActualDeliveryDate is mandatory."));
        }

        if (ReadDate(deliveryDate) is not { } delivered || delivered > issued)
        {
            return Invalid("cbc:ActualDeliveryDate must be a date, not later than cbc:IssueDate.");
        }

        var payable = invoice.Element(Cac + "LegalMonetaryTotal")?.Element(Cbc + "PayableAmount")?.Value;
        if (!decimal.TryParse(payable, NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out _))
        {
            return Invalid("cac:LegalMonetaryTotal/cbc:PayableAmount is mandatory, with a decimal point.");
        }

        var lineElement = isCreditNote ? "CreditNoteLine" : "InvoiceLine";
        if (!invoice.Elements(Cac + lineElement).Any())
        {
            return Invalid($"The document needs at least one cac:{lineElement}.");
        }

        return (new UblInvoice(number, seller, buyer, sourceNumber), null);
    }

    private static (UblInvoice?, Refusal?) Invalid(string message) => (null, new Refusal("SimulatorInvalidInvoice", message));

    private static DateOnly? ReadDate(XElement? element) =>
        DateOnly.TryParseExact(element?.Value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ? date : null;

    private static string? ReadPib(XElement? party)
    {
        var endpoint = party?.Element(Cac + "Party")?.Element(Cbc + "EndpointID");
        return endpoint?.Attribute("schemeID")?.Value == "9948" && Pib().IsMatch(endpoint.Value) ? endpoint.Value : null;
    }

    [GeneratedRegex(@"\A[0-9]{9}\z")]
    private static partial Regex Pib();
}
