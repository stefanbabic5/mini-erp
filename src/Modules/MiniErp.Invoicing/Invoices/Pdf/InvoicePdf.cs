using MiniErp.Invoicing.Printing;
using MiniErp.Platform.Companies;
using MiniErp.Platform.Printing;

namespace MiniErp.Invoicing.Invoices.Pdf;

/// <summary>Makes the PDF of a posted invoice from its layout (ADR-0017). Nothing is stored.</summary>
internal sealed class InvoicePdf(HtmlToPdf htmlToPdf)
{
    private readonly PdfLayout _layout = new(htmlToPdf, "InvoiceLayout.html");

    /// <summary>The invoice must be read together with its lines, their shipments and the VAT amounts. The logo is a PNG; an invoice can be printed without it and without a bank account.</summary>
    public Task<byte[]> CreateAsync(PostedInvoice invoice, byte[]? logo, OwnBankAccount? bankAccount) =>
        _layout.CreateAsync(InvoicePdfModel.From(invoice, logo, bankAccount, InvoicePdfLabels.In(invoice.CustomerLanguage)));
}
