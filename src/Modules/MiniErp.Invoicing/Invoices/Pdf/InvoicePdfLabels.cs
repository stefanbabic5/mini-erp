namespace MiniErp.Invoicing.Invoices.Pdf;

/// <summary>The fixed texts of a printed invoice in one language. BC: the captions of a report.</summary>
internal sealed record InvoicePdfLabels
{
    /// <summary>The language of the document, as in the lang attribute of HTML.</summary>
    public required string Language { get; init; }

    public required string Invoice { get; init; }

    public required string IssueDate { get; init; }

    public required string Order { get; init; }

    public required string Seller { get; init; }

    public required string Customer { get; init; }

    public required string TaxId { get; init; }

    public required string RegistrationNo { get; init; }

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

    public required string Shipment { get; init; }

    public required string SupplyDate { get; init; }

    public required string Page { get; init; }

    public required string PageOf { get; init; }

    public static readonly InvoicePdfLabels Serbian = new()
    {
        Language = "sr-Latn",
        Invoice = "Faktura",
        IssueDate = "Datum izdavanja",
        Order = "Nalog",
        Seller = "Prodavac",
        Customer = "Kupac",
        TaxId = "PIB",
        RegistrationNo = "Matični broj",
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
        Shipment = "Otpremnica",
        SupplyDate = "Datum prometa",
        Page = "Strana",
        PageOf = "od",
    };
}
