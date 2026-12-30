using System.Globalization;
using MiniErp.Platform.Printing;

namespace MiniErp.Invoicing.CreditMemos.Pdf;

/// <summary>The fixed texts of a printed credit memo in one language, and how that language writes numbers and dates. BC: the captions of a report.</summary>
internal sealed record CreditMemoPdfLabels
{
    /// <summary>The language of the document, as in the lang attribute of HTML.</summary>
    public required string Language { get; init; }

    // Written out instead of taken from a culture: the server may run without culture data (invariant globalization).
    public required NumberFormatInfo Numbers { get; init; }

    public required string DateFormat { get; init; }

    public required string CreditMemo { get; init; }

    public required string IssueDate { get; init; }

    public required string PlaceOfIssue { get; init; }

    public required string ForInvoice { get; init; }

    public required string InvoiceDated { get; init; }

    public required string Reason { get; init; }

    public required string Seller { get; init; }

    public required string Customer { get; init; }

    public required string TaxId { get; init; }

    public required string RegistrationNo { get; init; }

    public required string LineNo { get; init; }

    public required string Sku { get; init; }

    public required string ItemName { get; init; }

    public required string PriceReduction { get; init; }

    public required string Quantity { get; init; }

    public required string UnitPrice { get; init; }

    public required string Vat { get; init; }

    public required string NetAmount { get; init; }

    public required string VatRate { get; init; }

    public required string VatAmount { get; init; }

    public required string Total { get; init; }

    public required string TotalCredited { get; init; }

    public required string VatExemption { get; init; }

    public required string VatExemptionLines { get; init; }

    /// <summary>The line has the reason for an exemption in every language; this picks the one to print.</summary>
    public required Func<PostedCreditMemoLine, string?> VatExemptionText { get; init; }

    public required string Page { get; init; }

    public required string PageOf { get; init; }

    /// <summary>The texts in the given language, or in the default one when the document has none.</summary>
    public static CreditMemoPdfLabels In(string? language) => (language ?? DocumentLanguages.Default) switch
    {
        DocumentLanguages.Serbian => Serbian,
        DocumentLanguages.English => English,
        _ => throw new InvalidOperationException($"The credit memo has no texts in the language {language}."),
    };

    private static readonly CreditMemoPdfLabels Serbian = new()
    {
        Language = "sr-Latn",
        Numbers = new NumberFormatInfo { NumberDecimalSeparator = ",", NumberGroupSeparator = "." },
        DateFormat = "dd.MM.yyyy.",
        CreditMemo = "Knjižno odobrenje",
        IssueDate = "Datum izdavanja",
        PlaceOfIssue = "Mesto izdavanja",
        ForInvoice = "Uz fakturu",
        InvoiceDated = "od",
        Reason = "Razlog",
        Seller = "Prodavac",
        Customer = "Kupac",
        TaxId = "PIB",
        RegistrationNo = "Matični broj",
        LineNo = "R.br.",
        Sku = "Šifra",
        ItemName = "Naziv",
        PriceReduction = "sniženje cene",
        Quantity = "Količina",
        UnitPrice = "Odobreno po jedinici",
        Vat = "PDV",
        NetAmount = "Osnovica",
        VatRate = "Stopa PDV",
        VatAmount = "Iznos PDV",
        Total = "Ukupno",
        TotalCredited = "Ukupno odobreno (RSD)",
        VatExemption = "Oslobođeno PDV-a",
        VatExemptionLines = "stavke",
        VatExemptionText = line => line.VatExemptionTextSr,
        Page = "Strana",
        PageOf = "od",
    };

    private static readonly CreditMemoPdfLabels English = new()
    {
        Language = "en",
        Numbers = new NumberFormatInfo { NumberDecimalSeparator = ".", NumberGroupSeparator = "," },
        DateFormat = "d MMM yyyy", // the month as a word: 5/6/2026 is read differently in different countries
        CreditMemo = "Credit memo",
        IssueDate = "Issue date",
        PlaceOfIssue = "Place of issue",
        ForInvoice = "For invoice",
        InvoiceDated = "of",
        Reason = "Reason",
        Seller = "Seller",
        Customer = "Customer",
        TaxId = "Tax ID (PIB)",
        RegistrationNo = "Registration no.",
        LineNo = "No.",
        Sku = "Item",
        ItemName = "Description",
        PriceReduction = "price reduction",
        Quantity = "Quantity",
        UnitPrice = "Credited per unit",
        Vat = "VAT",
        NetAmount = "Net amount",
        VatRate = "VAT rate",
        VatAmount = "VAT amount",
        Total = "Total",
        TotalCredited = "Total credited (RSD)",
        VatExemption = "Exempt from VAT",
        VatExemptionLines = "lines",
        VatExemptionText = line => line.VatExemptionTextEn,
        Page = "Page",
        PageOf = "of",
    };
}
