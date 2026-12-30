using MiniErp.Invoicing.Printing;
using MiniErp.Platform.Printing;

namespace MiniErp.Invoicing.CreditMemos.Pdf;

/// <summary>
/// Makes the PDF of a posted credit memo, from a layout of its own (ADR-0017, ADR-0025): a change of the invoice's layout
/// does not change it. Nothing is stored.
/// </summary>
internal sealed class CreditMemoPdf(HtmlToPdf htmlToPdf)
{
    private readonly PdfLayout _layout = new(htmlToPdf, "CreditMemoLayout.html");

    /// <summary>The credit memo must be read together with its lines and the VAT amounts. The logo is a PNG, or none.</summary>
    public Task<byte[]> CreateAsync(PostedCreditMemo memo, byte[]? logo) =>
        _layout.CreateAsync(CreditMemoPdfModel.From(memo, logo, CreditMemoPdfLabels.In(memo.CustomerLanguage)));
}
