using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using MiniErp.IntegrationTests.Sales;
using MiniErp.Platform.Printing;
using Npgsql;
using Shouldly;
using UglyToad.PdfPig;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;
using static MiniErp.IntegrationTests.Invoicing.InvoiceTestData;
using static MiniErp.IntegrationTests.Sales.SalesOrderTestData;

namespace MiniErp.IntegrationTests.Invoicing;

/// <summary>
/// <c>GET /api/invoicing/invoices/{id}/pdf</c>: the printed invoice, made from the posted invoice on every request
/// (ADR-0017). The tests read the text back from the PDF.
/// </summary>
public class InvoicePdfTests(ApiFactory api)
{
    private readonly InvoiceTestData _invoices = new(api);

    private readonly SalesOrderTestData _orders = new(api);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task The_pdf_shows_the_invoice_as_it_was_posted()
    {
        var company = await _invoices.CreateSellerAsync();
        var bolt = await _invoices.CreateItemAsync(company, "BOLT", 1000.03m, "Standard");
        var bread = await _invoices.CreateItemAsync(company, "BREAD", 50m, "Reduced");
        var order = await _invoices.ShippedOrderAsync(company, (bolt, 3m), (bread, 2.5m));
        using var finance = api.CreateClientFor(company.Tenant, "Finance");
        var posted = await InvoiceAsync(finance, order, null, (order.Lines[0].Id, 3m), (order.Lines[1].Id, 2.5m));
        var invoice = await posted.Content.ReadFromJsonAsync<JsonElement>(Ct);
        var no = invoice.GetProperty("no").GetString();
        var date = DateOnly.Parse(invoice.GetProperty("postingDate").GetString()!).ToString("dd.MM.yyyy.");

        var response = await finance.GetAsync($"{posted.Headers.Location}/pdf", Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        response.Content.Headers.ContentType!.MediaType.ShouldBe("application/pdf");
        response.Content.Headers.ContentDisposition!.FileName.ShouldBe($"{no}.pdf");
        var page = (await ReadPagesAsync(response)).ShouldHaveSingleItem();
        page.ShouldContain($"Faktura {no}");
        page.ShouldContain($"Datum izdavanja: {date}");
        page.ShouldContain($"Datum dospeća: {date}");
        page.ShouldContain("Nalog: SO-00001");
        page.ShouldContain("Prodavac d.o.o.");
        page.ShouldContain("Mesto izdavanja: Novi Sad");
        page.ShouldContain("Ulica 2 21000 Novi Sad");
        page.ShouldContain("PIB: 101134702");
        page.ShouldContain("Matični broj: 17162543");
        page.ShouldContain("Alfa d.o.o.");
        page.ShouldContain("Bulevar 1 11000 Beograd");
        page.ShouldContain("Matični broj: 07023014");
        page.ShouldContain("PIB: 100002887");
        page.ShouldContain("1 BOLT Item BOLT 3 kom 1.000,03 20% 3.000,09");
        page.ShouldContain("2 BREAD Item BREAD 2,5 kom 50,00 10% 125,00");
        page.ShouldContain("20% 3.000,09 600,02");
        page.ShouldContain("10% 125,00 12,50");
        page.ShouldContain("Ukupno 3.125,09 612,52");
        page.ShouldContain("Za uplatu (RSD): 3.737,61");
        page.ShouldContain("Strana 1 od 1");
    }

    [Fact]
    public async Task The_pdf_for_a_customer_with_english_is_in_english()
    {
        var company = await _invoices.CreateSellerAsync();
        await SetLanguageAsync(company, "en", await CreateTermsAsync(company, 30));
        var bolt = await _invoices.CreateItemAsync(company, "BOLT", 1000.03m, "Standard", "Šraf");
        var order = await _invoices.ShippedOrderAsync(company, (bolt, 2.5m));
        await _invoices.MoveShipmentAsync(company, "SHIP-00001", new DateTimeOffset(2026, 6, 1, 10, 0, 0, TimeSpan.Zero));
        using var finance = api.CreateClientFor(company.Tenant, "Finance");
        var posted = await InvoiceAsync(finance, order, new DateOnly(2026, 6, 5), (order.Lines[0].Id, 2.5m));

        var page = (await ReadPagesAsync(await finance.GetAsync($"{posted.Headers.Location}/pdf", Ct))).ShouldHaveSingleItem();

        page.ShouldContain("Invoice INV-26-00001");
        page.ShouldContain("Issue date: 5 Jun 2026");
        page.ShouldContain("Due date: 5 Jul 2026");
        page.ShouldContain("Place of issue: Novi Sad");
        page.ShouldContain("Registration no.: 17162543");
        page.ShouldContain("1 BOLT Šraf 2.5 kom 1,000.03 20% 2,500.08");
        page.ShouldContain("Total 2,500.08 500.02");
        page.ShouldContain("Amount due (RSD): 3,000.10");
        page.ShouldContain("Shipment Date of supply SHIP-00001 1 Jun 2026");
        page.ShouldContain("Page 1 of 1");
        page.ShouldNotContain("Faktura");
    }

    /// <summary>
    /// The logo belongs to the look of the document, not to its data: it is not copied to the invoice, so also an
    /// invoice posted before the upload is printed with the current one.
    /// </summary>
    [Fact]
    public async Task The_pdf_has_the_current_logo_of_the_company_also_on_an_older_invoice()
    {
        var company = await _invoices.CreateSellerAsync();
        var bolt = await _invoices.CreateItemAsync(company, "BOLT", 1m, "Standard");
        var order = await _invoices.ShippedOrderAsync(company, (bolt, 1m));
        using var admin = api.CreateClientFor(company.Tenant, "Admin");
        var pdfUrl = $"{(await InvoiceAsync(admin, order, null, (order.Lines[0].Id, 1m))).Headers.Location}/pdf";
        (await ReadImagesAsync(await admin.GetAsync(pdfUrl, Ct))).ShouldBeEmpty();

        await ChangeLogoAsync(admin, HttpMethod.Put, CompanyLogoTests.Picture(400, 100));
        var wide = (await ReadImagesAsync(await admin.GetAsync(pdfUrl, Ct))).ShouldHaveSingleItem();
        await ChangeLogoAsync(admin, HttpMethod.Put, CompanyLogoTests.Picture(100, 400));
        var high = (await ReadImagesAsync(await admin.GetAsync(pdfUrl, Ct))).ShouldHaveSingleItem();
        await ChangeLogoAsync(admin, HttpMethod.Delete, null);
        (await ReadImagesAsync(await admin.GetAsync(pdfUrl, Ct))).ShouldBeEmpty();

        // In millimetres: at most 60 x 20, with the proportions of the picture.
        (wide.Width, wide.Height).ShouldBe((60, 15));
        (high.Width, high.Height).ShouldBe((5, 20));
    }

    /// <summary>A language that customers may have but a document has no texts for would fail only when somebody prints.</summary>
    [Fact]
    public async Task An_invoice_and_its_credit_memo_can_be_printed_in_every_language_a_customer_can_have()
    {
        var company = await _invoices.CreateSellerAsync();
        var bolt = await _invoices.CreateItemAsync(company, "BOLT", 1m, "Standard");
        using var admin = api.CreateClientFor(company.Tenant, "Admin");

        foreach (var language in DocumentLanguages.All)
        {
            await SetLanguageAsync(company, language);
            var order = await _invoices.ShippedOrderAsync(company, (bolt, 1m));
            var posted = await InvoiceAsync(admin, order, null, (order.Lines[0].Id, 1m));

            (await admin.GetAsync($"{posted.Headers.Location}/pdf", Ct)).StatusCode.ShouldBe(HttpStatusCode.OK, language);

            var invoiced = await _orders.ReadOrderAsync(company, order.Id);
            var credited = await SendAsync(
                admin, HttpMethod.Post, $"{posted.Headers.Location}/credit-memos", invoiced.ETag,
                new { reason = "Wrong", lines = new[] { new { invoiceLineNo = 1, quantity = 1m } } });
            (await admin.GetAsync($"{credited.Headers.Location}/pdf", Ct)).StatusCode.ShouldBe(HttpStatusCode.OK, language);
        }
    }

    /// <summary>The order copies the customer's language like its name and address, and the invoice takes the order's copy.</summary>
    [Fact]
    public async Task BR08_an_order_and_its_invoice_keep_the_language_the_customer_had()
    {
        var company = await _invoices.CreateSellerAsync();
        await SetLanguageAsync(company, "en");
        var bolt = await _invoices.CreateItemAsync(company, "BOLT", 1m, "Standard");
        var order = await _invoices.ShippedOrderAsync(company, (bolt, 1m));
        await SetLanguageAsync(company, "sr");
        using var admin = api.CreateClientFor(company.Tenant, "Admin");

        var posted = await InvoiceAsync(admin, order, null, (order.Lines[0].Id, 1m));

        (await admin.GetFromJsonAsync<JsonElement>($"{OrdersUrl}/{order.Id}", Ct)).GetProperty("customerLanguage").GetString().ShouldBe("en");
        (await posted.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("customerLanguage").GetString().ShouldBe("en");
        (await ReadPagesAsync(await admin.GetAsync($"{posted.Headers.Location}/pdf", Ct)))[0].ShouldContain("Invoice INV-");
    }

    /// <summary>The date of supply (article 42 of the VAT law) is the day in Belgrade on which each shipment was posted.</summary>
    [Fact]
    public async Task The_pdf_lists_every_charged_shipment_once_with_its_date()
    {
        var company = await _invoices.CreateSellerAsync();
        var bolt = await _invoices.CreateItemAsync(company, "BOLT", 1m, "Standard");
        var nut = await _invoices.CreateItemAsync(company, "NUT", 1m, "Standard");
        var order = await _orders.CreateReleasedOrderAsync(company, (bolt, 5m), (nut, 1m));
        using var admin = api.CreateClientFor(company.Tenant, "Admin");
        (await ShipAsync(admin, order, (order.Lines[0].Id, 2m), (order.Lines[1].Id, 1m))).StatusCode.ShouldBe(HttpStatusCode.Created);
        order = await _invoices.ShipLineAsync(company, await _orders.ReadOrderAsync(company, order.Id), 2m);
        order = await _invoices.ShipLineAsync(company, order, 1m);
        await _invoices.MoveShipmentAsync(company, "SHIP-00001", new DateTimeOffset(2026, 6, 1, 10, 0, 0, TimeSpan.Zero));
        await _invoices.MoveShipmentAsync(company, "SHIP-00002", new DateTimeOffset(2026, 6, 3, 23, 30, 0, TimeSpan.Zero));
        await _invoices.MoveShipmentAsync(company, "SHIP-00003", new DateTimeOffset(2026, 6, 5, 10, 0, 0, TimeSpan.Zero));

        var posted = await InvoiceAsync(admin, order, new DateOnly(2026, 6, 5), (order.Lines[0].Id, 4m), (order.Lines[1].Id, 1m));

        var page = (await ReadPagesAsync(await admin.GetAsync($"{posted.Headers.Location}/pdf", Ct))).ShouldHaveSingleItem();
        page.ShouldContain("Datum izdavanja: 05.06.2026.");
        page.ShouldContain("Otpremnica Datum prometa SHIP-00001 01.06.2026. SHIP-00002 04.06.2026.");
        page.Split("SHIP-00001").Length.ShouldBe(2);
        page.ShouldNotContain("SHIP-00003");
    }

    [Fact]
    public async Task Names_are_printed_as_they_were_entered_and_never_read_as_html()
    {
        const string Name = "Šraf <b>đ</b> & \"Ђорђе\" {{ No }} <img src='http://127.0.0.1/x'>";
        var company = await _invoices.CreateSellerAsync();
        var item = await _invoices.CreateItemAsync(company, "BOLT", 1m, "Standard", Name);
        var order = await _invoices.ShippedOrderAsync(company, (item, 1m));
        using var finance = api.CreateClientFor(company.Tenant, "Finance");
        var posted = await InvoiceAsync(finance, order, null, (order.Lines[0].Id, 1m));

        var page = (await ReadPagesAsync(await finance.GetAsync($"{posted.Headers.Location}/pdf", Ct))).ShouldHaveSingleItem();

        // Without spaces: a long name is broken into rows inside its cell.
        page.Replace(" ", "").ShouldContain(Name.Replace(" ", ""));
    }

    /// <summary>With 56 lines the totals would end one page and the amount due start the next, if the layout let them.</summary>
    [Fact]
    public async Task A_long_invoice_repeats_the_header_of_the_lines_and_keeps_the_totals_together()
    {
        var company = await _invoices.CreateSellerAsync();
        var items = new List<(Guid ItemId, decimal Quantity)>();
        for (var no = 1; no <= 56; no++)
        {
            items.Add((await _invoices.CreateItemAsync(company, $"ITEM{no}", 1m, "Standard"), 1m));
        }

        var order = await _invoices.ShippedOrderAsync(company, items.ToArray());
        using var finance = api.CreateClientFor(company.Tenant, "Finance");
        var posted = await InvoiceAsync(finance, order, null, order.Lines.Select(line => (line.Id, 1m)).ToArray());

        var pages = await ReadPagesAsync(await finance.GetAsync($"{posted.Headers.Location}/pdf", Ct));

        pages.Count.ShouldBeGreaterThan(1);
        pages[0].ShouldContain("Šifra Naziv Količina");
        pages[1].ShouldContain("Šifra Naziv Količina");
        pages[0].ShouldContain($"Strana 1 od {pages.Count}");
        pages[^1].ShouldContain($"Strana {pages.Count} od {pages.Count}");
        pages[^1].ShouldContain("Stopa PDV Osnovica Iznos PDV 20% 56,00 11,20 Ukupno 56,00 11,20");
        pages[^1].ShouldContain("Za uplatu (RSD): 67,20");
        string.Join(' ', pages).ShouldContain("56 ITEM56 Item ITEM56 1 kom 1,00 20% 1,00");
    }

    /// <summary>A prefix may contain a slash, which cannot be in a file name.</summary>
    [Fact]
    public async Task The_file_name_has_no_slash_when_the_number_has_one()
    {
        var company = await _invoices.CreateSellerAsync();
        var bolt = await _invoices.CreateItemAsync(company, "BOLT", 1m, "Standard");
        var order = await _invoices.ShippedOrderAsync(company, (bolt, 1m));
        using var admin = api.CreateClientFor(company.Tenant, "Admin");
        (await admin.PutAsJsonAsync("/api/platform/number-series/INV/2026", new { prefix = "F/", digits = 3 }, Ct)).IsSuccessStatusCode.ShouldBeTrue();
        await _invoices.MoveShipmentAsync(company, "SHIP-00001", new DateTimeOffset(2026, 6, 1, 10, 0, 0, TimeSpan.Zero));
        var posted = await InvoiceAsync(admin, order, new DateOnly(2026, 6, 1), (order.Lines[0].Id, 1m));

        var response = await admin.GetAsync($"{posted.Headers.Location}/pdf", Ct);

        (await ReadPagesAsync(response))[0].ShouldContain("Faktura F/26-001");
        response.Content.Headers.ContentDisposition!.FileName.ShouldBe("F-26-001.pdf");
    }

    /// <summary>
    /// The account is where the customer pays now, not a copy on the invoice: an older invoice printed again must not
    /// send the money to an account the company has left.
    /// </summary>
    [Fact]
    public async Task BR21_the_pdf_has_the_current_main_bank_account_also_on_an_older_invoice()
    {
        var company = await _invoices.CreateSellerAsync();
        var bolt = await _invoices.CreateItemAsync(company, "BOLT", 1m, "Standard");
        var order = await _invoices.ShippedOrderAsync(company, (bolt, 1m));
        using var admin = api.CreateClientFor(company.Tenant, "Admin");
        var url = $"{(await InvoiceAsync(admin, order, null, (order.Lines[0].Id, 1m))).Headers.Location}/pdf";
        (await PageAsync()).ShouldNotContain("Tekući račun");

        await CreateAccountAsync("Prva banka", "840-714112843-10");
        var secondId = await CreateAccountAsync("Druga <banka>", "840-711111843-52");
        var withFirst = await PageAsync();
        withFirst.ShouldContain("Tekući račun: 840-0000714112843-10, Prva banka");
        withFirst.ShouldNotContain("840-0000711111843-52");

        (await admin.PostAsync($"{BankAccountTests.Url}/{secondId}/make-main", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        var withSecond = await PageAsync();
        withSecond.ShouldContain("Tekući račun: 840-0000711111843-52, Druga <banka>");
        withSecond.ShouldNotContain("840-0000714112843-10");

        await SetLanguageAsync(company, "en");
        var english = await _invoices.ShippedOrderAsync(company, (bolt, 1m));
        var englishUrl = $"{(await InvoiceAsync(admin, english, null, (english.Lines[0].Id, 1m))).Headers.Location}/pdf";
        (await ReadPagesAsync(await admin.GetAsync(englishUrl, Ct)))[0].ShouldContain("Bank account: 840-0000711111843-52, Druga <banka>");

        async Task<string> PageAsync() => (await ReadPagesAsync(await admin.GetAsync(url, Ct)))[0];

        async Task<Guid> CreateAccountAsync(string bankName, string accountNo)
        {
            var response = await admin.PostAsJsonAsync(BankAccountTests.Url, new { bankName, accountNo }, Ct);
            response.StatusCode.ShouldBe(HttpStatusCode.Created);
            return (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetGuid();
        }
    }

    /// <summary>An invoice posted when the address was one text has no parts of it, and it cannot get them any more (BR-06).</summary>
    [Fact]
    public async Task An_invoice_from_before_the_parts_of_an_address_is_printed_without_them()
    {
        var company = await _invoices.CreateSellerAsync();
        var bolt = await _invoices.CreateItemAsync(company, "BOLT", 1m, "Standard");
        var order = await _invoices.ShippedOrderAsync(company, (bolt, 1m));
        using var admin = api.CreateClientFor(company.Tenant, "Admin");
        var posted = await InvoiceAsync(admin, order, null, (order.Lines[0].Id, 1m));
        await using (var owner = NpgsqlDataSource.Create(api.OwnerConnectionString))
        {
            await using var command = owner.CreateCommand("""
                UPDATE invoicing.posted_invoices
                SET seller_postal_code = '', seller_city = '', customer_postal_code = '', customer_city = '', customer_registration_no = ''
                WHERE tenant_id = @tenant
                """);
            command.Parameters.AddWithValue("tenant", company.Tenant);
            (await command.ExecuteNonQueryAsync(Ct)).ShouldBe(1);
        }

        var page = (await ReadPagesAsync(await admin.GetAsync($"{posted.Headers.Location}/pdf", Ct)))[0];

        page.ShouldNotContain("Mesto izdavanja");
        page.Split("Matični broj").Length.ShouldBe(2, "only the seller's registration number");
        page.ShouldContain("Ulica 2");
        page.ShouldContain("Bulevar 1");
    }

    [Fact]
    public async Task BR13_the_pdf_of_another_tenants_invoice_is_not_found()
    {
        var owner = await _invoices.CreateSellerAsync();
        var bolt = await _invoices.CreateItemAsync(owner, "BOLT", 1m, "Standard");
        var order = await _invoices.ShippedOrderAsync(owner, (bolt, 1m));
        using var ownerClient = api.CreateClientFor(owner.Tenant, "Admin");
        var posted = await InvoiceAsync(ownerClient, order, null, (order.Lines[0].Id, 1m));
        using var intruder = api.CreateClientFor(Guid.CreateVersion7(), "Admin");

        (await intruder.GetAsync($"{posted.Headers.Location}/pdf", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await ownerClient.GetAsync($"{posted.Headers.Location}/pdf", Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    internal static async Task ChangeLogoAsync(HttpClient admin, HttpMethod method, byte[]? file)
    {
        var etag = (await admin.GetAsync("/api/platform/company", Ct)).Headers.ETag!.Tag;
        var request = new HttpRequestMessage(method, "/api/platform/company/logo");
        request.Headers.IfMatch.Add(new EntityTagHeaderValue(etag));
        if (file is not null)
        {
            request.Content = new ByteArrayContent(file);
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("image/png");
        }

        (await admin.SendAsync(request, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
    }

    /// <summary>The size of every picture in the PDF, in whole millimetres.</summary>
    internal static async Task<List<(int Width, int Height)>> ReadImagesAsync(HttpResponseMessage response)
    {
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        using var pdf = PdfDocument.Open(await response.Content.ReadAsByteArrayAsync(Ct));
        return pdf.GetPages()
            .SelectMany(page => page.GetImages())
            .Select(image => (Millimetres(image.BoundingBox.Width), Millimetres(image.BoundingBox.Height)))
            .ToList();

        static int Millimetres(double points) => (int)Math.Round(points / 72 * 25.4);
    }

    private async Task<Guid> CreateTermsAsync(Company company, int dueDays)
    {
        using var admin = api.CreateClientFor(company.Tenant, "Admin");
        var response = await admin.PostAsJsonAsync("/api/sales/payment-terms", new { code = "TERMS", name = "Terms", dueDays }, Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.Created);
        return (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetGuid();
    }

    private async Task SetLanguageAsync(Company company, string language, Guid? paymentTermsId = null)
    {
        using var admin = api.CreateClientFor(company.Tenant, "Admin");
        var url = $"/api/sales/customers/{company.CustomerId}";
        var etag = (await admin.GetAsync(url, Ct)).Headers.ETag!.Tag;
        var body = new { name = "Alfa d.o.o.", taxId = "100002887", registrationNo = "07023014", address = "Bulevar 1", postalCode = "11000", city = "Beograd", language, paymentTermsId };
        (await SendAsync(admin, HttpMethod.Put, url, etag, body)).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    /// <summary>
    /// The text of every page, with one space between the words. Every letter must be in the embedded font: a machine
    /// with fonts would otherwise use its own, and a container without fonts would print nothing readable.
    /// </summary>
    private static async Task<IReadOnlyList<string>> ReadPagesAsync(HttpResponseMessage response)
    {
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        using var pdf = PdfDocument.Open(await response.Content.ReadAsByteArrayAsync(Ct));
        pdf.GetPages().SelectMany(page => page.Letters).ShouldAllBe(letter => letter.FontName!.Contains("Noto Sans"));
        return pdf.GetPages()
            .Select(page => string.Join(' ', ContentOrderTextExtractor.GetText(page).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)))
            .ToList();
    }
}
