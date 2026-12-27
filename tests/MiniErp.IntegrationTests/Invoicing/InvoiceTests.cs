using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using MiniErp.IntegrationTests.Inventory;
using MiniErp.IntegrationTests.Sales;
using MiniErp.Platform.Time;
using Npgsql;
using Shouldly;
using static MiniErp.IntegrationTests.Sales.SalesOrderTestData;

namespace MiniErp.IntegrationTests.Invoicing;

/// <summary>
/// <c>POST /api/sales/orders/{id}/invoices</c>: what was shipped is charged to the customer. The invoice, its
/// number and the invoiced quantities of the order change in one transaction (specification §5, ADR-0013).
/// Every test uses a fresh tenant.
/// </summary>
public class InvoiceTests(ApiFactory api)
{
    private const string CompanyUrl = "/api/platform/company";

    private static readonly object Seller = new { name = "Prodavac d.o.o.", taxId = "101134702", registrationNo = "17162543", address = "Ulica 2, Novi Sad" };

    private readonly StockTestData _stock = new(api);

    private readonly SalesOrderTestData _orders = new(api);

    private sealed record Invoice(
        Guid Id, string No, Guid SalesOrderId, string SalesOrderNo, DateOnly PostingDate,
        string SellerName, string SellerTaxId, string SellerRegistrationNo, string SellerAddress,
        Guid CustomerId, string CustomerName, string CustomerTaxId, string CustomerAddress,
        decimal NetAmount, decimal VatAmount, decimal GrossAmount, DateTimeOffset PostedAt, string PostedBy,
        InvoiceLine[] Lines, InvoiceVat[] VatAmounts);

    private sealed record InvoiceLine(
        int LineNo, Guid SalesOrderLineId, Guid ItemId, string Sku, string ItemName, decimal Quantity, decimal UnitPrice,
        string VatRate, decimal VatPercent, decimal NetAmount, InvoicedShipment[] Shipments);

    private sealed record InvoicedShipment(Guid ShipmentId, string ShipmentNo, DateTimeOffset ShippedAt, decimal Quantity);

    private sealed record InvoiceVat(string VatRate, decimal VatPercent, decimal NetAmount, decimal VatAmount);

    private sealed record OrderLine(Guid Id, decimal QuantityShipped, decimal QuantityInvoiced);

    private sealed record OrderWithInvoiced(string Status, OrderLine[] Lines);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static DateOnly Today => BusinessCalendar.Today(TimeProvider.System);

    private NpgsqlDataSource DataSource => api.Services.GetRequiredService<NpgsqlDataSource>();

    [Fact]
    public async Task Invoicing_everything_posts_an_invoice_and_finishes_the_order()
    {
        var company = await CreateSellerAsync();
        var bolt = await CreateItemAsync(company, "BOLT", 10.03m, "Standard");
        var bread = await CreateItemAsync(company, "BREAD", 50m, "Reduced");
        var order = await ShippedOrderAsync(company, (bolt, 3m), (bread, 2m));
        using var finance = api.CreateClientFor(company.Tenant, "Finance");

        var response = await InvoiceAsync(finance, order, null, (order.Lines[0].Id, 3m), (order.Lines[1].Id, 2m));

        response.StatusCode.ShouldBe(HttpStatusCode.Created);
        var invoice = await ReadAsync(response);
        invoice.No.ShouldBe($"INV-{Today.Year % 100:D2}-00001");
        invoice.PostingDate.ShouldBe(Today);
        (invoice.SalesOrderId, invoice.SalesOrderNo).ShouldBe((order.Id, "SO-00001"));
        (invoice.SellerName, invoice.SellerTaxId, invoice.SellerRegistrationNo, invoice.SellerAddress)
            .ShouldBe(("Prodavac d.o.o.", "101134702", "17162543", "Ulica 2, Novi Sad"));
        (invoice.CustomerId, invoice.CustomerName, invoice.CustomerTaxId, invoice.CustomerAddress)
            .ShouldBe((company.CustomerId, "Alfa d.o.o.", "100002887", "Bulevar 1, Beograd"));
        invoice.PostedBy.ShouldNotBeEmpty();
        invoice.Lines.Select(line => line with { Shipments = [] }).ShouldBe(
            [
                new InvoiceLine(1, order.Lines[0].Id, bolt, "BOLT", "Item BOLT", 3m, 10.03m, "Standard", 20m, 30.09m, []),
                new InvoiceLine(2, order.Lines[1].Id, bread, "BREAD", "Item BREAD", 2m, 50m, "Reduced", 10m, 100m, []),
            ],
            new IgnoringShipments());
        invoice.Lines.ShouldAllBe(line => line.Shipments.Single().ShipmentNo == "SHIP-00001" && line.Shipments.Single().Quantity == line.Quantity);
        invoice.VatAmounts.ShouldBe([new InvoiceVat("Standard", 20m, 30.09m, 6.02m), new InvoiceVat("Reduced", 10m, 100m, 10m)]);
        (invoice.NetAmount, invoice.VatAmount, invoice.GrossAmount).ShouldBe((130.09m, 16.02m, 146.11m));

        // Reading it back at the address the answer gives returns the same document.
        var read = (await finance.GetFromJsonAsync<Invoice>(response.Headers.Location, Ct))!;
        read.PostedAt.ShouldBe(invoice.PostedAt, TimeSpan.FromMilliseconds(1));
        (read with { PostedAt = invoice.PostedAt, Lines = invoice.Lines, VatAmounts = invoice.VatAmounts }).ShouldBe(invoice);
        read.Lines.ShouldBe(invoice.Lines, new IgnoringShipments());
        read.Lines.SelectMany(line => line.Shipments).ShouldBe(invoice.Lines.SelectMany(line => line.Shipments));
        read.VatAmounts.ShouldBe(invoice.VatAmounts);

        var after = await ReadInvoicedAsync(company, order.Id);
        after.Status.ShouldBe("Invoiced");
        after.Lines.Select(line => line.QuantityInvoiced).ShouldBe([3m, 2m]);
    }

    [Fact]
    public async Task An_invoice_records_which_shipments_it_charges_the_oldest_first()
    {
        var company = await CreateSellerAsync();
        var bolt = await CreateItemAsync(company, "BOLT", 1m, "Standard");
        var order = await _orders.CreateReleasedOrderAsync(company, (bolt, 5m));
        using var admin = api.CreateClientFor(company.Tenant, "Admin");
        order = await ShipLineAsync(company, order, 2m);
        order = await ShipLineAsync(company, order, 3m);

        var first = await ReadAsync(await InvoiceAsync(admin, order, null, (order.Lines[0].Id, 4m)));
        (await ReadInvoicedAsync(company, order.Id)).Status.ShouldBe("Shipped");
        order = await _orders.ReadOrderAsync(company, order.Id);
        var second = await ReadAsync(await InvoiceAsync(admin, order, null, (order.Lines[0].Id, 1m)));

        first.Lines.Single().Shipments.Select(s => (s.ShipmentNo, s.Quantity)).ShouldBe([("SHIP-00001", 2m), ("SHIP-00002", 2m)]);
        second.Lines.Single().Shipments.Select(s => (s.ShipmentNo, s.Quantity)).ShouldBe([("SHIP-00002", 1m)]);
        var shipment = await admin.GetFromJsonAsync<JsonElement>($"/api/sales/shipments/{second.Lines[0].Shipments[0].ShipmentId}", Ct);
        shipment.GetProperty("no").GetString().ShouldBe("SHIP-00002");
        (await ReadInvoicedAsync(company, order.Id)).Status.ShouldBe("Invoiced");
    }

    [Fact]
    public async Task Two_lines_of_one_shipment_can_be_on_separate_invoices()
    {
        var company = await CreateSellerAsync();
        var bolt = await CreateItemAsync(company, "BOLT", 1m, "Standard");
        var nut = await CreateItemAsync(company, "NUT", 1m, "Standard");
        var order = await ShippedOrderAsync(company, (bolt, 2m), (nut, 2m));
        using var finance = api.CreateClientFor(company.Tenant, "Finance");

        foreach (var line in order.Lines)
        {
            var invoice = await ReadAsync(await InvoiceAsync(finance, order, null, (line.Id, 2m)));
            invoice.Lines.Single().Shipments.Select(s => (s.ShipmentNo, s.Quantity)).ShouldBe([("SHIP-00001", 2m)]);
            order = await _orders.ReadOrderAsync(company, order.Id);
        }

        order.Status.ShouldBe("Invoiced");
    }

    [Fact]
    public async Task A_shipment_dated_before_an_already_invoiced_one_is_charged_once()
    {
        var company = await CreateSellerAsync();
        var bolt = await CreateItemAsync(company, "BOLT", 1m, "Standard");
        var order = await _orders.CreateReleasedOrderAsync(company, (bolt, 4m));
        using var admin = api.CreateClientFor(company.Tenant, "Admin");
        order = await ShipLineAsync(company, order, 2m);
        var first = await ReadAsync(await InvoiceAsync(admin, order, null, (order.Lines[0].Id, 2m)));
        order = await ShipLineAsync(company, await _orders.ReadOrderAsync(company, order.Id), 2m);

        // As if the server's clock had been set back before the second shipment.
        await MoveShipmentAsync(company, "SHIP-00002", first.Lines.Single().Shipments.Single().ShippedAt.AddHours(-1));

        var second = await ReadAsync(await InvoiceAsync(admin, order, null, (order.Lines[0].Id, 2m)));

        first.Lines.Single().Shipments.Select(s => (s.ShipmentNo, s.Quantity)).ShouldBe([("SHIP-00001", 2m)]);
        second.Lines.Single().Shipments.Select(s => (s.ShipmentNo, s.Quantity)).ShouldBe([("SHIP-00002", 2m)]);
    }

    [Fact]
    public async Task BR07_an_invoiced_order_is_final()
    {
        var company = await CreateSellerAsync();
        var bolt = await CreateItemAsync(company, "BOLT", 1m, "Standard");
        var order = await ShippedOrderAsync(company, (bolt, 2m));
        using var admin = api.CreateClientFor(company.Tenant, "Admin");
        (await InvoiceAsync(admin, order, null, (order.Lines[0].Id, 2m))).StatusCode.ShouldBe(HttpStatusCode.Created);
        order = await _orders.ReadOrderAsync(company, order.Id);
        order.Status.ShouldBe("Invoiced");
        var line = $"{OrdersUrl}/{order.Id}/lines/{order.Lines[0].Id}";

        await ShouldBeConflictAsync(await ActAsync(admin, order, "release"), "sales.order_not_draft");
        await ShouldBeConflictAsync(await ActAsync(admin, order, "reopen"), "sales.order_not_released");
        await ShouldBeConflictAsync(await ActAsync(admin, order, "cancel"), "sales.order_cannot_be_cancelled");
        await ShouldBeConflictAsync(await ActAsync(admin, order, "close-remainder"), "sales.order_not_partially_shipped");
        await ShouldBeConflictAsync(await ShipAsync(admin, order, (order.Lines[0].Id, 1m)), "sales.order_cannot_be_shipped");
        await ShouldBeConflictAsync(await SendAsync(admin, HttpMethod.Put, line, order.ETag, new { quantity = 1m, unitPrice = 1m }), "sales.order_not_draft");
        await ShouldBeConflictAsync(await SendAsync(admin, HttpMethod.Delete, line, order.ETag, null), "sales.order_not_draft");
        await ShouldExceedAsync(await InvoiceAsync(admin, order, null, (order.Lines[0].Id, 1m)), (order.Lines[0].Id, 0m, 1m));

        await _orders.ShouldBeUnchangedAsync(company, order);
    }

    [Fact]
    public async Task BR10_every_invoice_calculates_its_vat_from_its_own_lines()
    {
        var company = await CreateSellerAsync();
        var bolt = await CreateItemAsync(company, "BOLT", 10.03m, "Standard");
        var order = await ShippedOrderAsync(company, (bolt, 3m));
        using var finance = api.CreateClientFor(company.Tenant, "Finance");

        for (var i = 1; i <= 3; i++)
        {
            // 20% of 10.03 = 2.006 -> 2.01, also on the last one: together 6.03, while the order has 6.02.
            var invoice = await ReadAsync(await InvoiceAsync(finance, order, null, (order.Lines[0].Id, 1m)));
            (invoice.NetAmount, invoice.VatAmount, invoice.GrossAmount).ShouldBe((10.03m, 2.01m, 12.04m));
            order = await _orders.ReadOrderAsync(company, order.Id);
        }

        order.Status.ShouldBe("Invoiced");
    }

    [Fact]
    public async Task BR10_a_line_invoiced_in_parts_rounds_the_net_amount_of_every_part()
    {
        var company = await CreateSellerAsync();
        var rope = await CreateItemAsync(company, "ROPE", 10.01m, "Exempt");
        var order = await ShippedOrderAsync(company, (rope, 1m));
        using var finance = api.CreateClientFor(company.Tenant, "Finance");

        for (var i = 1; i <= 2; i++)
        {
            // 0.5 * 10.01 = 5.005 -> 5.01, also on the last one: together 10.02, while the order has 10.01.
            var invoice = await ReadAsync(await InvoiceAsync(finance, order, null, (order.Lines[0].Id, 0.5m)));
            (invoice.Lines.Single().NetAmount, invoice.NetAmount).ShouldBe((5.01m, 5.01m));
            order = await _orders.ReadOrderAsync(company, order.Id);
        }

        order.Status.ShouldBe("Invoiced");
    }

    [Fact]
    public async Task BR19_an_invoice_cannot_be_dated_before_a_shipment_it_charges()
    {
        var company = await CreateSellerAsync();
        var bolt = await CreateItemAsync(company, "BOLT", 1m, "Standard");
        var order = await _orders.CreateReleasedOrderAsync(company, (bolt, 4m));
        order = await ShipLineAsync(company, order, 2m);
        order = await ShipLineAsync(company, order, 2m);
        await MoveShipmentAsync(company, "SHIP-00001", new DateTimeOffset(2025, 12, 30, 12, 0, 0, TimeSpan.Zero));
        await MoveShipmentAsync(company, "SHIP-00002", new DateTimeOffset(2025, 12, 31, 23, 30, 0, TimeSpan.Zero)); // already 1 January in Belgrade
        using var finance = api.CreateClientFor(company.Tenant, "Finance");
        var line = order.Lines[0].Id;

        await ShouldBeTooEarlyAsync(await InvoiceAsync(finance, order, new DateOnly(2006, 12, 27), (line, 1m)), "2025-12-30");
        await ShouldBeTooEarlyAsync(await InvoiceAsync(finance, order, new DateOnly(2025, 12, 29), (line, 2m)), "2025-12-30");
        await ShouldBeTooEarlyAsync(await InvoiceAsync(finance, order, new DateOnly(2025, 12, 31), (line, 3m)), "2026-01-01");
        await _orders.ShouldBeUnchangedAsync(company, order);

        // Only the shipments this invoice charges count, so the older one can still be invoiced in its own year.
        (await ReadAsync(await InvoiceAsync(finance, order, new DateOnly(2025, 12, 30), (line, 2m)))).No.ShouldBe("INV-25-00001");
        order = await _orders.ReadOrderAsync(company, order.Id);
        await ShouldBeTooEarlyAsync(await InvoiceAsync(finance, order, new DateOnly(2025, 12, 31), (line, 2m)), "2026-01-01");
        (await ReadAsync(await InvoiceAsync(finance, order, new DateOnly(2026, 1, 1), (line, 2m)))).No.ShouldBe("INV-26-00001");
    }

    [Fact]
    public async Task BR10_vat_of_an_invoice_is_calculated_per_rate_from_the_sum_of_its_lines()
    {
        var company = await CreateSellerAsync();
        var items = new List<(Guid, decimal)>();
        foreach (var (sku, price, rate) in new[] { ("S-1", 0.13m, "Standard"), ("R-1", 0.02m, "Reduced"), ("S-2", 0.13m, "Standard"), ("R-2", 0.02m, "Reduced"), ("E-1", 5m, "Exempt") })
        {
            items.Add((await CreateItemAsync(company, sku, price, rate), 1m));
        }

        var order = await ShippedOrderAsync(company, [.. items]);
        using var finance = api.CreateClientFor(company.Tenant, "Finance");

        var invoice = await ReadAsync(await InvoiceAsync(finance, order, null, order.Lines.Select(line => (line.Id, 1m)).ToArray()));

        // 20% of 0.26 = 0.052 -> 0.05; 10% of 0.04 = 0.004 -> 0.00. Line by line, or both together, it would be 0.06.
        invoice.VatAmounts.ShouldBe(
            [new InvoiceVat("Standard", 20m, 0.26m, 0.05m), new InvoiceVat("Reduced", 10m, 0.04m, 0m), new InvoiceVat("Exempt", 0m, 5m, 0m)]);
        (invoice.NetAmount, invoice.VatAmount, invoice.GrossAmount).ShouldBe((5.30m, 0.05m, 5.35m));
    }

    [Fact]
    public async Task BR05_more_than_was_shipped_and_not_invoiced_answers_409_and_posts_nothing()
    {
        var company = await CreateSellerAsync();
        var bolt = await CreateItemAsync(company, "BOLT", 1m, "Standard");
        var nut = await CreateItemAsync(company, "NUT", 1m, "Standard");
        var order = await _orders.CreateReleasedOrderAsync(company, (bolt, 5m), (nut, 5m));
        using var finance = api.CreateClientFor(company.Tenant, "Finance");

        // Released, nothing shipped yet.
        await ShouldExceedAsync(await InvoiceAsync(finance, order, null, (order.Lines[0].Id, 1m)), (order.Lines[0].Id, 0m, 1m));

        order = await ShipLineAsync(company, order, 3m);
        (await InvoiceAsync(finance, order, null, (order.Lines[0].Id, 1m))).StatusCode.ShouldBe(HttpStatusCode.Created);
        order = await _orders.ReadOrderAsync(company, order.Id);
        order.Status.ShouldBe("PartiallyShipped");
        await ShouldExceedAsync(
            await InvoiceAsync(finance, order, null, (order.Lines[0].Id, 2.001m), (order.Lines[1].Id, 1m)),
            (order.Lines[0].Id, 2m, 2.001m), (order.Lines[1].Id, 0m, 1m));

        await _orders.ShouldBeUnchangedAsync(company, order);
        (await NumbersAsync(company.Tenant)).ShouldBe([Number(1)]);
    }

    [Theory]
    [InlineData("quantity_invoiced = quantity_shipped + 0.001")]
    [InlineData("quantity_invoiced = -0.001")]
    public async Task BR05_the_database_refuses_to_invoice_more_than_was_shipped_or_less_than_nothing(string change)
    {
        var company = await CreateSellerAsync();
        var bolt = await CreateItemAsync(company, "BOLT", 1m, "Standard");
        await _orders.CreatePartiallyShippedOrderAsync(company, (bolt, 4m));

        await using var command = DataSource.CreateCommand($"UPDATE sales.sales_order_lines SET {change} WHERE tenant_id = @tenant");
        command.Parameters.AddWithValue("tenant", company.Tenant);

        (await Should.ThrowAsync<PostgresException>(() => command.ExecuteNonQueryAsync(Ct))).SqlState.ShouldBe(PostgresErrorCodes.CheckViolation);
    }

    [Fact]
    public async Task BR05_parallel_invoices_of_one_order_charge_it_once()
    {
        var company = await CreateSellerAsync();
        var bolt = await CreateItemAsync(company, "BOLT", 1m, "Standard");
        var order = await ShippedOrderAsync(company, (bolt, 5m));
        using var finance = api.CreateClientFor(company.Tenant, "Finance");

        var responses = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => InvoiceAsync(finance, order, null, (order.Lines[0].Id, 5m))));

        responses.Count(r => r.StatusCode == HttpStatusCode.Created).ShouldBe(1);
        responses.Count(r => r.StatusCode == HttpStatusCode.PreconditionFailed).ShouldBe(9);
        (await NumbersAsync(company.Tenant)).ShouldBe([Number(1)]);
    }

    [Fact]
    public async Task BR09_parallel_postings_of_which_some_are_rolled_back_leave_no_gap()
    {
        var company = await CreateSellerAsync();
        var bolt = await CreateItemAsync(company, "BOLT", 1m, "Standard");
        var orders = new List<ReadOrder>();
        for (var i = 0; i < 16; i++)
        {
            orders.Add(await ShippedOrderAsync(company, (bolt, 1m)));
        }

        using var finance = api.CreateClientFor(company.Tenant, "Finance");

        // Every two orders share an idempotency key. It is written last, so the second of each pair already has
        // its number when it finds the key taken, and is rolled back.
        var responses = await Task.WhenAll(orders.Select((order, i) =>
            InvoiceAsync(finance, order, null, $"key-{i / 2}", (order.Lines[0].Id, 1m))));

        responses.Count(r => r.StatusCode == HttpStatusCode.Created).ShouldBe(8);
        responses.Count(r => r.StatusCode == HttpStatusCode.UnprocessableEntity).ShouldBe(8);
        (await NumbersAsync(company.Tenant)).ShouldBe(Enumerable.Range(1, 8).Select(Number));

        // The orders whose posting was rolled back are untouched and get the next numbers.
        var refused = orders.Where((_, i) => responses[i].StatusCode != HttpStatusCode.Created).ToList();
        foreach (var response in await Task.WhenAll(refused.Select(order => InvoiceAsync(finance, order, null, (order.Lines[0].Id, 1m)))))
        {
            response.StatusCode.ShouldBe(HttpStatusCode.Created);
        }

        (await NumbersAsync(company.Tenant)).ShouldBe(Enumerable.Range(1, 16).Select(Number));
    }

    [Fact]
    public async Task BR09_the_posting_date_can_be_earlier_and_its_year_gives_the_number()
    {
        var company = await CreateSellerAsync();
        var bolt = await CreateItemAsync(company, "BOLT", 1m, "Standard");
        var order = await ShippedOrderAsync(company, (bolt, 3m));
        using var finance = api.CreateClientFor(company.Tenant, "Finance");
        var lastYear = new DateOnly(Today.Year - 1, 12, 31);
        await MoveShipmentAsync(company, "SHIP-00001", new DateTimeOffset(lastYear, new TimeOnly(12, 0), TimeSpan.Zero));

        (await ReadAsync(await InvoiceAsync(finance, order, Today, (order.Lines[0].Id, 1m)))).No.ShouldBe(Number(1));
        order = await _orders.ReadOrderAsync(company, order.Id);
        var earlier = await ReadAsync(await InvoiceAsync(finance, order, lastYear, (order.Lines[0].Id, 1m)));

        earlier.PostingDate.ShouldBe(lastYear);
        earlier.No.ShouldBe($"INV-{lastYear.Year % 100:D2}-00001");
    }

    [Theory]
    [InlineData("2090-12-31T22:59:59Z", "2090-12-31", "INV-90-00001")]
    [InlineData("2090-12-31T23:00:00Z", "2091-01-01", "INV-91-00001")]
    public async Task Without_a_posting_date_the_invoice_gets_the_day_in_Belgrade(string utcNow, string date, string no)
    {
        var company = await CreateSellerAsync();
        var bolt = await CreateItemAsync(company, "BOLT", 1m, "Standard");
        var order = await ShippedOrderAsync(company, (bolt, 2m));
        await using var atThatTime = api.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.AddSingleton<TimeProvider>(new FixedTimeProvider(DateTimeOffset.Parse(utcNow, CultureInfo.InvariantCulture)))));
        using var finance = atThatTime.CreateClient();
        finance.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", TestTokens.For(company.Tenant, "Finance"));

        var invoice = await ReadAsync(await InvoiceAsync(finance, order, null, (order.Lines[0].Id, 1m)));

        (invoice.PostingDate, invoice.No).ShouldBe((DateOnly.Parse(date, CultureInfo.InvariantCulture), no));
    }

    [Fact]
    public async Task Without_company_information_the_answer_is_409_and_no_number_is_taken()
    {
        var company = await _orders.CreateCompanyAsync();
        var bolt = await CreateItemAsync(company, "BOLT", 1m, "Standard");
        var order = await ShippedOrderAsync(company, (bolt, 1m));
        using var finance = api.CreateClientFor(company.Tenant, "Finance");

        await ShouldBeConflictAsync(await InvoiceAsync(finance, order, null, (order.Lines[0].Id, 1m)), "invoicing.company_information_missing");
        await _orders.ShouldBeUnchangedAsync(company, order);

        await EnterSellerAsync(company);
        (await ReadAsync(await InvoiceAsync(finance, order, null, (order.Lines[0].Id, 1m)))).No.ShouldBe(Number(1));
    }

    [Fact]
    public async Task BR11_what_was_shipped_to_a_blocked_customer_can_be_invoiced()
    {
        var company = await CreateSellerAsync();
        var bolt = await CreateItemAsync(company, "BOLT", 1m, "Standard");
        var order = await ShippedOrderAsync(company, (bolt, 1m));
        using var admin = api.CreateClientFor(company.Tenant, "Admin");
        (await admin.PostAsync($"/api/sales/customers/{company.CustomerId}/block", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        (await InvoiceAsync(admin, order, null, (order.Lines[0].Id, 1m))).StatusCode.ShouldBe(HttpStatusCode.Created);
    }

    [Fact]
    public async Task BR08_an_invoice_keeps_its_copies_when_the_seller_the_customer_and_the_item_change()
    {
        var company = await CreateSellerAsync();
        var bolt = await CreateItemAsync(company, "BOLT", 1m, "Standard");
        var order = await ShippedOrderAsync(company, (bolt, 2m));
        using var admin = api.CreateClientFor(company.Tenant, "Admin");
        var first = await InvoiceAsync(admin, order, null, (order.Lines[0].Id, 1m));

        await ChangeAsync(admin, CompanyUrl, new { name = "Novo ime d.o.o.", taxId = "101134702", registrationNo = "17162543", address = "Nova 3, Subotica" });
        await ChangeAsync(admin, $"/api/sales/customers/{company.CustomerId}", new { name = "Drugi kupac d.o.o.", taxId = "100002887", registrationNo = "07023014", address = "Druga 4, Nis" });
        await ChangeAsync(admin, $"/api/catalog/items/{bolt}", new { sku = "BOLT", name = "Renamed", unitPrice = 99m, vatRate = "Reduced" });
        order = await _orders.ReadOrderAsync(company, order.Id);
        var second = await ReadAsync(await InvoiceAsync(admin, order, null, (order.Lines[0].Id, 1m)));

        var firstNow = (await admin.GetFromJsonAsync<Invoice>(first.Headers.Location, Ct))!;
        (firstNow.SellerName, firstNow.SellerAddress).ShouldBe(("Prodavac d.o.o.", "Ulica 2, Novi Sad"));
        (second.SellerName, second.SellerAddress).ShouldBe(("Novo ime d.o.o.", "Nova 3, Subotica"));

        // The customer, the item and the price were agreed on the order, so also the later invoice has them.
        foreach (var invoice in new[] { firstNow, second })
        {
            (invoice.CustomerName, invoice.CustomerAddress).ShouldBe(("Alfa d.o.o.", "Bulevar 1, Beograd"));
            var line = invoice.Lines.Single();
            (line.ItemName, line.UnitPrice, line.VatRate, line.VatPercent).ShouldBe(("Item BOLT", 1m, "Standard", 20m));
        }
    }

    [Theory]
    [InlineData(3, "Invoiced")]
    [InlineData(2, "Shipped")]
    public async Task Closing_the_remainder_finishes_the_order_only_when_everything_shipped_is_invoiced(int invoiced, string status)
    {
        var company = await CreateSellerAsync();
        var bolt = await CreateItemAsync(company, "BOLT", 1m, "Standard");
        var order = await _orders.CreateReleasedOrderAsync(company, (bolt, 5m));
        using var admin = api.CreateClientFor(company.Tenant, "Admin");
        order = await ShipLineAsync(company, order, 3m);
        (await InvoiceAsync(admin, order, null, (order.Lines[0].Id, invoiced))).StatusCode.ShouldBe(HttpStatusCode.Created);
        order = await _orders.ReadOrderAsync(company, order.Id);
        order.Status.ShouldBe("PartiallyShipped");

        (await ActAsync(admin, order, "close-remainder")).StatusCode.ShouldBe(HttpStatusCode.OK);

        order = await _orders.ReadOrderAsync(company, order.Id);
        order.Status.ShouldBe(status);
        if (status == "Shipped")
        {
            (await InvoiceAsync(admin, order, null, (order.Lines[0].Id, 1m))).StatusCode.ShouldBe(HttpStatusCode.Created);
            (await _orders.ReadOrderAsync(company, order.Id)).Status.ShouldBe("Invoiced");
        }
    }

    [Fact]
    public async Task The_last_shipment_after_an_invoice_leaves_the_order_to_be_invoiced()
    {
        var company = await CreateSellerAsync();
        var bolt = await CreateItemAsync(company, "BOLT", 1m, "Standard");
        var order = await _orders.CreateReleasedOrderAsync(company, (bolt, 5m));
        using var admin = api.CreateClientFor(company.Tenant, "Admin");
        order = await ShipLineAsync(company, order, 3m);
        (await InvoiceAsync(admin, order, null, (order.Lines[0].Id, 3m))).StatusCode.ShouldBe(HttpStatusCode.Created);
        order = await _orders.ReadOrderAsync(company, order.Id);

        order = await ShipLineAsync(company, order, 2m);

        order.Status.ShouldBe("Shipped");
        (await InvoiceAsync(admin, order, null, (order.Lines[0].Id, 2m))).StatusCode.ShouldBe(HttpStatusCode.Created);
        (await _orders.ReadOrderAsync(company, order.Id)).Status.ShouldBe("Invoiced");
    }

    [Theory]
    [InlineData("lines", """{ }""")]
    [InlineData("lines", """{ "lines": [] }""")]
    [InlineData("lines[0].salesOrderLineId", """{ "lines": [ { "quantity": 1 } ] }""")]
    [InlineData("lines[0].salesOrderLineId", """{ "lines": [ null ] }""")]
    [InlineData("lines[0].salesOrderLineId", """{ "lines": [ { "salesOrderLineId": "0197f0a0-0000-7000-8000-000000000001", "quantity": 1 } ] }""")]
    [InlineData("lines[1].salesOrderLineId", """{ "lines": [ { "salesOrderLineId": "LINE", "quantity": 1 }, { "salesOrderLineId": "LINE", "quantity": 1 } ] }""")]
    [InlineData("lines[0].quantity", """{ "lines": [ { "salesOrderLineId": "LINE" } ] }""")]
    [InlineData("lines[0].quantity", """{ "lines": [ { "salesOrderLineId": "LINE", "quantity": 0 } ] }""")]
    [InlineData("lines[0].quantity", """{ "lines": [ { "salesOrderLineId": "LINE", "quantity": -1 } ] }""")]
    [InlineData("lines[0].quantity", """{ "lines": [ { "salesOrderLineId": "LINE", "quantity": 0.0001 } ] }""")]
    [InlineData("postingDate", """{ "postingDate": "TOMORROW", "lines": [ { "salesOrderLineId": "LINE", "quantity": 1 } ] }""")]
    public async Task An_invalid_invoice_answers_400_naming_the_field(string field, string body)
    {
        var company = await CreateSellerAsync();
        var bolt = await CreateItemAsync(company, "BOLT", 1m, "Standard");
        var order = await ShippedOrderAsync(company, (bolt, 5m));
        using var finance = api.CreateClientFor(company.Tenant, "Finance");
        var json = body.Replace("LINE", order.Lines[0].Id.ToString()).Replace("TOMORROW", Today.AddDays(1).ToString("yyyy-MM-dd"));

        var response = await SendAsync(finance, HttpMethod.Post, Url(order.Id), order.ETag, JsonDocument.Parse(json).RootElement);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        problem.GetProperty("errors").TryGetProperty(field, out _).ShouldBeTrue(problem.ToString());
    }

    [Fact]
    public async Task A_stale_etag_answers_412_and_a_missing_one_428()
    {
        var company = await CreateSellerAsync();
        var bolt = await CreateItemAsync(company, "BOLT", 1m, "Standard");
        var released = await _orders.CreateReleasedOrderAsync(company, (bolt, 5m));
        var order = await ShipLineAsync(company, released, 5m);
        using var finance = api.CreateClientFor(company.Tenant, "Finance");
        var body = ShipmentBody((order.Lines[0].Id, 1m));

        (await SendAsync(finance, HttpMethod.Post, Url(order.Id), released.ETag, body)).StatusCode.ShouldBe(HttpStatusCode.PreconditionFailed);
        (await SendAsync(finance, HttpMethod.Post, Url(order.Id), null, body)).StatusCode.ShouldBe((HttpStatusCode)428);

        await _orders.ShouldBeUnchangedAsync(company, order);
    }

    [Theory]
    [InlineData("Sales")]
    [InlineData("Warehouse")]
    public async Task Roles_without_invoices_write_can_read_an_invoice_but_not_post_one(string role)
    {
        var company = await CreateSellerAsync();
        var bolt = await CreateItemAsync(company, "BOLT", 1m, "Standard");
        var order = await ShippedOrderAsync(company, (bolt, 2m));
        using var finance = api.CreateClientFor(company.Tenant, "Finance");
        var posted = await InvoiceAsync(finance, order, null, (order.Lines[0].Id, 1m));
        order = await _orders.ReadOrderAsync(company, order.Id);
        using var client = api.CreateClientFor(company.Tenant, role);

        (await client.GetAsync(posted.Headers.Location, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await InvoiceAsync(client, order, null, (order.Lines[0].Id, 1m))).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task BR13_another_tenants_order_line_and_invoice_are_not_found()
    {
        var owner = await CreateSellerAsync();
        var bolt = await CreateItemAsync(owner, "BOLT", 1m, "Standard");
        var order = await ShippedOrderAsync(owner, (bolt, 2m));
        using var ownerClient = api.CreateClientFor(owner.Tenant, "Admin");
        var posted = await InvoiceAsync(ownerClient, order, null, (order.Lines[0].Id, 1m));
        posted.StatusCode.ShouldBe(HttpStatusCode.Created);
        order = await _orders.ReadOrderAsync(owner, order.Id);

        var intruder = await CreateSellerAsync();
        var own = await ShippedOrderAsync(intruder, (await CreateItemAsync(intruder, "BOLT", 1m, "Standard"), 2m));
        using var intruderClient = api.CreateClientFor(intruder.Tenant, "Admin");

        (await InvoiceAsync(intruderClient, order, null, (order.Lines[0].Id, 1m))).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await intruderClient.GetAsync(posted.Headers.Location, Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);

        // The owner's line in the intruder's own order: the same answer as an unknown line.
        (await InvoiceAsync(intruderClient, own, null, (order.Lines[0].Id, 1m))).StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        await _orders.ShouldBeUnchangedAsync(owner, order);
        (await ReadAsync(await InvoiceAsync(intruderClient, own, null, (own.Lines[0].Id, 1m)))).No.ShouldBe(Number(1));
    }

    private static async Task ChangeAsync(HttpClient client, string url, object body)
    {
        var current = await client.GetAsync(url, Ct);
        (await SendAsync(client, HttpMethod.Put, url, current.Headers.ETag!.Tag, body)).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    private static string Url(Guid orderId) => $"{OrdersUrl}/{orderId}/invoices";

    private static string Number(int no) => $"INV-{Today.Year % 100:D2}-{no:D5}";

    private static Task<HttpResponseMessage> InvoiceAsync(HttpClient client, ReadOrder order, DateOnly? postingDate, params (Guid LineId, decimal Quantity)[] lines) =>
        InvoiceAsync(client, order, postingDate, key: null, lines);

    private static Task<HttpResponseMessage> InvoiceAsync(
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

    private static async Task<Invoice> ReadAsync(HttpResponseMessage response)
    {
        response.StatusCode.ShouldBe(HttpStatusCode.Created);
        return (await response.Content.ReadFromJsonAsync<Invoice>(Ct))!;
    }

    private static async Task ShouldExceedAsync(HttpResponseMessage response, params (Guid LineId, decimal ToInvoice, decimal Requested)[] lines)
    {
        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        problem.GetProperty("code").GetString().ShouldBe("invoicing.quantity_exceeds_shipped");
        problem.GetProperty("lines").EnumerateArray()
            .Select(line => (line.GetProperty("salesOrderLineId").GetGuid(), line.GetProperty("toInvoice").GetDecimal(), line.GetProperty("requested").GetDecimal()))
            .ShouldBe(lines);
    }

    private static async Task ShouldBeTooEarlyAsync(HttpResponseMessage response, string earliest)
    {
        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        problem.GetProperty("code").GetString().ShouldBe("invoicing.posting_date_before_shipment");
        problem.GetProperty("earliestPostingDate").GetString().ShouldBe(earliest);
    }

    /// <summary>Changes when a shipment was posted. Only the database owner can: for the application it is immutable (BR-06).</summary>
    private async Task MoveShipmentAsync(Company company, string no, DateTimeOffset postedAt)
    {
        await using var owner = NpgsqlDataSource.Create(api.OwnerConnectionString);
        await using var command = owner.CreateCommand("UPDATE sales.posted_shipments SET posted_at = @posted_at WHERE tenant_id = @tenant AND no = @no");
        command.Parameters.AddWithValue("posted_at", postedAt.ToUniversalTime());
        command.Parameters.AddWithValue("tenant", company.Tenant);
        command.Parameters.AddWithValue("no", no);
        (await command.ExecuteNonQueryAsync(Ct)).ShouldBe(1);
    }

    /// <summary>A tenant with a customer, a warehouse and its own company information, so it can issue invoices.</summary>
    private async Task<Company> CreateSellerAsync()
    {
        var company = await _orders.CreateCompanyAsync();
        await EnterSellerAsync(company);
        return company;
    }

    private async Task EnterSellerAsync(Company company)
    {
        using var admin = api.CreateClientFor(company.Tenant, "Admin");
        (await admin.PutAsJsonAsync(CompanyUrl, Seller, Ct)).IsSuccessStatusCode.ShouldBeTrue();
    }

    private async Task<Guid> CreateItemAsync(Company company, string sku, decimal unitPrice, string vatRate)
    {
        using var admin = api.CreateClientFor(company.Tenant, "Admin");
        var response = await admin.PostAsJsonAsync("/api/catalog/items", new { sku, name = $"Item {sku}", unitPrice, vatRate }, Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.Created);
        var itemId = (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetGuid();
        await _stock.ReceiveAsync(company.Tenant, company.WarehouseId, (itemId, 100m));
        return itemId;
    }

    private async Task<ReadOrder> ShippedOrderAsync(Company company, params (Guid ItemId, decimal Quantity)[] lines)
    {
        var order = await _orders.CreateReleasedOrderAsync(company, lines);
        using var admin = api.CreateClientFor(company.Tenant, "Admin");
        (await ShipAsync(admin, order, order.Lines.Select(line => (line.Id, line.Quantity)).ToArray())).StatusCode.ShouldBe(HttpStatusCode.Created);
        return await _orders.ReadOrderAsync(company, order.Id);
    }

    private async Task<ReadOrder> ShipLineAsync(Company company, ReadOrder order, decimal quantity)
    {
        using var admin = api.CreateClientFor(company.Tenant, "Admin");
        (await ShipAsync(admin, order, (order.Lines[0].Id, quantity))).StatusCode.ShouldBe(HttpStatusCode.Created);
        return await _orders.ReadOrderAsync(company, order.Id);
    }

    private async Task<OrderWithInvoiced> ReadInvoicedAsync(Company company, Guid orderId)
    {
        using var admin = api.CreateClientFor(company.Tenant, "Admin");
        return (await admin.GetFromJsonAsync<OrderWithInvoiced>($"{OrdersUrl}/{orderId}", Ct))!;
    }

    /// <summary>The numbers of the tenant's invoices, in order. Raw SQL filters by tenant itself (ADR-0003).</summary>
    private async Task<List<string>> NumbersAsync(Guid tenant)
    {
        await using var command = DataSource.CreateCommand("SELECT no FROM invoicing.posted_invoices WHERE tenant_id = @tenant ORDER BY no");
        command.Parameters.AddWithValue("tenant", tenant);
        await using var reader = await command.ExecuteReaderAsync(Ct);
        var numbers = new List<string>();
        while (await reader.ReadAsync(Ct))
        {
            numbers.Add(reader.GetString(0));
        }

        return numbers;
    }

    /// <summary>A record compares an array by reference, so the shipments are checked on their own.</summary>
    private sealed class IgnoringShipments : IEqualityComparer<InvoiceLine>
    {
        private static readonly InvoicedShipment[] None = [];

        public bool Equals(InvoiceLine? x, InvoiceLine? y) => x! with { Shipments = None } == y! with { Shipments = None };

        public int GetHashCode(InvoiceLine line) => line.LineNo;
    }
}
