using PeachPDF;

namespace MiniErp.Platform.Printing;

/// <summary>
/// Turns HTML with CSS into a PDF (ADR-0017). The fonts are part of the assembly and are read once, so the service
/// is a singleton: letters Noto Sans has (Latin, Cyrillic, Greek) look the same on every machine, also without fonts.
/// </summary>
public sealed class HtmlToPdf
{
    private readonly byte[][] _fonts = [ReadFont("NotoSans-Regular.ttf"), ReadFont("NotoSans-Bold.ttf")];

    public async Task<byte[]> ConvertAsync(string html)
    {
        var generator = new PdfGenerator();
        foreach (var font in _fonts)
        {
            await generator.AddFontFromStream(new MemoryStream(font));
        }

        // The library reads local files unless told otherwise; the network only with a NetworkLoader, which is not set.
        var document = await generator.GeneratePdf(html, new PdfGenerateConfig { AllowLocalFileAccess = false });
        using var pdf = new MemoryStream();
        document.Save(pdf);
        return pdf.ToArray();
    }

    private static byte[] ReadFont(string name)
    {
        using var stream = typeof(HtmlToPdf).Assembly.GetManifestResourceStream(name)
            ?? throw new InvalidOperationException($"The font {name} is missing from the assembly.");
        using var bytes = new MemoryStream();
        stream.CopyTo(bytes);
        return bytes.ToArray();
    }
}
