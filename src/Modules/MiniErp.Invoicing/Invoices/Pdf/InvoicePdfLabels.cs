using System.Globalization;
using MiniErp.Platform.Printing;

namespace MiniErp.Invoicing.Invoices.Pdf;

/// <summary>The fixed texts of a printed invoice in one language, and how that language writes numbers and dates. BC: the captions of a report.</summary>
internal sealed record InvoicePdfLabels
{
    /// <summary>The language of the document, as in the lang attribute of HTML.</summary>
    public required string Language { get; init; }

    // Written out instead of taken from a culture: the server may run without culture data (invariant globalization).
    public required NumberFormatInfo Numbers { get; init; }

    public required string DateFormat { get; init; }

    public required string Invoice { get; init; }

    public required string IssueDate { get; init; }

    public required string DueDate { get; init; }

    public required string PlaceOfIssue { get; init; }

    public required string Order { get; init; }

    public required string Seller { get; init; }

    public required string Customer { get; init; }

    public required string TaxId { get; init; }

    public required string RegistrationNo { get; init; }

    public required string BankAccount { get; init; }

    public required string LineNo { get; init; }

    public required string Sku { get; init; }

    public required string ItemName { get; init; }

    public required string Quantity { get; init; }

    public required string UnitPrice { get; init; }

    public required string Vat { get; init; }

    public required string NetAmount { get; init; }

    public required string VatRate { get; init; }

    public required string VatAmount { get; init; }

    public required string Total { get; init; }

    public required string AmountDue { get; init; }

    public required string VatExemption { get; init; }

    public required string VatExemptionLines { get; init; }

    /// <summary>The invoice line has the reason for an exemption in every language; this picks the one to print.</summary>
    public required Func<PostedInvoiceLine, string?> VatExemptionText { get; init; }

    public required string Shipment { get; init; }

    public required string SupplyDate { get; init; }

    public required string Page { get; init; }

    public required string PageOf { get; init; }

    /// <summary>The texts in the given language, or in the default one when the document has none.</summary>
    public static InvoicePdfLabels In(string? language) => (language ?? DocumentLanguages.Default) switch
    {
        DocumentLanguages.Serbian => Serbian,
        DocumentLanguages.English => English,
        _ => throw new InvalidOperationException($"The invoice has no texts in the language {language}."),
    };

    private static readonly InvoicePdfLabels Serbian = new()
    {
        Language = "sr-Latn",
        Numbers = new NumberFormatInfo { NumberDecimalSeparator = ",", NumberGroupSeparator = "." },
        DateFormat = "dd.MM.yyyy.",
        Invoice = "Faktura",
        IssueDate = "Datum izdavanja",
        DueDate = "Datum dospeća",
        PlaceOfIssue = "Mesto izdavanja",
        Order = "Nalog",
        Seller = "Prodavac",
        Customer = "Kupac",
        TaxId = "PIB",
        RegistrationNo = "Matični broj",
        BankAccount = "Tekući račun",
        LineNo = "R.br.",
        Sku = "Šifra",
        ItemName = "Naziv",
        Quantity = "Količina",
        UnitPrice = "Cena",
        Vat = "PDV",
        NetAmount = "Osnovica",
        VatRate = "Stopa PDV",
        VatAmount = "Iznos PDV",
        Total = "Ukupno",
        AmountDue = "Za uplatu (RSD)",
        VatExemption = "Oslobođeno PDV-a",
        VatExemptionLines = "stavke",
        VatExemptionText = line => line.VatExemptionTextSr,
        Shipment = "Otpremnica",
        SupplyDate = "Datum prometa",
        Page = "Strana",
        PageOf = "od",
    };

    private static readonly InvoicePdfLabels English = new()
    {
        Language = "en",
        Numbers = new NumberFormatInfo { NumberDecimalSeparator = ".", NumberGroupSeparator = "," },
        DateFormat = "d MMM yyyy", // the month as a word: 5/6/2026 is read differently in different countries
        Invoice = "Invoice",
        IssueDate = "Issue date",
        DueDate = "Due date",
        PlaceOfIssue = "Place of issue",
        Order = "Order",
        Seller = "Seller",
        Customer = "Customer",
        TaxId = "Tax ID (PIB)",
        RegistrationNo = "Registration no.",
        BankAccount = "Bank account",
        LineNo = "No.",
        Sku = "Item",
        ItemName = "Description",
        Quantity = "Quantity",
        UnitPrice = "Unit price",
        Vat = "VAT",
        NetAmount = "Net amount",
        VatRate = "VAT rate",
        VatAmount = "VAT amount",
        Total = "Total",
        AmountDue = "Amount due (RSD)",
        VatExemption = "Exempt from VAT",
        VatExemptionLines = "lines",
        VatExemptionText = line => line.VatExemptionTextEn,
        Shipment = "Shipment",
        SupplyDate = "Date of supply",
        Page = "Page",
        PageOf = "of",
    };
}
