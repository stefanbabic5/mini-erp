using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using MiniErp.IntegrationTests.Catalog;
using MiniErp.IntegrationTests.Inventory;
using MiniErp.IntegrationTests.Sales;
using Npgsql;
using Shouldly;
using UglyToad.PdfPig;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;
using static MiniErp.IntegrationTests.Sales.SalesOrderTestData;

namespace MiniErp.IntegrationTests.Invoicing;

/// <summary>What the invoice tests need first: a company that can issue invoices, items in stock and shipped orders.</summary>
internal sealed class InvoiceTestData(ApiFactory api)
{
    public const string CompanyUrl = "/api/platform/company";

    public static readonly object Seller = new { name = "Prodavac d.o.o.", taxId = "101134702", registrationNo = "17162543", address = "Ulica 2", postalCode = "21000", city = "Novi Sad" };

    private readonly StockTestData _stock = new(api);

    private readonly SalesOrderTestData _orders = new(api);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static string Url(Guid orderId) => $"{OrdersUrl}/{orderId}/invoices";

    public static Task<HttpResponseMessage> InvoiceAsync(HttpClient client, ReadOrder order, DateOnly? postingDate, params (Guid LineId, decimal Quantity)[] lines) =>
        InvoiceAsync(client, order, postingDate, key: null, lines);

    public static Task<HttpResponseMessage> InvoiceAsync(
        HttpClient client, ReadOrder order, DateOnly? postingDate, string? key, params (Guid LineId, decimal Quantity)[] lines)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, Url(order.Id))
        {
            Content = JsonContent.Create(new
            {
                postingDate,
                lines = lines.Select(line => new { salesOrderLineId = line.LineId, quantity = line.Quantity }).ToArray(),
            }),
        };
        request.Headers.IfMatch.Add(new EntityTagHeaderValue(order.ETag));
        if (key is not null)
        {
            request.Headers.Add("Idempotency-Key", key);
        }

        return client.SendAsync(request, Ct);
    }

    /// <summary>Changes when a shipment was posted. Only the database owner can: for the application it is immutable (BR-06).</summary>
    public async Task MoveShipmentAsync(Company company, string no, DateTimeOffset postedAt)
    {
        await using var owner = NpgsqlDataSource.Create(api.OwnerConnectionString);
        await using var command = owner.CreateCommand("UPDATE sales.posted_shipments SET posted_at = @posted_at WHERE tenant_id = @tenant AND no = @no");
        command.Parameters.AddWithValue("posted_at", postedAt.ToUniversalTime());
        command.Parameters.AddWithValue("tenant", company.Tenant);
        command.Parameters.AddWithValue("no", no);
        (await command.ExecuteNonQueryAsync(Ct)).ShouldBe(1);
    }

    /// <summary>Makes one row look as it did before a rule existed, which the API no longer allows. The owner may also change a posted invoice (BR-06).</summary>
    public async Task ExecuteAsOwnerAsync(string sql, Guid id, Company company)
    {
        await using var owner = NpgsqlDataSource.Create(api.OwnerConnectionString);
        await using var command = owner.CreateCommand(sql);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("tenant", company.Tenant);
        (await command.ExecuteNonQueryAsync(Ct)).ShouldBe(1);
    }

    public static async Task ChangeAsync(HttpClient admin, string url, object body)
    {
        var etag = (await admin.GetAsync(url, Ct)).Headers.ETag!.Tag;
        (await SendAsync(admin, HttpMethod.Put, url, etag, body)).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    /// <summary>The text of an invoice printed on one page, with single spaces.</summary>
    public static async Task<string> PrintedTextAsync(HttpClient client, HttpResponseMessage posted)
    {
        using var pdf = PdfDocument.Open(await client.GetByteArrayAsync($"{posted.Headers.Location}/pdf", Ct));
        return string.Join(' ', ContentOrderTextExtractor.GetText(pdf.GetPages().Single()).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
    }

    /// <summary>A tenant with a customer, a warehouse and its own company information, so it can issue invoices.</summary>
    public async Task<Company> CreateSellerAsync()
    {
        var company = await _orders.CreateCompanyAsync();
        await EnterSellerAsync(company);
        return company;
    }

    public async Task EnterSellerAsync(Company company, object? seller = null)
    {
        using var admin = api.CreateClientFor(company.Tenant, "Admin");
        (await admin.PutAsJsonAsync(CompanyUrl, seller ?? Seller, Ct)).IsSuccessStatusCode.ShouldBeTrue();
    }

    /// <summary>An exempt item without a given reason gets one of its own, with the code PDV-RS- and the SKU.</summary>
    public async Task<Guid> CreateItemAsync(
        Company company, string sku, decimal unitPrice, string vatRate, string? name = null, Guid? vatExemptionReasonId = null)
    {
        using var admin = api.CreateClientFor(company.Tenant, "Admin");
        if (vatRate == "Exempt")
        {
            vatExemptionReasonId ??= await VatExemptionReasonTests.CreateReasonAsync(admin, $"PDV-RS-{sku}");
        }

        var unitOfMeasureId = await UnitOfMeasureTests.PieceAsync(admin);
        var response = await admin.PostAsJsonAsync("/api/catalog/items", new { sku, name = name ?? $"Item {sku}", unitPrice, vatRate, vatExemptionReasonId, unitOfMeasureId }, Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.Created);
        var itemId = (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetGuid();
        await _stock.ReceiveAsync(company.Tenant, company.WarehouseId, (itemId, 100m));
        return itemId;
    }

    public async Task<ReadOrder> ShippedOrderAsync(Company company, params (Guid ItemId, decimal Quantity)[] lines)
    {
        var order = await _orders.CreateReleasedOrderAsync(company, lines);
        using var admin = api.CreateClientFor(company.Tenant, "Admin");
        (await ShipAsync(admin, order, order.Lines.Select(line => (line.Id, line.Quantity)).ToArray())).StatusCode.ShouldBe(HttpStatusCode.Created);
        return await _orders.ReadOrderAsync(company, order.Id);
    }

    public async Task<ReadOrder> ShipLineAsync(Company company, ReadOrder order, decimal quantity)
    {
        using var admin = api.CreateClientFor(company.Tenant, "Admin");
        (await ShipAsync(admin, order, (order.Lines[0].Id, quantity))).StatusCode.ShouldBe(HttpStatusCode.Created);
        return await _orders.ReadOrderAsync(company, order.Id);
    }
}
