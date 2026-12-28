using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MiniErp.IntegrationTests.Catalog;
using MiniErp.IntegrationTests.Sales;
using Npgsql;
using Shouldly;
using UglyToad.PdfPig;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;
using static MiniErp.IntegrationTests.Invoicing.InvoiceTestData;
using static MiniErp.IntegrationTests.Sales.SalesOrderTestData;

namespace MiniErp.IntegrationTests.Invoicing;

/// <summary>
/// The reason for a VAT exemption on its way from the item to the printed invoice (BR-23): the order line copies it
/// from the item, the invoice line from the order line. The VAT law wants it on the invoice (article 42).
/// </summary>
public class VatExemptionOnInvoiceTests(ApiFactory api)
{
    private const string ReasonsUrl = "/api/catalog/vat-exemption-reasons";
    private const string ItemsUrl = "/api/catalog/items";

    private readonly SalesOrderTestData _orders = new(api);

    private readonly InvoiceTestData _invoices = new(api);

    private sealed record Exemption(string Code, string TextSr, string TextEn);

    private sealed record Line(int LineNo, string Sku, Exemption? VatExemption);

    private sealed record Document(Guid Id, Line[] Lines);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task BR23_the_order_and_the_invoice_keep_the_reason_the_item_had_when_the_line_was_added()
    {
        var company = await _invoices.CreateSellerAsync();
        using var admin = api.CreateClientFor(company.Tenant, "Admin");
        var land = await _invoices.CreateItemAsync(company, "LAND", 100m, "Exempt");
        var bolt = await _invoices.CreateItemAsync(company, "BOLT", 1m, "Standard");
        var order = await _invoices.ShippedOrderAsync(company, (land, 2m), (bolt, 1m));
        var expected = new Exemption("PDV-RS-LAND", "Tekst", "Text");
        var first = await InvoiceAsync(admin, order, null, (order.Lines[0].Id, 1m), (order.Lines[1].Id, 1m));

        // The text is corrected and the item gets another reason; the agreed order and its invoices stay as they were.
        var item = (await admin.GetFromJsonAsync<JsonElement>($"{ItemsUrl}/{land}", Ct)).GetProperty("vatExemptionReasonId").GetGuid();
        await ChangeAsync(admin, $"{ReasonsUrl}/{item}", new { textSr = "Ispravljen", textEn = "Corrected" });
        var other = await VatExemptionReasonTests.CreateReasonAsync(admin, "PDV-RS-25-2-3a");
        await ChangeAsync(admin, $"{ItemsUrl}/{land}", new { name = "Land", unitPrice = 100m, vatRate = "Exempt", vatExemptionReasonId = other });
        order = await _orders.ReadOrderAsync(company, order.Id);
        var second = await InvoiceAsync(admin, order, null, (order.Lines[0].Id, 1m));

        second.StatusCode.ShouldBe(HttpStatusCode.Created);
        (await admin.GetFromJsonAsync<Document>($"{OrdersUrl}/{order.Id}", Ct))!.Lines.ShouldBe([new Line(1, "LAND", expected), new Line(2, "BOLT", null)]);
        (await admin.GetFromJsonAsync<Document>(first.Headers.Location, Ct))!.Lines.ShouldBe([new Line(1, "LAND", expected), new Line(2, "BOLT", null)]);
        (await second.Content.ReadFromJsonAsync<Document>(Ct))!.Lines.ShouldBe([new Line(1, "LAND", expected)]);
    }

    /// <summary>
    /// An item entered before reasons existed can be on an order. The invoice cannot be corrected later, so it is
    /// refused before it gets a number, but only when it has such a line.
    /// </summary>
    [Fact]
    public async Task BR23_an_invoice_of_an_exempt_line_without_a_reason_is_refused_and_takes_no_number()
    {
        var company = await _invoices.CreateSellerAsync();
        var land = await _invoices.CreateItemAsync(company, "LAND", 100m, "Exempt");
        var bolt = await _invoices.CreateItemAsync(company, "BOLT", 1m, "Standard");
        var order = await _invoices.ShippedOrderAsync(company, (land, 1m), (bolt, 1m));
        await ExecuteAsync(
            "UPDATE sales.sales_order_lines SET vat_exemption_code = NULL, vat_exemption_text_sr = NULL, vat_exemption_text_en = NULL WHERE id = @id AND tenant_id = @tenant",
            order.Lines[0].Id, company);

        using var finance = api.CreateClientFor(company.Tenant, "Finance");

        await ShouldBeConflictAsync(
            await InvoiceAsync(finance, order, null, (order.Lines[0].Id, 1m), (order.Lines[1].Id, 1m)), "invoicing.vat_exemption_reason_missing");

        var posted = await InvoiceAsync(finance, order, null, (order.Lines[1].Id, 1m));
        posted.StatusCode.ShouldBe(HttpStatusCode.Created);
        (await posted.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("no").GetString().ShouldEndWith("-00001");
    }

    [Theory]
    [InlineData(null, "Oslobođeno PDV-a", "stavke: 1, 3", "stavke: 4", "Član 25 <2>", "Article 25 <2>")]
    [InlineData("en", "Exempt from VAT", "lines: 1, 3", "lines: 4", "Article 25 <2>", "Član 25 <2>")]
    public async Task BR23_the_pdf_prints_every_reason_once_with_its_lines_in_the_customers_language(
        string? language, string title, string firstLines, string secondLines, string text, string otherText)
    {
        var company = await _invoices.CreateSellerAsync();
        using var admin = api.CreateClientFor(company.Tenant, "Admin");
        await ChangeAsync(admin, $"/api/sales/customers/{company.CustomerId}",
            new { name = "Alfa d.o.o.", taxId = "100002887", registrationNo = "07023014", address = "Bulevar 1", postalCode = "11000", city = "Beograd", language });
        var created = await admin.PostAsJsonAsync(ReasonsUrl, new { code = "PDV-RS-25-2-2", textSr = "Član 25 <2>", textEn = "Article 25 <2>" }, Ct);
        var reason = (await created.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetGuid();
        var land = await _invoices.CreateItemAsync(company, "LAND", 1m, "Exempt", vatExemptionReasonId: reason);
        var bolt = await _invoices.CreateItemAsync(company, "BOLT", 1m, "Standard");
        var field = await _invoices.CreateItemAsync(company, "FIELD", 1m, "Exempt", vatExemptionReasonId: reason);
        var used = await _invoices.CreateItemAsync(company, "USED", 1m, "Exempt");
        var order = await _invoices.ShippedOrderAsync(company, (land, 1m), (bolt, 1m), (field, 1m), (used, 1m));

        var with = await PrintAsync(await InvoiceAsync(admin, order, null, order.Lines.Select(line => (line.Id, 1m)).ToArray()));
        var plain = await _invoices.ShippedOrderAsync(company, (bolt, 1m));
        var without = await PrintAsync(await InvoiceAsync(admin, plain, null, (plain.Lines[0].Id, 1m)));

        with.ShouldContain(title);
        with.ShouldContain($"{text} (PDV-RS-25-2-2), {firstLines}");
        with.ShouldContain($"(PDV-RS-USED), {secondLines}");
        with.Split("PDV-RS-25-2-2").Length.ShouldBe(2, "printed once");
        with.ShouldNotContain(otherText);
        without.ShouldNotContain(title);

        Task<string> PrintAsync(HttpResponseMessage posted) => PrintedTextAsync(admin, posted);
    }

    /// <summary>An item entered before reasons existed. The line would keep the missing reason for good, also after the item gets one.</summary>
    [Fact]
    public async Task BR23_an_exempt_item_without_a_reason_cannot_be_added_to_an_order_until_it_gets_one()
    {
        var company = await _invoices.CreateSellerAsync();
        var land = await _invoices.CreateItemAsync(company, "LAND", 100m, "Exempt");
        using var admin = api.CreateClientFor(company.Tenant, "Admin");
        var reason = (await admin.GetFromJsonAsync<JsonElement>($"{ItemsUrl}/{land}", Ct)).GetProperty("vatExemptionReasonId").GetGuid();
        await ExecuteAsync("UPDATE catalog.items SET vat_exemption_reason_id = NULL WHERE id = @id AND tenant_id = @tenant", land, company);
        var (orderId, etag) = await _orders.CreateOrderAsync(company);
        var url = $"{OrdersUrl}/{orderId}/lines";
        var line = new { itemId = land, quantity = 1m };

        await ShouldBeConflictAsync(await SendAsync(admin, HttpMethod.Post, url, etag, line), "sales.vat_exemption_reason_missing");

        await ChangeAsync(admin, $"{ItemsUrl}/{land}", new { name = "Land", unitPrice = 100m, vatRate = "Exempt", vatExemptionReasonId = reason });
        (await SendAsync(admin, HttpMethod.Post, url, etag, line)).StatusCode.ShouldBe(HttpStatusCode.Created);
    }

    [Fact]
    public async Task BR23_the_pdf_prints_both_texts_of_one_code_when_it_was_changed_between_two_lines()
    {
        var company = await _invoices.CreateSellerAsync();
        using var admin = api.CreateClientFor(company.Tenant, "Admin");
        var reason = await VatExemptionReasonTests.CreateReasonAsync(admin, "PDV-RS-25-2-2");
        var land = await _invoices.CreateItemAsync(company, "LAND", 1m, "Exempt", vatExemptionReasonId: reason);
        var field = await _invoices.CreateItemAsync(company, "FIELD", 1m, "Exempt", vatExemptionReasonId: reason);
        var order = await _invoices.ShippedOrderAsync(company, (land, 1m), (field, 1m));
        await ExecuteAsync("UPDATE sales.sales_order_lines SET vat_exemption_text_sr = 'Ispravljen' WHERE id = @id AND tenant_id = @tenant", order.Lines[1].Id, company);

        var text = await PrintedTextAsync(admin, await InvoiceAsync(admin, order, null, (order.Lines[0].Id, 1m), (order.Lines[1].Id, 1m)));

        text.ShouldContain("Tekst (PDV-RS-25-2-2), stavke: 1");
        text.ShouldContain("Ispravljen (PDV-RS-25-2-2), stavke: 2");
    }

    [Fact]
    public async Task BR23_an_exempt_invoice_posted_before_reasons_existed_is_printed_without_them()
    {
        var company = await _invoices.CreateSellerAsync();
        using var admin = api.CreateClientFor(company.Tenant, "Admin");
        var land = await _invoices.CreateItemAsync(company, "LAND", 1m, "Exempt");
        var order = await _invoices.ShippedOrderAsync(company, (land, 1m));
        var posted = await InvoiceAsync(admin, order, null, (order.Lines[0].Id, 1m));
        var id = (await posted.Content.ReadFromJsonAsync<Document>(Ct))!.Id;
        await ExecuteAsync(
            "UPDATE invoicing.posted_invoice_lines SET vat_exemption_code = NULL, vat_exemption_text_sr = NULL, vat_exemption_text_en = NULL WHERE invoice_id = @id AND tenant_id = @tenant",
            id, company);

        var text = await PrintedTextAsync(admin, posted);

        text.ShouldContain("LAND");
        text.ShouldNotContain("Oslobođeno PDV-a");
    }

    private static async Task<string> PrintedTextAsync(HttpClient client, HttpResponseMessage posted)
    {
        using var pdf = PdfDocument.Open(await client.GetByteArrayAsync($"{posted.Headers.Location}/pdf", Ct));
        return string.Join(' ', ContentOrderTextExtractor.GetText(pdf.GetPages().Single()).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
    }

    /// <summary>Makes a row look as it did before BR-23, which the API no longer allows.</summary>
    private async Task ExecuteAsync(string sql, Guid id, Company company)
    {
        // As the owner: the application role may not change a posted invoice (BR-06).
        await using var owner = NpgsqlDataSource.Create(api.OwnerConnectionString);
        await using var command = owner.CreateCommand(sql);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("tenant", company.Tenant);
        (await command.ExecuteNonQueryAsync(Ct)).ShouldBe(1);
    }

    private static async Task ChangeAsync(HttpClient admin, string url, object body)
    {
        var etag = (await admin.GetAsync(url, Ct)).Headers.ETag!.Tag;
        (await SendAsync(admin, HttpMethod.Put, url, etag, body)).StatusCode.ShouldBe(HttpStatusCode.OK);
    }
}
