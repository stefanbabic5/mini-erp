using System.Net;
using System.Net.Sockets;
using MiniErp.Platform.Printing;
using Shouldly;
using UglyToad.PdfPig;

namespace MiniErp.IntegrationTests;

/// <summary>
/// The HTML of a printed document reaches nothing outside itself: not the server's files and not its network
/// (ADR-0017). A layout from outside could otherwise print what only the server can read.
/// </summary>
public class HtmlToPdfTests
{
    private readonly HtmlToPdf _htmlToPdf = new();

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_file_on_the_server_is_not_read(bool absolute)
    {
        var name = $"{Guid.CreateVersion7()}.css";
        var path = Path.Combine(Directory.GetCurrentDirectory(), name);
        await File.WriteAllTextAsync(path, "p::after { content: 'SECRET'; }", TestContext.Current.CancellationToken);
        try
        {
            var text = await PrintAsync($"<link rel='stylesheet' href='{(absolute ? new Uri(path).AbsoluteUri : name)}'><p>Printed</p>");

            text.ShouldBe("Printed");
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task Nothing_is_requested_from_the_network()
    {
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        var url = $"http://127.0.0.1:{((IPEndPoint)server.LocalEndpoint).Port}";

        var text = await PrintAsync($"<link rel='stylesheet' href='{url}/a.css'><img src='{url}/a.png'><p>Printed</p>").WaitAsync(
            TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);

        text.ShouldBe("Printed");
        server.Pending().ShouldBeFalse();
    }

    private async Task<string> PrintAsync(string body)
    {
        using var pdf = PdfDocument.Open(await _htmlToPdf.ConvertAsync($"<!DOCTYPE html><html><head><style>body {{ font-family: 'Noto Sans'; }}</style></head><body>{body}</body></html>"));
        return string.Concat(pdf.GetPages().Select(page => page.Text)).Trim();
    }
}
