using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using MiniErp.IntegrationTests.Sales;
using MiniErp.IntegrationTests.Telemetry;
using MiniErp.Platform.Time;
using Shouldly;
using static MiniErp.IntegrationTests.Invoicing.InvoiceTestData;
using static MiniErp.IntegrationTests.Sales.SalesOrderTestData;

namespace MiniErp.IntegrationTests.Invoicing;

/// <summary>
/// Credit memos at SEF (BR-33, BR-34, ADR-0026): the whole invoice is cancelled there, a part is corrected with a document of its
/// own. In the class of <see cref="EInvoiceTests"/>, because these tests make attempts too.
/// </summary>
public partial class EInvoiceTests
{
    private sealed record Correction(
        Guid InvoiceId, string InvoiceNo, string Kind, Guid? CreditMemoId, string? CreditMemoNo, string Status, long? SalesInvoiceId,
        DateTimeOffset? PausedSince, string? DecisionComment, DateTimeOffset? SettledAt, string? SettledBy, Attempt[] Attempts);

    /// <summary>A sent and decided invoice for 10 pieces at 100, ready to be credited.</summary>
    private sealed record Sale(Company Company, string Pib, Guid InvoiceId, Guid OrderId, HttpClient Finance);

    [Fact]
    public async Task BR33_crediting_the_whole_invoice_cancels_it_at_SEF()
    {
        using var simulator = Simulator();
        await using var host = Host(simulator.Server.CreateHandler());
        var sale = await SellAsync(host, "Sent");

        var memo = await CreditOkAsync(sale, 10m);
        (await CorrectionAsync(sale, memo)).ShouldSatisfyAllConditions(
            c => c.Status.ShouldBe("Pending"), c => c.Kind.ShouldBe("Cancellation"), c => c.CreditMemoId.ShouldBe(memo), c => c.InvoiceId.ShouldBe(sale.InvoiceId));
        await AttemptAsync(host);

        var correction = await CorrectionAsync(sale, memo);
        (correction.Status, correction.Attempts.ShouldHaveSingleItem().Outcome).ShouldBe(("Cancelled", "Sent"));
        (await ReadAsync(sale.Company, sale.InvoiceId)).Status.ShouldBe("Cancelled");
        (await ReceivedAsync(simulator, sale.Pib)).ShouldHaveSingleItem().GetProperty("status").GetString().ShouldBe("Storno");
    }

    [Fact]
    public async Task BR33_crediting_a_part_sends_a_document_that_the_buyer_decides_about()
    {
        using var simulator = Simulator();
        var clock = new MovingTimeProvider(DateTimeOffset.UtcNow.AddSeconds(30));
        await using var host = Host(simulator.Server.CreateHandler());
        var sale = await SellAsync(host, "Accepted", simulator);

        var memo = await CreditOkAsync(sale, 3m);
        await AttemptAsync(host);

        var sent = await CorrectionAsync(sale, memo);
        (sent.Status, sent.Kind).ShouldBe(("Sent", "CreditNote"));
        var received = (await ReceivedAsync(simulator, sale.Pib)).Single(document => document.GetProperty("invoiceNumber").GetString() == sent.CreditMemoNo);
        received.GetProperty("salesInvoiceId").GetInt64().ShouldBe(sent.SalesInvoiceId!.Value);
        received.GetProperty("sourceNumber").GetString().ShouldBe(sent.InvoiceNo);
        await DecideAsync(simulator, sent.SalesInvoiceId.Value, "approve");
        using var finance = ClientFor(host, sale.Company.Tenant, "Finance");
        (await StatusAsync(await finance.PostAsync($"{MemoUrl(memo)}/check-status", null, Ct))).ShouldBe("Accepted");
        (await ReadAsync(sale.Company, sale.InvoiceId)).Status.ShouldBe("Accepted");
    }

    /// <summary>A cancellation has no request id, so the repeat is refused, and only the status says that the first one worked.</summary>
    [Fact]
    public async Task BR33_a_cancellation_whose_answer_was_lost_is_found_out_by_the_status()
    {
        using var simulator = Simulator();
        await using var host = Host(simulator.Server.CreateHandler());
        var sale = await SellAsync(host, "Sent");
        using var control = simulator.CreateClient();
        (await control.PatchAsJsonAsync("/simulator/settings", new { lostResponseRate = 1 }, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        var memo = await CreditOkAsync(sale, 10m);

        await AttemptAsync(host);
        (await CorrectionAsync(sale, memo)).Status.ShouldBe("Pending");
        (await control.PatchAsJsonAsync("/simulator/settings", new { lostResponseRate = 0 }, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        await AttemptAsync(host, after: TimeSpan.FromMinutes(1));

        var correction = await CorrectionAsync(sale, memo);
        correction.Status.ShouldBe("Cancelled");
        correction.Attempts.Select(attempt => attempt.Outcome).ShouldBe(["NoAnswer", "Sent"]);
        (await ReadAsync(sale.Company, sale.InvoiceId)).Status.ShouldBe("Cancelled");
    }

    [Fact]
    public async Task BR33_a_document_whose_answer_was_lost_is_repeated_and_SEF_has_it_once()
    {
        using var simulator = Simulator();
        await using var host = Host(simulator.Server.CreateHandler());
        var sale = await SellAsync(host, "Accepted", simulator);
        using var control = simulator.CreateClient();
        (await control.PatchAsJsonAsync("/simulator/settings", new { lostResponseRate = 1 }, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        var memo = await CreditOkAsync(sale, 3m);

        await AttemptAsync(host);
        (await control.PatchAsJsonAsync("/simulator/settings", new { lostResponseRate = 0 }, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        await AttemptAsync(host, after: TimeSpan.FromMinutes(1));

        (await CorrectionAsync(sale, memo)).ShouldSatisfyAllConditions(
            c => c.Status.ShouldBe("Sent"), c => c.Attempts.Select(attempt => attempt.RequestId).Distinct().ShouldHaveSingleItem());
        (await ReceivedAsync(simulator, sale.Pib)).Count.ShouldBe(2);
    }

    /// <summary>A person cancelled it at SEF, or the buyer's side did not allow it: what counts is what SEF says about the invoice.</summary>
    [Theory]
    [InlineData("Storno", "Cancelled")]
    [InlineData("Approved", "Refused")]
    public async Task BR33_a_refused_cancellation_asks_SEF_whether_the_invoice_is_cancelled(string sefStatus, string expected)
    {
        var sef = new FakeSef(_ => Accepted(1)) { Cancel = _ => Json(HttpStatusCode.BadRequest, """{"Message":"No.","ErrorCode":"InvoiceCannotBeStornoCancelled"}""") };
        await using var host = Host(sef);
        var sale = await SellAsync(host, "Sent");
        sef.Status = _ => Json(HttpStatusCode.OK, $$"""{"Status":"{{sefStatus}}"}""");

        var memo = await CreditOkAsync(sale, 10m);
        await AttemptAsync(host);
        await AttemptAsync(host, after: TimeSpan.FromHours(1));

        (await CorrectionAsync(sale, memo)).ShouldSatisfyAllConditions(c => c.Status.ShouldBe(expected), c => c.Attempts.Length.ShouldBe(1));
        (await ReadAsync(sale.Company, sale.InvoiceId)).Status.ShouldBe(expected == "Cancelled" ? "Cancelled" : "Sent");
        sef.Cancellations.Count.ShouldBe(1);
    }

    /// <summary>An answer that does not say that the invoice is cancelled is none: the request is repeated.</summary>
    [Theory]
    [InlineData(200, "<html>Welcome</html>")]
    [InlineData(200, """{"Status":"Sent"}""")]
    [InlineData(500, "{}")]
    public async Task BR33_a_cancellation_counts_only_when_SEF_says_so(int status, string body)
    {
        var sef = new FakeSef(_ => Accepted(1)) { Cancel = _ => Json((HttpStatusCode)status, body) };
        await using var host = Host(sef);
        var sale = await SellAsync(host, "Sent");
        var memo = await CreditOkAsync(sale, 10m);

        await AttemptAsync(host);

        (await CorrectionAsync(sale, memo)).ShouldSatisfyAllConditions(c => c.Status.ShouldBe("Pending"), c => c.Attempts.Single().Outcome.ShouldBe("NoAnswer"));
        await FinishAsync(sale.Company);
    }

    [Fact]
    public async Task BR33_a_cancellation_that_never_got_an_answer_is_marked_and_can_be_started_again()
    {
        var sef = new FakeSef(_ => Accepted(1)) { Cancel = _ => Json(HttpStatusCode.InternalServerError, "{}") };
        await using var host = Host(sef);
        var sale = await SellAsync(host, "Sent");
        var memo = await CreditOkAsync(sale, 10m);

        await AttemptAsync(host, maxAttempts: 1);
        (await CorrectionAsync(sale, memo)).Status.ShouldBe("Unanswered");
        sef.Cancel = _ => Json(HttpStatusCode.OK, """{"Status":"Storno"}""");
        (await sale.Finance.PostAsync($"{MemoUrl(memo)}/submit", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        await AttemptAsync(host);

        (await CorrectionAsync(sale, memo)).Status.ShouldBe("Cancelled");
    }

    [Fact]
    public async Task BR29_BR33_cancellations_wait_out_an_outage_and_do_not_stop_the_invoices()
    {
        var sef = new FakeSef(_ => Accepted(1)) { Cancel = _ => Json(HttpStatusCode.ServiceUnavailable, "{}") };
        var clock = new MovingTimeProvider(DateTimeOffset.UtcNow.AddSeconds(30));
        await using var host = Host(sef, clock);
        var sale = await SellAsync(host, "Sent", clock: clock);
        var memo = await CreditOkAsync(sale, 10m);

        await AttemptForAsync(host, clock, TimeSpan.FromHours(1));
        (await CorrectionAsync(sale, memo)).ShouldSatisfyAllConditions(c => c.Status.ShouldBe("Pending"), c => c.PausedSince.ShouldNotBeNull());
        for (var requests = sef.Cancellations.Count; sef.Cancellations.Count == requests; clock.Now = clock.Now.AddSeconds(5))
        {
            await AttemptAsync(host, clock); // until one has just failed: its circuit lets nothing through for a minute now
        }

        var other = await PostAsync(sale.Company, await _invoices.CreateItemAsync(sale.Company, "NUT", 1m, "Standard"));
        await AttemptAsync(host, clock);
        (await ReadAsync(sale.Company, other)).Status.ShouldBe("Sent");

        sef.Cancel = _ => Json(HttpStatusCode.OK, """{"Status":"Storno"}""");
        await AttemptForAsync(host, clock, TimeSpan.FromMinutes(11));
        (await CorrectionAsync(sale, memo)).ShouldSatisfyAllConditions(c => c.Status.ShouldBe("Cancelled"), c => c.PausedSince.ShouldBeNull());
        await FinishAsync(sale.Company);
    }

    [Fact]
    public async Task BR33_the_cancellation_names_the_invoice_the_credit_memo_and_the_reason()
    {
        var sef = new FakeSef(_ => Accepted(4711));
        await using var host = Host(sef);
        var sale = await SellAsync(host, "Rejected");
        var memo = await CreditOkAsync(sale, 10m);

        await AttemptAsync(host);

        var body = sef.Cancellations.ShouldHaveSingleItem();
        (body.GetProperty("invoiceId").GetInt64(), body.GetProperty("stornoNumber").GetString(), body.GetProperty("stornoComment").GetString())
            .ShouldBe((4711L, (await CorrectionAsync(sale, memo)).CreditMemoNo, "Returned"));
    }

    [Fact]
    public async Task BR33_the_document_says_what_the_credit_memo_says()
    {
        var sef = new FakeSef(_ => Accepted(1));
        await using var host = Host(sef);
        var (company, seller) = await CreateSellerAsync();
        await EnterKeyAsync(company);
        using var admin = api.CreateClientFor(company.Tenant, "Admin");
        (await admin.PostAsJsonAsync(BankAccountTests.Url, new { bankName = "Bank", accountNo = BankAccountTests.First }, Ct)).StatusCode.ShouldBe(HttpStatusCode.Created);
        var bolt = await _invoices.CreateItemAsync(company, "BOLT", 10.05m, "Standard");
        var land = await _invoices.CreateItemAsync(company, "LAND", 100m, "Exempt");
        var order = await _invoices.ShippedOrderAsync(company, (bolt, 5m), (land, 3m));
        var invoice = await (await InvoiceAsync(admin, order, null, order.Lines.Select(line => (line.Id, line.Quantity)).ToArray())).Content.ReadFromJsonAsync<JsonElement>(Ct);
        await AttemptAsync(host);
        var invoiceId = invoice.GetProperty("id").GetGuid();
        await ExecuteAsync("UPDATE invoicing.e_invoice_submissions SET status = 'Accepted' WHERE tenant_id = @tenant AND id = @value", company, invoiceId);

        var posted = await CreditAsync(company, admin, invoiceId, order.Id, new { invoiceLineNo = 1, quantity = 2.5m }, new { invoiceLineNo = 2, priceReduction = 10m });
        posted.StatusCode.ShouldBe(HttpStatusCode.Created);
        var memo = await posted.Content.ReadFromJsonAsync<JsonElement>(Ct);
        await AttemptAsync(host);

        var ubl = sef.Documents.Last();
        var date = memo.GetProperty("postingDate").GetString()!;
        ubl.Name.ShouldBe(System.Xml.Linq.XName.Get("CreditNote", "urn:oasis:names:specification:ubl:schema:xsd:CreditNote-2"));
        ubl.Elements().Select(element => element.Name.LocalName).ShouldBe(
        [
            "CustomizationID", "ID", "IssueDate", "CreditNoteTypeCode", "Note", "DocumentCurrencyCode", "BillingReference", "AccountingSupplierParty",
            "AccountingCustomerParty", "Delivery", "PaymentMeans", "TaxTotal", "LegalMonetaryTotal", "CreditNoteLine", "CreditNoteLine",
        ]);
        Texts(ubl, "ID", "IssueDate", "CreditNoteTypeCode", "Note", "DocumentCurrencyCode", "Delivery/ActualDeliveryDate")
            .ShouldBe([memo.GetProperty("no").GetString()!, date, "381", "Returned", "RSD", date]);
        Texts(ubl, "BillingReference/InvoiceDocumentReference/ID", "BillingReference/InvoiceDocumentReference/IssueDate")
            .ShouldBe([invoice.GetProperty("no").GetString()!, invoice.GetProperty("postingDate").GetString()!]);
        Texts(ubl.Element(Cac + "AccountingSupplierParty")!.Element(Cac + "Party")!, "EndpointID", "PartyLegalEntity/CompanyID").ShouldBe([seller, "17162543"]);
        Texts(ubl, "TaxTotal/TaxAmount", "LegalMonetaryTotal/LineExtensionAmount", "LegalMonetaryTotal/TaxInclusiveAmount", "LegalMonetaryTotal/PayableAmount")
            .ShouldBe(["5.03", "55.13", "60.16", "60.16"]);
        ubl.Descendants(Cac + "TaxSubtotal").Select(subtotal => string.Join('|', Texts(subtotal, "TaxableAmount", "TaxAmount", "TaxCategory/ID", "TaxCategory/Percent", "TaxCategory/TaxExemptionReasonCode")))
            .ShouldBe(["25.13|5.03|S|20|", "30.00|0.00|E|0|PDV-RS-LAND"]);
        ubl.Elements(Cac + "CreditNoteLine").Select(line => string.Join('|', Texts(line, "ID", "CreditedQuantity", "LineExtensionAmount", "Item/Name", "Item/ClassifiedTaxCategory/ID", "Price/PriceAmount")))
            .ShouldBe(["1|2.5|25.13|Item BOLT|S|10.05", "2|3|30.00|Item LAND|E|10.00"]);
        ubl.Descendants(Cbc + "CreditedQuantity").ShouldAllBe(quantity => quantity.Attribute("unitCode")!.Value == "H87");
    }

    /// <summary>The key comes later, as for an invoice (BR-27).</summary>
    [Fact]
    public async Task BR33_without_an_api_key_the_correction_waits_until_someone_starts_it()
    {
        var sef = new FakeSef(_ => Accepted(1));
        await using var host = Host(sef);
        var sale = await SellAsync(host, "Sent");
        await ExecuteAsync("DELETE FROM invoicing.e_invoicing_keys WHERE tenant_id = @tenant AND @value::uuid IS NULL", sale.Company, null);

        var memo = await CreditOkAsync(sale, 10m);
        await AttemptAsync(host);
        (await CorrectionAsync(sale, memo)).Status.ShouldBe("WaitingForApiKey");
        await EnterKeyAsync(sale.Company);
        (await sale.Finance.PostAsync($"{MemoUrl(memo)}/submit", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        await AttemptAsync(host);

        (await CorrectionAsync(sale, memo)).Status.ShouldBe("Cancelled");
        await FinishAsync(sale.Company);
    }

    /// <summary>Two valid invoices for the same goods must never stand at SEF at once.</summary>
    [Theory]
    [InlineData("Sent", 10, "Cancelled")]
    [InlineData("Accepted", 3, "Sent")]
    public async Task BR34_a_credited_quantity_is_invoiced_again_only_when_SEF_has_the_correction(string invoiceStatus, int quantity, string confirmed)
    {
        var sef = new FakeSef(_ => Accepted(1));
        await using var host = Host(sef);
        var sale = await SellAsync(host, invoiceStatus);
        var memo = await CreditOkAsync(sale, quantity);
        var before = await _orders.ReadOrderAsync(sale.Company, sale.OrderId);

        await ShouldBeConflictAsync(await InvoiceAsync(sale.Finance, before, null, (before.Lines[0].Id, 1m)), "invoicing.correction_not_confirmed");
        await _orders.ShouldBeUnchangedAsync(sale.Company, before);
        await AttemptAsync(host);

        (await CorrectionAsync(sale, memo)).Status.ShouldBe(confirmed);
        (await InvoiceAsync(sale.Finance, before, null, (before.Lines[0].Id, (decimal)quantity))).StatusCode.ShouldBe(HttpStatusCode.Created);
        await FinishAsync(sale.Company);
    }

    /// <summary>SEF never had the invoice, so there is nothing to correct there and nothing to wait for.</summary>
    [Fact]
    public async Task BR33_BR34_crediting_an_invoice_that_SEF_never_had_sends_nothing_and_blocks_nothing()
    {
        var (company, _) = await CreateSellerAsync();
        using var finance = api.CreateClientFor(company.Tenant, "Finance");
        var invoiceId = await PostAsync(company);
        await EnterKeyAsync(company);
        var orderId = (await finance.GetFromJsonAsync<JsonElement>($"/api/invoicing/invoices/{invoiceId}", Ct)).GetProperty("salesOrderId").GetGuid();

        var posted = await CreditAsync(company, finance, invoiceId, orderId, Pieces(1m));

        posted.StatusCode.ShouldBe(HttpStatusCode.Created);
        var memo = (await posted.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetGuid();
        (await finance.GetAsync(MemoUrl(memo), Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await ReadAsync(company, invoiceId)).Status.ShouldBe("Withdrawn");
        var order = await _orders.ReadOrderAsync(company, orderId);
        (await InvoiceAsync(finance, order, null, (order.Lines[0].Id, 1m))).StatusCode.ShouldBe(HttpStatusCode.Created);
        await FinishAsync(company);
    }

    /// <summary>SEF had the credit note, the goods were invoiced again, and only then the buyer rejected it. They are on two invoices now; new goods are not.</summary>
    [Fact]
    public async Task BR34_goods_shipped_after_a_late_rejection_can_be_invoiced()
    {
        var (company, _) = await CreateSellerAsync();
        await EnterKeyAsync(company);
        using var finance = api.CreateClientFor(company.Tenant, "Finance");
        var order = await _orders.CreateReleasedOrderAsync(company, (await _invoices.CreateItemAsync(company, "BOLT", 100m, "Standard"), 10m));
        order = await _invoices.ShipLineAsync(company, order, 4m);
        var invoiceId = (await (await InvoiceAsync(finance, order, null, (order.Lines[0].Id, 4m))).Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetGuid();
        await ExecuteAsync("UPDATE invoicing.e_invoice_submissions SET status = 'Accepted' WHERE tenant_id = @tenant AND id = @value", company, invoiceId);
        (await CreditAsync(company, finance, invoiceId, order.Id, Pieces(3m))).StatusCode.ShouldBe(HttpStatusCode.Created);
        await SetCorrectionAsync(company, invoiceId, "Sent");
        order = await _orders.ReadOrderAsync(company, order.Id);
        (await InvoiceAsync(finance, order, null, (order.Lines[0].Id, 3m))).StatusCode.ShouldBe(HttpStatusCode.Created);
        await SetCorrectionAsync(company, invoiceId, "Rejected");
        order = await _invoices.ShipLineAsync(company, await _orders.ReadOrderAsync(company, order.Id), 6m);

        var invoiced = await InvoiceAsync(finance, order, null, (order.Lines[0].Id, 6m));

        invoiced.StatusCode.ShouldBe(HttpStatusCode.Created);
        (await invoiced.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("lines")[0].GetProperty("shipments").EnumerateArray()
            .Select(shipment => (shipment.GetProperty("shipmentNo").GetString(), shipment.GetProperty("quantity").GetDecimal())).ShouldBe([("SHIP-00002", 6m)]);
        await FinishAsync(company);
    }

    /// <summary>The refusal says nothing about the invoice when SEF does not say its status either.</summary>
    [Theory]
    [InlineData(500, "Pending", "NoAnswer")]
    [InlineData(404, "Refused", "Refused")]
    public async Task BR33_a_refused_cancellation_whose_status_is_unknown(int statusOfStatus, string expected, string outcome)
    {
        var sef = new FakeSef(_ => Accepted(1)) { Cancel = _ => Json(HttpStatusCode.BadRequest, "{}") };
        await using var host = Host(sef);
        var sale = await SellAsync(host, "Sent");
        sef.Status = _ => Json((HttpStatusCode)statusOfStatus, "{}");
        var memo = await CreditOkAsync(sale, 10m);

        await AttemptAsync(host);

        (await CorrectionAsync(sale, memo)).ShouldSatisfyAllConditions(c => c.Status.ShouldBe(expected), c => c.Attempts.Single().Outcome.ShouldBe(outcome));
        await FinishAsync(sale.Company);
    }

    /// <summary>The first request may have worked, and SEF does not say: nobody knows, as for an invoice (BR-27).</summary>
    [Fact]
    public async Task BR33_a_cancellation_refused_after_a_lost_answer_is_unanswered_when_the_status_is_refused_too()
    {
        var sef = new FakeSef(_ => Accepted(1)) { Cancel = _ => throw new HttpRequestException("Cut.") };
        await using var host = Host(sef);
        var sale = await SellAsync(host, "Sent");
        var memo = await CreditOkAsync(sale, 10m);
        await AttemptAsync(host);
        sef.Cancel = _ => Json(HttpStatusCode.Unauthorized, "{}");
        sef.Status = _ => Json(HttpStatusCode.Unauthorized, "{}");

        await AttemptAsync(host, after: TimeSpan.FromMinutes(1));

        (await CorrectionAsync(sale, memo)).Status.ShouldBe("Unanswered");
    }

    /// <summary>What was shipped since then was never on the credited invoice.</summary>
    [Fact]
    public async Task BR34_goods_that_were_not_credited_do_not_wait()
    {
        var sef = new FakeSef(_ => Accepted(1));
        await using var host = Host(sef);
        var (company, _) = await CreateSellerAsync();
        await EnterKeyAsync(company);
        using var finance = api.CreateClientFor(company.Tenant, "Finance");
        var order = await _orders.CreateReleasedOrderAsync(company, (await _invoices.CreateItemAsync(company, "BOLT", 100m, "Standard"), 10m));
        order = await _invoices.ShipLineAsync(company, order, 4m);
        var invoice = await (await InvoiceAsync(finance, order, null, (order.Lines[0].Id, 4m))).Content.ReadFromJsonAsync<JsonElement>(Ct);
        await AttemptAsync(host);
        (await CreditAsync(company, finance, invoice.GetProperty("id").GetGuid(), order.Id, new { invoiceLineNo = 1, quantity = 4m })).StatusCode.ShouldBe(HttpStatusCode.Created);
        order = await _invoices.ShipLineAsync(company, await _orders.ReadOrderAsync(company, order.Id), 6m);

        var tooMany = await InvoiceAsync(finance, order, null, (order.Lines[0].Id, 7m));
        var free = await InvoiceAsync(finance, order, null, (order.Lines[0].Id, 6m));

        tooMany.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        var problem = await tooMany.Content.ReadFromJsonAsync<JsonElement>(Ct);
        problem.GetProperty("code").GetString().ShouldBe("invoicing.correction_not_confirmed");
        problem.GetProperty("lines")[0].GetProperty("quantity").GetDecimal().ShouldBe(6m);
        free.StatusCode.ShouldBe(HttpStatusCode.Created);
        (await free.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("lines")[0].GetProperty("shipments").EnumerateArray()
            .Select(shipment => shipment.GetProperty("shipmentNo").GetString()).ShouldBe(["SHIP-00002"]);
        await FinishAsync(company);
    }

    [Fact]
    public async Task BR34_a_rejected_correction_stops_everything_about_its_invoice_until_a_person_settles_it()
    {
        using var simulator = Simulator();
        await using var host = Host(simulator.Server.CreateHandler());
        var sale = await SellAsync(host, "Accepted", simulator);
        var memo = await CreditOkAsync(sale, 3m);
        await AttemptAsync(host);
        await ShouldBeConflictAsync(await SettleAsync(sale, memo), "invoicing.nothing_to_settle");
        await DecideAsync(simulator, (await CorrectionAsync(sale, memo)).SalesInvoiceId!.Value, "reject");
        using var finance = ClientFor(host, sale.Company.Tenant, "Finance");
        (await StatusAsync(await finance.PostAsync($"{MemoUrl(memo)}/check-status", null, Ct))).ShouldBe("Rejected");

        var order = await _orders.ReadOrderAsync(sale.Company, sale.OrderId);
        await ShouldBeConflictAsync(await CreditAsync(sale, 1m), "invoicing.credit_memo_rejected");
        await ShouldBeConflictAsync(await InvoiceAsync(sale.Finance, order, null, (order.Lines[0].Id, 1m)), "invoicing.correction_not_confirmed");
        (await SettleAsync(sale, memo)).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        (await CorrectionAsync(sale, memo)).ShouldSatisfyAllConditions(
            c => c.Status.ShouldBe("Rejected"), c => c.DecisionComment.ShouldNotBeNull(), c => c.SettledAt.ShouldNotBeNull(), c => c.SettledBy.ShouldNotBeNullOrEmpty());
        await ShouldBeConflictAsync(await SettleAsync(sale, memo), "invoicing.nothing_to_settle");
        (await InvoiceAsync(sale.Finance, order, null, (order.Lines[0].Id, 1m))).StatusCode.ShouldBe(HttpStatusCode.Created);
        (await CreditAsync(sale, 1m)).StatusCode.ShouldBe(HttpStatusCode.Created);
        await FinishAsync(sale.Company);
    }

    /// <summary>SEF does not take it, and a person has corrected the invoice there by hand: then it must not be sent any more.</summary>
    [Fact]
    public async Task BR34_a_correction_that_SEF_refused_can_be_settled_and_is_not_sent_afterwards()
    {
        var sef = new FakeSef(_ => Accepted(1));
        await using var host = Host(sef);
        var sale = await SellAsync(host, "Accepted");
        var memo = await CreditOkAsync(sale, 3m);
        sef.Answer = _ => Json(HttpStatusCode.BadRequest, """{"Message":"No.","ErrorCode":"UBLSourceInvoiceNotApproved"}""");
        await AttemptAsync(host);
        (await CorrectionAsync(sale, memo)).Status.ShouldBe("Refused");

        (await SettleAsync(sale, memo)).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        await ShouldBeConflictAsync(await sale.Finance.PostAsync($"{MemoUrl(memo)}/submit", null, Ct), "invoicing.e_invoice_not_waiting");
        var order = await _orders.ReadOrderAsync(sale.Company, sale.OrderId);
        (await InvoiceAsync(sale.Finance, order, null, (order.Lines[0].Id, 3m))).StatusCode.ShouldBe(HttpStatusCode.Created);
        await FinishAsync(sale.Company);
    }

    /// <summary>Someone cancelled the credit note in the portal of SEF: the old invoice stands there in full again.</summary>
    [Theory]
    [InlineData("Sent", true)]
    [InlineData("Sent", false)]
    [InlineData("Accepted", true)]
    [InlineData("Accepted", false)]
    public async Task BR34_a_credit_note_that_was_cancelled_at_SEF_corrects_nothing_until_it_is_settled(string status, bool isAsked)
    {
        var ids = 500L;
        var sef = new FakeSef(_ => Accepted(Interlocked.Increment(ref ids)));
        var clock = new MovingTimeProvider(DateTimeOffset.UtcNow.AddSeconds(30));
        await using var host = Host(sef, clock);
        var sale = await SellAsync(host, "Accepted", clock: clock);
        var memo = await CreditOkAsync(sale, 3m);
        await AttemptAsync(host, clock);
        var sent = await CorrectionAsync(sale, memo);
        await SetCorrectionAsync(sale.Company, sale.InvoiceId, status);
        if (isAsked)
        {
            sef.Status = _ => Json(HttpStatusCode.OK, """{"Status":"Storno"}""");
            using var finance = ClientFor(host, sale.Company.Tenant, "Finance");
            (await StatusAsync(await finance.PostAsync($"{MemoUrl(memo)}/check-status", null, Ct))).ShouldBe("Cancelled");
        }
        else
        {
            // Both on one day: the last one counts.
            var key = $"key-{sale.Company.Tenant}";
            sef.Changes = (apiKey, _) => apiKey == key ? Changes((sent.SalesInvoiceId!.Value, "Approved"), (sent.SalesInvoiceId.Value, "Storno")) : Changes();
            clock.Now = Morning(clock, 1);
            await AttemptAsync(host, clock);
        }

        (await CorrectionAsync(sale, memo)).Status.ShouldBe("Cancelled");
        (await ReadAsync(sale.Company, sale.InvoiceId)).Status.ShouldBe("Accepted");
        var order = await _orders.ReadOrderAsync(sale.Company, sale.OrderId);
        await ShouldBeConflictAsync(await InvoiceAsync(sale.Finance, order, null, (order.Lines[0].Id, 1m)), "invoicing.correction_not_confirmed");
        await ShouldBeConflictAsync(await CreditAsync(sale, 1m), "invoicing.credit_memo_rejected");
        (await SettleAsync(sale, memo)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await InvoiceAsync(sale.Finance, order, null, (order.Lines[0].Id, 1m))).StatusCode.ShouldBe(HttpStatusCode.Created);
        await FinishAsync(sale.Company);
    }

    /// <summary>Nothing was read for longer than SEF lists the changes: accepted credit notes are asked about too, invoices with a decision are not.</summary>
    [Fact]
    public async Task BR30_BR34_a_credit_note_cancelled_on_a_day_that_is_no_longer_listed_is_found()
    {
        var ids = 900L;
        var sef = new FakeSef(_ => Accepted(Interlocked.Increment(ref ids)));
        var clock = new MovingTimeProvider(DateTimeOffset.UtcNow.AddSeconds(30));
        await using var host = Host(sef, clock);
        var sale = await SellAsync(host, "Accepted", clock: clock);
        var memo = await CreditOkAsync(sale, 3m);
        await AttemptAsync(host, clock);
        await SetCorrectionAsync(sale.Company, sale.InvoiceId, "Accepted");
        sef.Status = _ => Json(HttpStatusCode.OK, """{"Status":"Storno"}""");

        clock.Now = Morning(clock, 45);
        await AttemptAsync(host, clock);

        (await CorrectionAsync(sale, memo)).Status.ShouldBe("Cancelled");
        (await ReadAsync(sale.Company, sale.InvoiceId)).Status.ShouldBe("Accepted");
        await FinishAsync(sale.Company);
    }

    /// <summary>It waited for SEF when it was settled, and waits for nothing any more.</summary>
    [Fact]
    public async Task BR29_BR34_a_settled_credit_note_does_not_show_an_outage()
    {
        var sef = new FakeSef(_ => Accepted(1));
        await using var host = Host(sef);
        var sale = await SellAsync(host, "Accepted");
        var memo = await CreditOkAsync(sale, 3m);
        await ExecuteAsync("UPDATE invoicing.e_invoice_submissions SET status = 'Unanswered', paused_since = now() WHERE tenant_id = @tenant AND id = @value", sale.Company, memo);

        (await SettleAsync(sale, memo)).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        (await CorrectionAsync(sale, memo)).PausedSince.ShouldBeNull();
        await FinishAsync(sale.Company);
    }

    /// <summary>SEF has it, but refuses every repeat, e.g. because the API key was replaced. A person has looked there and says so.</summary>
    [Fact]
    public async Task BR34_an_unanswered_credit_note_can_be_settled_and_is_not_sent_afterwards()
    {
        var sef = new FakeSef(_ => Accepted(1));
        await using var host = Host(sef);
        var sale = await SellAsync(host, "Accepted");
        var memo = await CreditOkAsync(sale, 3m);
        sef.Answer = _ => throw new HttpRequestException("Cut.");
        await AttemptAsync(host, maxAttempts: 1);
        (await CorrectionAsync(sale, memo)).Status.ShouldBe("Unanswered");

        await ShouldBeConflictAsync(await SettleAsync(sale, memo), "invoicing.e_invoice_sent_just_now");
        await ExecuteAsync("UPDATE invoicing.e_invoice_submissions SET last_request_at = last_request_at - interval '3 minutes' WHERE tenant_id = @tenant AND id = @value", sale.Company, memo);
        (await SettleAsync(sale, memo)).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        // The failed message is restarted by someone who does not know.
        var requests = sef.RequestIds.Count;
        await ExecuteAsync(
            "UPDATE platform.outbox_messages SET failed_at = NULL, attempts = 0, next_attempt_at = now() WHERE tenant_id = @tenant AND @value::uuid IS NULL AND failed_at IS NOT NULL", sale.Company, null);
        await AttemptAsync(host);
        sef.RequestIds.Count.ShouldBe(requests);
        var order = await _orders.ReadOrderAsync(sale.Company, sale.OrderId);
        (await InvoiceAsync(sale.Finance, order, null, (order.Lines[0].Id, 3m))).StatusCode.ShouldBe(HttpStatusCode.Created);
        await FinishAsync(sale.Company);
    }

    /// <summary>SEF has cancelled the invoice, so that must be saved also when the invoice's row changes at that moment, and also by the last attempt.</summary>
    [Fact]
    public async Task BR33_a_cancellation_is_saved_although_the_invoice_changes_at_the_same_moment()
    {
        var sef = new FakeSef(_ => Accepted(1));
        await using var host = Host(sef);
        var sale = await SellAsync(host, "Sent");
        var memo = await CreditOkAsync(sale, 10m);
        using var measured = new CollectedMeasurements(host.Services);
        await using var decision = await _orders.OpenTransactionAsync(
            "UPDATE invoicing.e_invoice_submissions SET status = 'Accepted' WHERE id = @id AND tenant_id = @tenant", sale.InvoiceId, sale.Company.Tenant);

        var attempt = AttemptAsync(host, maxAttempts: 1);
        (await _orders.WaitUntilBlockedByAsync(decision.Connection.ProcessID, attempt)).ShouldNotBeNull("the attempt should be waiting for the row of the invoice");
        await decision.CommitAsync(Ct);
        await attempt;

        (await CorrectionAsync(sale, memo)).ShouldSatisfyAllConditions(c => c.Status.ShouldBe("Cancelled"), c => c.Attempts.Length.ShouldBe(1));
        (await ReadAsync(sale.Company, sale.InvoiceId)).Status.ShouldBe("Cancelled");
        measured.All.ShouldHaveSingleItem().Tags["document"].ShouldBe("Cancellation"); // saved twice, committed once
    }

    [Theory]
    [InlineData("Sales")]
    [InlineData("Warehouse")]
    public async Task Only_finance_acts_on_a_correction_and_every_role_reads_it(string role)
    {
        var sef = new FakeSef(_ => Accepted(1));
        await using var host = Host(sef);
        var sale = await SellAsync(host, "Accepted");
        var memo = await CreditOkAsync(sale, 3m);
        using var client = api.CreateClientFor(sale.Company.Tenant, role);

        (await client.GetAsync(MemoUrl(memo), Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        foreach (var action in new[] { "submit", "confirm-not-received", "check-status", "settle" })
        {
            (await client.PostAsync($"{MemoUrl(memo)}/{action}", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden, action);
        }

        await FinishAsync(sale.Company);
    }

    [Fact]
    public async Task BR30_BR33_the_daily_reading_finds_the_decision_about_a_correction()
    {
        var ids = 100L;
        var sef = new FakeSef(_ => Accepted(Interlocked.Increment(ref ids)));
        var clock = new MovingTimeProvider(DateTimeOffset.UtcNow.AddSeconds(30));
        await using var host = Host(sef, clock);
        var sale = await SellAsync(host, "Accepted", clock: clock);
        var memo = await CreditOkAsync(sale, 3m);
        await AttemptAsync(host, clock);
        var sent = await CorrectionAsync(sale, memo);
        var key = $"key-{sale.Company.Tenant}";
        sef.Changes = (apiKey, _) => apiKey == key ? Changes((sent.SalesInvoiceId!.Value, "Approved")) : Changes();

        clock.Now = Morning(clock, 1);
        await AttemptAsync(host, clock);

        (await CorrectionAsync(sale, memo)).Status.ShouldBe("Accepted");
        await FinishAsync(sale.Company);
    }

    [Fact]
    public async Task The_list_shows_invoices_and_corrections_with_their_kind()
    {
        var sef = new FakeSef(_ => Accepted(1));
        await using var host = Host(sef);
        var sale = await SellAsync(host, "Sent");
        var memo = await CreditOkAsync(sale, 10m);
        await AttemptAsync(host);

        var page = await sale.Finance.GetFromJsonAsync<JsonElement>(ListUrl, Ct);

        page.GetProperty("eInvoices").EnumerateArray()
            .Select(e => (e.GetProperty("kind").GetString(), e.GetProperty("creditMemoId").ValueKind == JsonValueKind.Null ? (Guid?)null : e.GetProperty("creditMemoId").GetGuid(), e.GetProperty("invoiceId").GetGuid()))
            .ShouldBe([("Cancellation", memo, sale.InvoiceId), ("Invoice", null, sale.InvoiceId)]);
    }

    /// <summary>Neither another tenant's, nor an invoice's submission under the address of a credit memo and the other way round.</summary>
    [Fact]
    public async Task BR13_BR33_a_correction_is_found_only_by_its_tenant_and_under_its_own_address()
    {
        var sef = new FakeSef(_ => Accepted(1));
        await using var host = Host(sef);
        var sale = await SellAsync(host, "Accepted");
        var memo = await CreditOkAsync(sale, 3m);
        using var stranger = api.CreateClientFor(Guid.NewGuid(), "Admin");
        var addresses = new[] { (stranger, MemoUrl(memo)), (sale.Finance, MemoUrl(sale.InvoiceId)), (sale.Finance, $"/api/invoicing/invoices/{memo}/e-invoice") };

        foreach (var (client, url) in addresses)
        {
            (await client.GetAsync(url, Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
            foreach (var action in new[] { "submit", "confirm-not-received", "check-status", "settle" })
            {
                (await client.PostAsync($"{url}/{action}", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound, $"{url}/{action}");
            }
        }

        await FinishAsync(sale.Company);
    }

    private static string MemoUrl(Guid creditMemoId) => $"/api/invoicing/credit-memos/{creditMemoId}/e-invoice";

    private static Task<HttpResponseMessage> SettleAsync(Sale sale, Guid creditMemoId) => sale.Finance.PostAsync($"{MemoUrl(creditMemoId)}/settle", null, Ct);

    private static async Task<Correction> CorrectionAsync(Sale sale, Guid creditMemoId) =>
        (await sale.Finance.GetFromJsonAsync<Correction>(MemoUrl(creditMemoId), Ct))!;

    private Task SetCorrectionAsync(Company company, Guid invoiceId, string status) =>
        ExecuteAsync(
            $"UPDATE invoicing.e_invoice_submissions SET status = '{status}' WHERE tenant_id = @tenant AND invoice_id = @value AND credit_memo_id IS NOT NULL", company, invoiceId);

    private static async Task DecideAsync(SimulatorFactory simulator, long salesInvoiceId, string decision)
    {
        using var control = simulator.CreateClient();
        (await control.PostAsync($"/simulator/invoices/{salesInvoiceId}/{decision}", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    /// <summary>An invoice for 10 pieces that SEF has. The simulator learns of a decision too, because it takes a correction only of an accepted invoice.</summary>
    private async Task<Sale> SellAsync(
        Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> host, string status, SimulatorFactory? simulator = null, TimeProvider? clock = null)
    {
        var (company, pib) = await CreateSellerAsync();
        await EnterKeyAsync(company);
        var finance = api.CreateClientFor(company.Tenant, "Finance");
        var order = await _invoices.ShippedOrderAsync(company, (await _invoices.CreateItemAsync(company, "BOLT", 100m, "Standard"), 10m));
        var posted = await InvoiceAsync(finance, order, null, (order.Lines[0].Id, 10m));
        posted.StatusCode.ShouldBe(HttpStatusCode.Created);
        var invoiceId = (await posted.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetGuid();
        await (clock is null ? AttemptAsync(host) : AttemptAsync(host, clock));
        var sent = await ReadAsync(company, invoiceId);
        sent.Status.ShouldBe("Sent");
        if (status != "Sent")
        {
            if (simulator is not null)
            {
                await DecideAsync(simulator, sent.SalesInvoiceId!.Value, status == "Accepted" ? "approve" : "reject");
            }

            await ExecuteAsync($"UPDATE invoicing.e_invoice_submissions SET status = '{status}' WHERE tenant_id = @tenant AND id = @value", company, invoiceId);
        }

        return new Sale(company, pib, invoiceId, order.Id, finance);
    }

    private static object Pieces(decimal quantity) => new { invoiceLineNo = 1, quantity };

    private Task<HttpResponseMessage> CreditAsync(Sale sale, decimal quantity) => CreditAsync(sale.Company, sale.Finance, sale.InvoiceId, sale.OrderId, Pieces(quantity));

    private async Task<Guid> CreditOkAsync(Sale sale, decimal quantity)
    {
        var response = await CreditAsync(sale, quantity);
        response.StatusCode.ShouldBe(HttpStatusCode.Created);
        return (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetGuid();
    }

    private async Task<HttpResponseMessage> CreditAsync(Company company, HttpClient client, Guid invoiceId, Guid orderId, params object[] lines)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, $"/api/invoicing/invoices/{invoiceId}/credit-memos") { Content = JsonContent.Create(new { reason = "Returned", lines }) };
        request.Headers.IfMatch.Add(new EntityTagHeaderValue((await _orders.ReadOrderAsync(company, orderId)).ETag));
        return await client.SendAsync(request, Ct);
    }
}
