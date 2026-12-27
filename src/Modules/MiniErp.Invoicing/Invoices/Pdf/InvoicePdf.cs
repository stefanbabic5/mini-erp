using System.Text.Encodings.Web;
using System.Text.Unicode;
using Fluid;
using MiniErp.Platform.Companies;
using MiniErp.Platform.Printing;

namespace MiniErp.Invoicing.Invoices.Pdf;

/// <summary>
/// Makes the PDF of a posted invoice: the layout is filled with the invoice's data and the HTML is turned into a PDF
/// (ADR-0017). Nothing is stored. The layout is part of the assembly and is read once, so the service is a singleton.
/// </summary>
internal sealed class InvoicePdf(HtmlToPdf htmlToPdf)
{
    // Strict: a layout that names something the model does not have fails instead of printing an empty place.
    private static readonly TemplateOptions Options = new TemplateOptionsBuilder().WithStrictVariables().WithStrictFilters().Build();

    // Letters of every script stay letters, also in the CSS of the page footer, where HTML entities are not decoded.
    private static readonly HtmlEncoder Encoder = HtmlEncoder.Create(UnicodeRanges.All);

    private readonly IFluidTemplate _layout = new FluidParser().Parse(ReadLayout());

    /// <summary>The invoice must be read together with its lines, their shipments and the VAT amounts. The logo is a PNG; an invoice can be printed without it and without a bank account.</summary>
    public async Task<byte[]> CreateAsync(PostedInvoice invoice, byte[]? logo, OwnBankAccount? bankAccount)
    {
        var model = InvoicePdfModel.From(invoice, logo, bankAccount, InvoicePdfLabels.In(invoice.CustomerLanguage));
        return await htmlToPdf.ConvertAsync(await _layout.RenderAsync(new TemplateContext(model, Options), Encoder));
    }

    private static string ReadLayout()
    {
        const string Name = "InvoiceLayout.html";
        using var stream = typeof(InvoicePdf).Assembly.GetManifestResourceStream(Name)
            ?? throw new InvalidOperationException($"The layout {Name} is missing from the assembly.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
