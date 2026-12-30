using System.Text.Encodings.Web;
using System.Text.Unicode;
using Fluid;
using MiniErp.Platform.Printing;

namespace MiniErp.Invoicing.Printing;

/// <summary>
/// One layout of a printed document (ADR-0017): HTML with Liquid placeholders that is part of the assembly. It is filled
/// with a model and turned into a PDF. It is read once, so what holds it is a singleton.
/// </summary>
internal sealed class PdfLayout(HtmlToPdf htmlToPdf, string fileName)
{
    // Strict: a layout that names something the model does not have fails instead of printing an empty place.
    private static readonly TemplateOptions Options = new TemplateOptionsBuilder().WithStrictVariables().WithStrictFilters().Build();

    // Letters of every script stay letters, also in the CSS of the page footer, where HTML entities are not decoded.
    private static readonly HtmlEncoder Encoder = HtmlEncoder.Create(UnicodeRanges.All);

    private readonly IFluidTemplate _layout = new FluidParser().Parse(Read(fileName));

    public async Task<byte[]> CreateAsync(object model) =>
        await htmlToPdf.ConvertAsync(await _layout.RenderAsync(new TemplateContext(model, Options), Encoder));

    private static string Read(string fileName)
    {
        using var stream = typeof(PdfLayout).Assembly.GetManifestResourceStream(fileName)
            ?? throw new InvalidOperationException($"The layout {fileName} is missing from the assembly.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
