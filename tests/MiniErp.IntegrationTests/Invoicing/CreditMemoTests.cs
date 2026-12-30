using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using MiniErp.IntegrationTests.Sales;
using MiniErp.Platform.Time;
using Npgsql;
using Shouldly;
using static MiniErp.IntegrationTests.Invoicing.InvoiceTestData;
using static MiniErp.IntegrationTests.Sales.SalesOrderTestData;

namespace MiniErp.IntegrationTests.Invoicing;

/// <summary>
/// <c>POST /api/invoicing/invoices/{id}/credit-memos</c>: a posted invoice is corrected with a new document (BR-06),
/// by quantity or by price (BR-31, BR-32, ADR-0025). Every test uses a fresh tenant.
/// </summary>
public class CreditMemoTests(ApiFactory api)
{
    private readonly InvoiceTestData _invoices = new(api);

    private readonly SalesOrderTestData _orders = new(api);

    private sealed record CreditMemo(
        Guid Id, string No, DateOnly PostingDate, Guid InvoiceId, string InvoiceNo, DateOnly InvoicePostingDate, Guid SalesOrderId, string SalesOrderNo, string Reason,
        string SellerName, string SellerCity, string CustomerName, string CustomerTaxId,
        decimal NetAmount, decimal VatAmount, decimal GrossAmount, string PostedBy, CreditLine[] Lines, CreditVat[] VatAmounts);

    private sealed record CreditLine(
        int LineNo, int InvoiceLineNo, Guid SalesOrderLineId, Guid ItemId, string Sku, string ItemName, string Kind, decimal Quantity,
        decimal UnitPrice, string VatRate, decimal VatPercent, decimal NetAmount, CreditedShipment[] Shipments);

    private sealed record CreditedShipment(Guid ShipmentId, string ShipmentNo, decimal Quantity);

    private sealed record CreditVat(string VatRate, decimal VatPercent, decimal NetAmount, decimal VatAmount);

    private sealed record InvoicedLine(Guid Id, decimal QuantityInvoiced);

    private sealed record InvoicedOrder(string Status, InvoicedLine[] Lines);

    /// <summary>An invoice, its order as it is now, and a client of finance.</summary>
    private sealed record Posted(Company Company, Guid InvoiceId, Guid OrderId, HttpClient Finance);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static DateOnly Today => BusinessCalendar.Today(TimeProvider.System);

    [Fact]
    public async Task BR31_crediting_a_quantity_posts_a_credit_memo_and_lets_the_order_be_invoiced_again()
    {
        var posted = await PostInvoiceAsync((10m, 100m, "Standard"), (2m, 50m, "Reduced"));

        var response = await CreditAsync(posted, Quantity(1, 3m));

        response.StatusCode.ShouldBe(HttpStatusCode.Created);
        var memo = await ReadAsync(response);
        memo.No.ShouldBe(Number(1));
        (memo.PostingDate, memo.InvoiceId, memo.InvoiceNo, memo.InvoicePostingDate).ShouldBe((Today, posted.InvoiceId, $"INV-{Today.Year % 100:D2}-00001", Today));
        (memo.SalesOrderId, memo.SalesOrderNo, memo.Reason).ShouldBe((posted.OrderId, "SO-00001", "Returned"));
        (memo.SellerName, memo.SellerCity, memo.CustomerName, memo.CustomerTaxId).ShouldBe(("Prodavac d.o.o.", "Novi Sad", "Alfa d.o.o.", "100002887"));
        memo.PostedBy.ShouldNotBeEmpty();
        var line = memo.Lines.ShouldHaveSingleItem();
        (line.LineNo, line.InvoiceLineNo, line.Sku, line.Kind, line.Quantity, line.UnitPrice, line.NetAmount).ShouldBe((1, 1, "ITEM-1", "Quantity", 3m, 100m, 300m));
        line.Shipments.Select(shipment => (shipment.ShipmentNo, shipment.Quantity)).ShouldBe([("SHIP-00001", 3m)]);
        memo.VatAmounts.ShouldBe([new CreditVat("Standard", 20m, 300m, 60m)]);
        (memo.NetAmount, memo.VatAmount, memo.GrossAmount).ShouldBe((300m, 60m, 360m));

        var order = await ReadInvoicedAsync(posted);
        order.Status.ShouldBe("Shipped");
        order.Lines.Select(l => l.QuantityInvoiced).ShouldBe([7m, 2m]);

        var read = (await posted.Finance.GetFromJsonAsync<CreditMemo>(response.Headers.Location, Ct))!;
        read.ShouldBeEquivalentTo(memo);

        await ConfirmCorrectionAsync(posted, memo);
        var orderNow = await _orders.ReadOrderAsync(posted.Company, posted.OrderId);
        (await InvoiceAsync(posted.Finance, orderNow, null, (orderNow.Lines[0].Id, 3m))).StatusCode.ShouldBe(HttpStatusCode.Created);
        (await ReadInvoicedAsync(posted)).Status.ShouldBe("Invoiced");
    }

    [Fact]
    public async Task BR31_a_price_reduction_credits_money_and_leaves_the_order_invoiced()
    {
        var posted = await PostInvoiceAsync((10m, 100m, "Standard"));

        var memo = await ReadAsync(await CreditAsync(posted, Price(1, 5m)));

        var line = memo.Lines.ShouldHaveSingleItem();
        (line.Kind, line.Quantity, line.UnitPrice, line.NetAmount).ShouldBe(("Price", 10m, 5m, 50m));
        line.Shipments.ShouldBeEmpty();
        memo.GrossAmount.ShouldBe(60m);
        var order = await ReadInvoicedAsync(posted);
        (order.Status, order.Lines[0].QuantityInvoiced).ShouldBe(("Invoiced", 10m));
    }

    /// <summary>The customer owes 95 for each after the discount, so that is what comes back, and never more than was charged.</summary>
    [Fact]
    public async Task BR31_a_quantity_credited_after_a_price_reduction_is_worth_the_reduced_price()
    {
        var posted = await PostInvoiceAsync((10m, 100m, "Standard"));
        await ReadAsync(await CreditAsync(posted, Price(1, 5m)));

        var returned = await ReadAsync(await CreditAsync(posted, Quantity(1, 3m)));
        var discount = await ReadAsync(await CreditAsync(posted, Price(1, 10m)));
        var rest = await ReadAsync(await CreditAsync(posted, Quantity(1, 7m)));

        (returned.Lines[0].UnitPrice, returned.NetAmount).ShouldBe((95m, 285m));
        (discount.Lines[0].Quantity, discount.NetAmount).ShouldBe((7m, 70m));
        (rest.Lines[0].UnitPrice, rest.NetAmount).ShouldBe((85m, 595m));
        (50m + returned.NetAmount + discount.NetAmount + rest.NetAmount).ShouldBe(1000m);
        (await ReadInvoicedAsync(posted)).Lines[0].QuantityInvoiced.ShouldBe(0m);
    }

    /// <summary>The reduction belongs to the invoice it corrected. The order still has the price that was agreed on it.</summary>
    [Fact]
    public async Task BR31_a_quantity_invoiced_again_has_the_price_of_the_order_not_the_reduced_one()
    {
        var posted = await PostInvoiceAsync((10m, 100m, "Standard"));
        await ReadAsync(await CreditAsync(posted, Price(1, 5m)));
        var memo = await ReadAsync(await CreditAsync(posted, Quantity(1, 3m)));
        await ConfirmCorrectionAsync(posted, memo);

        var order = await _orders.ReadOrderAsync(posted.Company, posted.OrderId);
        var again = await InvoiceAsync(posted.Finance, order, null, (order.Lines[0].Id, 3m));

        again.StatusCode.ShouldBe(HttpStatusCode.Created);
        (await again.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("netAmount").GetDecimal().ShouldBe(300m);
    }

    /// <summary>What is limited is the quantity and the price. Every document rounds its own amounts (BR-10).</summary>
    [Fact]
    public async Task BR10_BR31_credit_memos_for_parts_can_differ_from_the_invoice_by_a_para()
    {
        var posted = await PostInvoiceAsync((1m, 10.01m, "Standard"));

        var first = await ReadAsync(await CreditAsync(posted, Quantity(1, 0.5m)));
        var second = await ReadAsync(await CreditAsync(posted, Quantity(1, 0.5m)));

        (first.NetAmount, second.NetAmount).ShouldBe((5.01m, 5.01m));
    }

    [Fact]
    public async Task BR31_more_than_is_left_of_the_invoice_is_refused_whole()
    {
        var posted = await PostInvoiceAsync((10m, 100m, "Standard"), (2m, 50m, "Reduced"));
        await ReadAsync(await CreditAsync(posted, Quantity(1, 4m)));
        await ReadAsync(await CreditAsync(posted, Price(2, 20m)));
        var before = await _orders.ReadOrderAsync(posted.Company, posted.OrderId);

        var tooMany = await CreditAsync(posted, Quantity(1, 7m), Quantity(2, 1m));
        var tooExpensive = await CreditAsync(posted, Price(2, 30m)); // 50 - 20: nothing would be left of the price

        tooMany.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        var problem = await tooMany.Content.ReadFromJsonAsync<JsonElement>(Ct);
        problem.GetProperty("code").GetString().ShouldBe("invoicing.credit_exceeds_invoice");
        var line = problem.GetProperty("lines").EnumerateArray().ShouldHaveSingleItem();
        (line.GetProperty("invoiceLineNo").GetInt32(), line.GetProperty("quantity").GetDecimal(), line.GetProperty("unitPrice").GetDecimal()).ShouldBe((1, 6m, 100m));
        await ShouldBeConflictAsync(tooExpensive, "invoicing.credit_exceeds_invoice");
        await _orders.ShouldBeUnchangedAsync(posted.Company, before);
        (await ReadAsync(await CreditAsync(posted, Quantity(1, 6m), Quantity(2, 2m)))).No.ShouldBe(Number(3));
        await ShouldBeConflictAsync(await CreditAsync(posted, Quantity(1, 1m)), "invoicing.credit_exceeds_invoice");
        await ShouldBeConflictAsync(await CreditAsync(posted, Price(1, 1m)), "invoicing.credit_exceeds_invoice");
    }

    /// <summary>Why an order can be invoiced again at all: the invoice was wrong, not the goods.</summary>
    [Fact]
    public async Task BR31_an_invoice_with_the_wrong_payment_terms_is_credited_and_posted_again()
    {
        var posted = await PostInvoiceAsync((10m, 100m, "Standard"));
        await SetStatusAsync(posted, "Rejected");
        await ConfirmCorrectionAsync(posted, await ReadAsync(await CreditAsync(posted, Quantity(1, 10m))));
        var terms = await posted.Finance.PostAsJsonAsync("/api/sales/payment-terms", new { code = "NET30", name = "30 days", dueDays = 30 }, Ct);
        var paymentTermsId = (await terms.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetGuid();
        using var admin = api.CreateClientFor(posted.Company.Tenant, "Admin");
        await ChangeOrderTermsAsync(admin, posted.OrderId, paymentTermsId);

        var order = await _orders.ReadOrderAsync(posted.Company, posted.OrderId);
        var again = await InvoiceAsync(posted.Finance, order, null, (order.Lines[0].Id, 10m));

        again.StatusCode.ShouldBe(HttpStatusCode.Created);
        var invoice = await again.Content.ReadFromJsonAsync<JsonElement>(Ct);
        DateOnly.Parse(invoice.GetProperty("dueDate").GetString()!).ShouldBe(Today.AddDays(30));
    }

    /// <summary>An invoice charges the oldest shipment first, so a credit gives back the newest first; the next invoice charges what was given back.</summary>
    [Fact]
    public async Task BR31_a_credit_gives_the_newest_shipment_back_first_and_the_next_invoice_charges_it()
    {
        var company = await _invoices.CreateSellerAsync();
        var bolt = await _invoices.CreateItemAsync(company, "BOLT", 1m, "Standard");
        var order = await _orders.CreateReleasedOrderAsync(company, (bolt, 5m));
        order = await _invoices.ShipLineAsync(company, order, 2m);
        order = await _invoices.ShipLineAsync(company, order, 3m);
        var posted = await PostInvoiceAsync(company, order);

        var memo = await ReadAsync(await CreditAsync(posted, Quantity(1, 4m)));
        await ConfirmCorrectionAsync(posted, memo);
        order = await _orders.ReadOrderAsync(company, order.Id);
        var again = await InvoiceAsync(posted.Finance, order, null, (order.Lines[0].Id, 4m));

        memo.Lines[0].Shipments.Select(s => (s.ShipmentNo, s.Quantity)).ShouldBe([("SHIP-00002", 3m), ("SHIP-00001", 1m)]);
        again.StatusCode.ShouldBe(HttpStatusCode.Created);
        (await again.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("lines")[0].GetProperty("shipments").EnumerateArray()
            .Select(s => (s.GetProperty("shipmentNo").GetString(), s.GetProperty("quantity").GetDecimal()))
            .ShouldBe([("SHIP-00001", 1m), ("SHIP-00002", 3m)]);
    }

    [Fact]
    public async Task BR31_parallel_credits_of_one_invoice_credit_it_once()
    {
        var posted = await PostInvoiceAsync((10m, 100m, "Standard"));
        var etag = (await _orders.ReadOrderAsync(posted.Company, posted.OrderId)).ETag;

        var responses = await Task.WhenAll(Enumerable.Range(0, 10).Select(i =>
            CreditAsync(posted, etag, Body(null, "Returned", i % 2 == 0 ? Quantity(1, 10m) : Price(1, 60m)))));

        responses.Count(r => r.StatusCode == HttpStatusCode.Created).ShouldBe(1);
        responses.Count(r => r.StatusCode == HttpStatusCode.PreconditionFailed).ShouldBe(9);
        (await NumbersAsync(posted.Company.Tenant)).ShouldBe([Number(1)]);
    }

    [Fact]
    public async Task BR09_credit_memos_posted_in_parallel_have_no_gap_and_their_own_series()
    {
        var company = await _invoices.CreateSellerAsync();
        var bolt = await _invoices.CreateItemAsync(company, "BOLT", 1m, "Standard");
        var invoices = new List<Posted>();
        for (var i = 0; i < 8; i++)
        {
            invoices.Add(await PostInvoiceAsync(company, await _invoices.ShippedOrderAsync(company, (bolt, 1m))));
        }

        // Every two share a key, so half of them are rolled back after they took a number.
        var responses = await Task.WhenAll(invoices.Select(async (posted, i) =>
            await CreditAsync(posted, (await _orders.ReadOrderAsync(company, posted.OrderId)).ETag, Body(null, "Returned", Quantity(1, 1m)), $"key-{i / 2}")));

        responses.Count(r => r.StatusCode == HttpStatusCode.Created).ShouldBe(4);
        responses.Count(r => r.StatusCode == HttpStatusCode.UnprocessableEntity).ShouldBe(4);
        (await NumbersAsync(company.Tenant)).ShouldBe(Enumerable.Range(1, 4).Select(Number));
    }

    /// <summary>
    /// Whether SEF has the invoice decides what can be credited (BR-32): nothing while nobody knows, only the whole
    /// invoice when it does not have it or the buyer did not accept it, anything once they did.
    /// </summary>
    [Theory]
    [InlineData("Pending", "invoicing.e_invoice_not_settled", "invoicing.e_invoice_not_settled")]
    [InlineData("Unanswered", "invoicing.e_invoice_not_settled", "invoicing.e_invoice_not_settled")]
    [InlineData("WaitingForApiKey", "invoicing.only_whole_invoice", null)]
    [InlineData("Refused", "invoicing.only_whole_invoice", null)]
    [InlineData("Sent", "invoicing.only_whole_invoice", null)]
    [InlineData("Rejected", "invoicing.only_whole_invoice", null)]
    [InlineData("Accepted", null, null)]
    public async Task BR32_the_state_of_the_e_invoice_decides_what_can_be_credited(string status, string? partRefusal, string? wholeRefusal)
    {
        var part = await PostInvoiceAsync((10m, 100m, "Standard"), (2m, 50m, "Reduced"));
        var price = await PostInvoiceAsync((10m, 100m, "Standard"));
        var whole = await PostInvoiceAsync((10m, 100m, "Standard"), (2m, 50m, "Reduced"));
        foreach (var posted in new[] { part, price, whole })
        {
            await SetStatusAsync(posted, status);
        }

        await ShouldAnswerAsync(await CreditAsync(part, Quantity(1, 10m)), partRefusal); // one line of two is not the whole invoice
        await ShouldAnswerAsync(await CreditAsync(price, Price(1, 5m)), partRefusal);
        await ShouldAnswerAsync(await CreditAsync(whole, Quantity(1, 10m), Quantity(2, 2m)), wholeRefusal);
    }

    [Theory]
    [InlineData("WaitingForApiKey")]
    [InlineData("Refused")]
    public async Task BR32_a_credited_invoice_that_SEF_does_not_have_is_never_sent(string status)
    {
        var posted = await PostInvoiceAsync((10m, 100m, "Standard"));
        await SetStatusAsync(posted, status);
        using var admin = api.CreateClientFor(posted.Company.Tenant, "Admin");
        (await admin.PutAsJsonAsync("/api/invoicing/e-invoicing-key", new { apiKey = "key" }, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);

        await ReadAsync(await CreditAsync(posted, Quantity(1, 10m)));

        (await StatusAsync(posted)).ShouldBe("Withdrawn");
        await ShouldBeConflictAsync(await posted.Finance.PostAsync($"/api/invoicing/invoices/{posted.InvoiceId}/e-invoice/submit", null, Ct), "invoicing.e_invoice_not_waiting");
    }

    [Fact]
    public async Task BR32_any_part_of_an_invoice_from_before_e_invoicing_can_be_credited()
    {
        var posted = await PostInvoiceAsync((10m, 100m, "Standard"), (2m, 50m, "Reduced"));
        await _invoices.ExecuteAsOwnerAsync("DELETE FROM invoicing.e_invoice_submissions WHERE invoice_id = @id AND tenant_id = @tenant", posted.InvoiceId, posted.Company);

        (await CreditAsync(posted, Quantity(1, 1m))).StatusCode.ShouldBe(HttpStatusCode.Created);
        (await CreditAsync(posted, Price(2, 5m))).StatusCode.ShouldBe(HttpStatusCode.Created);
    }

    /// <summary>The key became unreadable after a request that got no answer: it waits for the key, and SEF may have it.</summary>
    [Fact]
    public async Task BR32_an_invoice_that_waits_for_the_key_after_a_lost_answer_cannot_be_credited()
    {
        var posted = await PostInvoiceAsync((10m, 100m, "Standard"));
        await _invoices.ExecuteAsOwnerAsync(
            "UPDATE invoicing.e_invoice_submissions SET status = 'WaitingForApiKey', request_may_have_arrived = true WHERE invoice_id = @id AND tenant_id = @tenant",
            posted.InvoiceId, posted.Company);

        await ShouldBeConflictAsync(await CreditAsync(posted, Quantity(1, 10m)), "invoicing.e_invoice_not_settled");
    }

    [Fact]
    public async Task BR32_a_credited_invoice_that_SEF_has_keeps_its_status()
    {
        var posted = await PostInvoiceAsync((10m, 100m, "Standard"));
        await SetStatusAsync(posted, "Rejected");

        await ReadAsync(await CreditAsync(posted, Quantity(1, 10m)));

        (await StatusAsync(posted)).ShouldBe("Rejected");
    }

    /// <summary>Someone starts the submission while the invoice is being credited: only one of the two may go through.</summary>
    [Fact]
    public async Task BR32_a_submission_started_during_the_credit_stops_it()
    {
        var posted = await PostInvoiceAsync((10m, 100m, "Standard"));
        await SetStatusAsync(posted, "WaitingForApiKey");
        await using var start = await _orders.OpenTransactionAsync(
            "UPDATE invoicing.e_invoice_submissions SET status = 'Pending' WHERE invoice_id = @id AND tenant_id = @tenant", posted.InvoiceId, posted.Company.Tenant);

        var credit = CreditAsync(posted, Quantity(1, 10m));
        (await _orders.WaitUntilBlockedByAsync(start.Connection.ProcessID, credit)).ShouldNotBeNull("the credit memo should be waiting for the submission");
        await start.CommitAsync(Ct);

        await ShouldBeConflictAsync(await credit, "invoicing.e_invoice_not_settled");
        (await ReadInvoicedAsync(posted)).Status.ShouldBe("Invoiced");
    }

    [Fact]
    public async Task BR31_the_posting_date_is_between_the_invoice_and_today()
    {
        var company = await _invoices.CreateSellerAsync();
        var bolt = await _invoices.CreateItemAsync(company, "BOLT", 1m, "Standard");
        var order = await _invoices.ShippedOrderAsync(company, (bolt, 5m));
        var lastYear = new DateOnly(Today.Year - 1, 12, 30);
        await _invoices.MoveShipmentAsync(company, "SHIP-00001", new DateTimeOffset(lastYear, new TimeOnly(12, 0), TimeSpan.Zero));
        var posted = await PostInvoiceAsync(company, order, lastYear);

        (await CreditAsync(posted, null, Body(Today.AddDays(1), "Returned", Quantity(1, 1m)))).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        await ShouldBeConflictAsync(await CreditAsync(posted, null, Body(lastYear.AddDays(-1), "Returned", Quantity(1, 1m))), "invoicing.posting_date_before_invoice");
        (await ReadAsync(await CreditAsync(posted, null, Body(lastYear, "Returned", Quantity(1, 1m))))).No.ShouldBe($"CM-{lastYear.Year % 100:D2}-00001");
    }

    [Fact]
    public async Task A_credit_memo_with_wrong_fields_answers_400()
    {
        var posted = await PostInvoiceAsync((10m, 100m, "Standard"), (2m, 50m, "Reduced"));

        await ShouldBeInvalidAsync(new { reason = "Returned" }, "lines");
        await ShouldBeInvalidAsync(Body(null, " ", Quantity(1, 1m)), "reason");
        await ShouldBeInvalidAsync(Body(null, new string('x', 201), Quantity(1, 1m)), "reason");
        await ShouldBeInvalidAsync(Body(null, "x", Quantity(null, 1m)), "lines[0].invoiceLineNo");
        await ShouldBeInvalidAsync(Body(null, "x", Quantity(3, 1m)), "lines[0].invoiceLineNo");
        await ShouldBeInvalidAsync(Body(null, "x", Quantity(1, 1m), Price(1, 1m)), "lines[1].invoiceLineNo");
        await ShouldBeInvalidAsync(Body(null, "x", Quantity(1, 0m)), "lines[0].quantity");
        await ShouldBeInvalidAsync(Body(null, "x", Quantity(1, 1.0001m)), "lines[0].quantity");
        await ShouldBeInvalidAsync(Body(null, "x", Price(1, 0m)), "lines[0].priceReduction");
        await ShouldBeInvalidAsync(Body(null, "x", Price(1, 0.001m)), "lines[0].priceReduction");
        await ShouldBeInvalidAsync(Body(null, "x", new { invoiceLineNo = 1 }), "lines[0]");
        await ShouldBeInvalidAsync(Body(null, "x", new { invoiceLineNo = 1, quantity = 1m, priceReduction = 1m }), "lines[0]");

        async Task ShouldBeInvalidAsync(object body, string field)
        {
            var response = await CreditAsync(posted, null, body);
            response.StatusCode.ShouldBe(HttpStatusCode.BadRequest, field);
            (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("errors").EnumerateObject().Select(e => e.Name).ShouldBe([field]);
        }
    }

    [Fact]
    public async Task A_credit_memo_needs_the_current_version_of_the_order()
    {
        var posted = await PostInvoiceAsync((10m, 100m, "Standard"));
        var old = (await _orders.ReadOrderAsync(posted.Company, posted.OrderId)).ETag;
        await ReadAsync(await CreditAsync(posted, Price(1, 5m)));

        (await CreditAsync(posted, old, Body(null, "Discount", Price(1, 5m)))).StatusCode.ShouldBe(HttpStatusCode.PreconditionFailed);
        (await SendAsync(posted.Finance, HttpMethod.Post, CreditUrl(posted.InvoiceId), null, Body(null, "Discount", Price(1, 5m))))
            .StatusCode.ShouldBe(HttpStatusCode.PreconditionRequired);
    }

    [Theory]
    [InlineData("Sales")]
    [InlineData("Warehouse")]
    public async Task Only_finance_and_admins_post_credit_memos_and_everyone_reads_them(string role)
    {
        var posted = await PostInvoiceAsync((10m, 100m, "Standard"));
        var memo = await CreditAsync(posted, Quantity(1, 1m));
        using var other = api.CreateClientFor(posted.Company.Tenant, role);

        (await CreditAsync(posted with { Finance = other }, Quantity(1, 1m))).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await other.GetAsync(memo.Headers.Location, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task BR13_another_tenants_invoice_and_credit_memo_are_not_found()
    {
        var owner = await PostInvoiceAsync((10m, 100m, "Standard"));
        var memo = await CreditAsync(owner, Quantity(1, 1m));
        memo.StatusCode.ShouldBe(HttpStatusCode.Created);
        var before = await _orders.ReadOrderAsync(owner.Company, owner.OrderId);
        using var intruder = api.CreateClientFor(Guid.NewGuid(), "Admin");

        (await CreditAsync(owner with { Finance = intruder }, Quantity(1, 1m))).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await intruder.GetAsync(memo.Headers.Location, Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await intruder.GetAsync($"{memo.Headers.Location}/pdf", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);

        await _orders.ShouldBeUnchangedAsync(owner.Company, before);
    }

    [Fact]
    public async Task BR11_a_blocked_customer_can_be_credited()
    {
        var posted = await PostInvoiceAsync((10m, 100m, "Standard"));
        using var admin = api.CreateClientFor(posted.Company.Tenant, "Admin");
        (await admin.PostAsync($"/api/sales/customers/{posted.Company.CustomerId}/block", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        (await CreditAsync(posted, Quantity(1, 1m))).StatusCode.ShouldBe(HttpStatusCode.Created);
    }

    [Theory]
    [InlineData("city")]
    [InlineData("postal_code")]
    public async Task BR22_a_credit_memo_without_a_complete_seller_is_refused_and_takes_no_number(string column)
    {
        var posted = await PostInvoiceAsync((10m, 100m, "Standard"));
        await _invoices.ExecuteAsOwnerAsync($"UPDATE platform.company_information SET {column} = '' WHERE tenant_id = @tenant OR tenant_id = @id", posted.InvoiceId, posted.Company);
        var before = await _orders.ReadOrderAsync(posted.Company, posted.OrderId);

        await ShouldBeConflictAsync(await CreditAsync(posted, Quantity(1, 1m)), "invoicing.company_information_incomplete");

        await _orders.ShouldBeUnchangedAsync(posted.Company, before);
        using var admin = api.CreateClientFor(posted.Company.Tenant, "Admin");
        await ChangeAsync(admin, "/api/platform/company", Seller);
        (await ReadAsync(await CreditAsync(posted, Quantity(1, 1m)))).No.ShouldBe(Number(1));
    }

    [Fact]
    public async Task BR23_a_credit_memo_keeps_the_exemption_reason_of_the_invoice_line()
    {
        var posted = await PostInvoiceAsync((10m, 100m, "Exempt"));

        var response = await CreditAsync(posted, Quantity(1, 1m));

        response.StatusCode.ShouldBe(HttpStatusCode.Created);
        var line = (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("lines")[0];
        line.GetProperty("vatExemption").GetProperty("code").GetString().ShouldBe("PDV-RS-ITEM-1");
        line.GetProperty("unitOfMeasure").GetProperty("code").GetString().ShouldBe("kom");
        (await PrintedTextAsync(posted.Finance, response)).ShouldContain("(PDV-RS-ITEM-1), stavke: 1");
    }

    [Fact]
    public async Task The_pdf_shows_the_credit_memo_as_it_was_posted()
    {
        var posted = await PostInvoiceAsync((10m, 1000.03m, "Standard"), (2m, 50m, "Reduced"));
        var response = await CreditAsync(posted, null, Body(null, "Vraćena roba", Quantity(1, 2.5m), Price(2, 5m)));
        var date = Today.ToString("dd.MM.yyyy.");

        var pdf = await posted.Finance.GetAsync($"{response.Headers.Location}/pdf", Ct);
        var page = await PrintedTextAsync(posted.Finance, response);

        pdf.Content.Headers.ContentType!.MediaType.ShouldBe("application/pdf");
        pdf.Content.Headers.ContentDisposition!.FileName.ShouldBe($"{Number(1)}.pdf");
        page.ShouldContain($"Knjižno odobrenje {Number(1)}");
        page.ShouldContain($"Datum izdavanja: {date}");
        page.ShouldContain("Mesto izdavanja: Novi Sad");
        page.ShouldContain($"Uz fakturu: INV-{Today.Year % 100:D2}-00001 od {date}");
        page.ShouldContain("Razlog: Vraćena roba");
        page.ShouldContain("Prodavac d.o.o.");
        page.ShouldContain("PIB: 100002887");
        page.ShouldContain("1 ITEM-1 Item ITEM-1 2,5 kom 1.000,03 20% 2.500,08");
        page.ShouldContain("2 ITEM-2 Item ITEM-2 (sniženje cene) 2 kom 5,00 10% 10,00");
        page.ShouldContain("Ukupno 2.510,08 501,02");
        page.ShouldContain("Ukupno odobreno (RSD): 3.011,10");
        page.ShouldNotContain("Za uplatu");
    }

    [Fact]
    public async Task The_pdf_for_a_customer_with_english_is_in_english()
    {
        var company = await _invoices.CreateSellerAsync();
        using var admin = api.CreateClientFor(company.Tenant, "Admin");
        await ChangeAsync(admin, $"/api/sales/customers/{company.CustomerId}",
            new { name = "Alfa d.o.o.", taxId = "100002887", registrationNo = "07023014", address = "Bulevar 1", postalCode = "11000", city = "Beograd", language = "en" });
        var bolt = await _invoices.CreateItemAsync(company, "BOLT", 1000m, "Standard");
        var posted = await PostInvoiceAsync(company, await _invoices.ShippedOrderAsync(company, (bolt, 3m)));

        var page = await PrintedTextAsync(posted.Finance, await CreditAsync(posted, Price(1, 5.5m)));

        page.ShouldContain($"Credit memo {Number(1)}");
        page.ShouldContain($"For invoice: INV-{Today.Year % 100:D2}-00001");
        page.ShouldContain("1 BOLT Item BOLT (price reduction) 3 kom 5.50 20% 16.50");
        page.ShouldContain("Total credited (RSD): 19.80");
    }

    [Fact]
    public async Task The_pdf_has_the_current_logo_of_the_company_also_on_an_older_credit_memo()
    {
        var posted = await PostInvoiceAsync((10m, 100m, "Standard"));
        var pdfUrl = $"{(await CreditAsync(posted, Quantity(1, 1m))).Headers.Location}/pdf";
        (await InvoicePdfTests.ReadImagesAsync(await posted.Finance.GetAsync(pdfUrl, Ct))).ShouldBeEmpty();

        using var admin = api.CreateClientFor(posted.Company.Tenant, "Admin");
        await InvoicePdfTests.ChangeLogoAsync(admin, HttpMethod.Put, CompanyLogoTests.Picture(400, 100));

        (await InvoicePdfTests.ReadImagesAsync(await posted.Finance.GetAsync(pdfUrl, Ct))).ShouldBe([(60, 15)]);
    }

    private static string Number(int number) => $"CM-{Today.Year % 100:D2}-{number:D5}";

    private static string CreditUrl(Guid invoiceId) => $"/api/invoicing/invoices/{invoiceId}/credit-memos";

    private static object Quantity(int? invoiceLineNo, decimal quantity) => new { invoiceLineNo, quantity };

    private static object Price(int? invoiceLineNo, decimal priceReduction) => new { invoiceLineNo, priceReduction };

    private static object Body(DateOnly? postingDate, string reason, params object[] lines) => new { postingDate, reason, lines };

    private Task<HttpResponseMessage> CreditAsync(Posted posted, params object[] lines) => CreditAsync(posted, null, Body(null, "Returned", lines));

    /// <summary>Without an ETag it sends the one the order has now.</summary>
    private async Task<HttpResponseMessage> CreditAsync(Posted posted, string? etag, object body, string? key = null)
    {
        etag ??= (await _orders.ReadOrderAsync(posted.Company, posted.OrderId)).ETag;
        var request = new HttpRequestMessage(HttpMethod.Post, CreditUrl(posted.InvoiceId)) { Content = JsonContent.Create(body) };
        request.Headers.IfMatch.Add(new EntityTagHeaderValue(etag));
        if (key is not null)
        {
            request.Headers.Add("Idempotency-Key", key);
        }

        return await posted.Finance.SendAsync(request, Ct);
    }

    /// <summary>An order with one line for each item, shipped and invoiced whole, whose buyer has accepted the e-invoice.</summary>
    private async Task<Posted> PostInvoiceAsync(params (decimal Quantity, decimal UnitPrice, string VatRate)[] items)
    {
        var company = await _invoices.CreateSellerAsync();
        var lines = new List<(Guid, decimal)>();
        foreach (var (quantity, unitPrice, vatRate) in items)
        {
            lines.Add((await _invoices.CreateItemAsync(company, $"ITEM-{lines.Count + 1}", unitPrice, vatRate), quantity));
        }

        return await PostInvoiceAsync(company, await _invoices.ShippedOrderAsync(company, [.. lines]));
    }

    private async Task<Posted> PostInvoiceAsync(Company company, ReadOrder order, DateOnly? postingDate = null)
    {
        var finance = api.CreateClientFor(company.Tenant, "Finance");
        var response = await InvoiceAsync(finance, order, postingDate, order.Lines.Select(line => (line.Id, line.Quantity)).ToArray());
        response.StatusCode.ShouldBe(HttpStatusCode.Created);
        var posted = new Posted(company, (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetGuid(), order.Id, finance);
        await SetStatusAsync(posted, "Accepted");
        return posted;
    }

    /// <summary>As if SEF or the buyer had answered. How a submission gets there is in <see cref="EInvoiceTests"/>.</summary>
    private Task SetStatusAsync(Posted posted, string status) =>
        _invoices.ExecuteAsOwnerAsync($"UPDATE invoicing.e_invoice_submissions SET status = '{status}' WHERE id = @id AND tenant_id = @tenant", posted.InvoiceId, posted.Company);

    /// <summary>As if SEF had taken the correction: only then can the goods be invoiced again (BR-34).</summary>
    private Task ConfirmCorrectionAsync(Posted posted, CreditMemo memo) =>
        _invoices.ExecuteAsOwnerAsync("""
            UPDATE invoicing.e_invoice_submissions SET status = CASE kind WHEN 'Cancellation' THEN 'Cancelled' ELSE 'Sent' END
            WHERE credit_memo_id = @id AND tenant_id = @tenant
            """, memo.Id, posted.Company);

    private static async Task<string?> StatusAsync(Posted posted) =>
        (await posted.Finance.GetFromJsonAsync<JsonElement>($"/api/invoicing/invoices/{posted.InvoiceId}/e-invoice", Ct)).GetProperty("status").GetString();

    private static async Task ChangeOrderTermsAsync(HttpClient admin, Guid orderId, Guid paymentTermsId)
    {
        var etag = (await admin.GetAsync($"{OrdersUrl}/{orderId}", Ct)).Headers.ETag!.Tag;
        (await SendAsync(admin, HttpMethod.Put, $"{OrdersUrl}/{orderId}/payment-terms", etag, new { paymentTermsId })).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    private static async Task ShouldAnswerAsync(HttpResponseMessage response, string? refusal)
    {
        if (refusal is null)
        {
            response.StatusCode.ShouldBe(HttpStatusCode.Created);
        }
        else
        {
            await ShouldBeConflictAsync(response, refusal);
        }
    }

    private static async Task<CreditMemo> ReadAsync(HttpResponseMessage response)
    {
        response.StatusCode.ShouldBe(HttpStatusCode.Created);
        return (await response.Content.ReadFromJsonAsync<CreditMemo>(Ct))!;
    }

    private static async Task<InvoicedOrder> ReadInvoicedAsync(Posted posted) =>
        (await posted.Finance.GetFromJsonAsync<InvoicedOrder>($"{OrdersUrl}/{posted.OrderId}", Ct))!;

    /// <summary>The numbers of the tenant's credit memos, in order. Raw SQL filters by tenant itself (ADR-0003).</summary>
    private async Task<List<string>> NumbersAsync(Guid tenant)
    {
        await using var owner = NpgsqlDataSource.Create(api.OwnerConnectionString);
        await using var command = owner.CreateCommand("SELECT no FROM invoicing.posted_credit_memos WHERE tenant_id = @tenant ORDER BY no");
        command.Parameters.AddWithValue("tenant", tenant);
        await using var reader = await command.ExecuteReaderAsync(Ct);
        var numbers = new List<string>();
        while (await reader.ReadAsync(Ct))
        {
            numbers.Add(reader.GetString(0));
        }

        return numbers;
    }
}
