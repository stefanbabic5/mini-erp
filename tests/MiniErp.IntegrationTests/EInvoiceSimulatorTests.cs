using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Npgsql;
using Shouldly;

namespace MiniErp.IntegrationTests;

/// <summary>
/// The simulator that stands in for SEF (ADR-0020). It is what later proves that mini-erp loses and
/// duplicates no e-invoice, so its own promises are tested first.
/// </summary>
public class EInvoiceSimulatorTests(ApiFactory api)
{
    private const string SubmitPath = "/api/publicApi/sales-invoice/ubl";

    private readonly string _apiKey = Guid.NewGuid().ToString();
    private readonly string _sellerPib = NewPib();
    private readonly MovingClock _clock = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_received_invoice_gets_an_id_and_the_status_Sent()
    {
        using var simulator = Simulator();
        using var client = Client(simulator);

        var response = await SubmitAsync(client, "r-1", Ubl("INV-1"));

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        var id = body.GetProperty("SalesInvoiceId").GetInt64();
        // As in SEF, the invoice has another id on the buyer's side; only the sales id finds it here.
        body.GetProperty("InvoiceId").GetInt64().ShouldNotBe(id);
        body.GetProperty("PurchaseInvoiceId").GetInt64().ShouldBe(body.GetProperty("InvoiceId").GetInt64());
        (await StatusAsync(client, id)).ShouldBe("Sent");
    }

    [Fact]
    public async Task The_same_request_id_gets_the_same_answer_also_after_a_restart()
    {
        long first;
        using (var simulator = Simulator())
        using (var client = Client(simulator))
        {
            first = await SubmitOkAsync(client, "r-1", Ubl("INV-1"));
            (await SubmitOkAsync(client, "r-1", Ubl("INV-1"))).ShouldBe(first);
        }

        using var restarted = Simulator();
        using var clientAfter = Client(restarted);
        (await SubmitOkAsync(clientAfter, "r-1", Ubl("INV-1"))).ShouldBe(first);
        (await InvoicesAsync(clientAfter, "INV-1")).Count.ShouldBe(1);
    }

    [Fact]
    public async Task Parallel_requests_with_one_request_id_make_one_invoice()
    {
        using var simulator = Simulator();
        using var client = Client(simulator);

        var ids = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => SubmitOkAsync(client, "r-1", Ubl("INV-1"))));

        ids.Distinct().Count().ShouldBe(1);
        (await InvoicesAsync(client, "INV-1")).Count.ShouldBe(1);
    }

    [Fact]
    public async Task An_invoice_number_sent_again_with_a_new_request_id_is_refused()
    {
        using var simulator = Simulator();
        using var client = Client(simulator);
        await SubmitOkAsync(client, "r-1", Ubl("INV-1"));

        await ShouldBeRefusedAsync(await SubmitAsync(client, "r-2", Ubl("INV-1")), "SimulatorDuplicateInvoiceNumber");

        // Another company may use both the number and the request id.
        using var other = simulator.CreateClient();
        other.DefaultRequestHeaders.Add("ApiKey", Guid.NewGuid().ToString());
        await SubmitOkAsync(other, "r-1", Ubl("INV-1", sellerPib: NewPib()));
    }

    [Fact]
    public async Task An_invoice_is_not_shown_to_another_api_key()
    {
        using var simulator = Simulator();
        using var client = Client(simulator);
        var id = await SubmitOkAsync(client, "r-1", Ubl("INV-1"));
        using var other = simulator.CreateClient();
        other.DefaultRequestHeaders.Add("ApiKey", Guid.NewGuid().ToString());

        (await other.GetAsync($"/api/publicApi/sales-invoice?invoiceId={id}", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task A_request_without_an_api_key_is_refused()
    {
        using var simulator = Simulator();
        using var client = simulator.CreateClient();

        (await SubmitAsync(client, "r-1", Ubl("INV-1"))).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await client.GetAsync("/api/publicApi/sales-invoice?invoiceId=1", Ct)).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Theory]
    [InlineData("")]
    [InlineData("%20")]
    [InlineData("a%00b")]
    [InlineData(null)]
    public async Task A_request_id_is_mandatory_and_readable(string? requestId)
    {
        using var simulator = Simulator();
        using var client = Client(simulator);

        await ShouldBeRefusedAsync(await SubmitAsync(client, requestId ?? new string('1', 101), Ubl("INV-1")), "SimulatorInvalidRequestId");
    }

    [Theory]
    [InlineData("<cbc:ID>INV-1</cbc:ID>", "", "SimulatorInvalidInvoice")]
    [InlineData("<cbc:IssueDate>2026-12-28</cbc:IssueDate>", "<cbc:IssueDate>28.12.2026</cbc:IssueDate>", "SimulatorInvalidInvoice")]
    [InlineData("<cbc:InvoiceTypeCode>380</cbc:InvoiceTypeCode>", "<cbc:InvoiceTypeCode>381</cbc:InvoiceTypeCode>", "SimulatorInvalidInvoice")]
    [InlineData("<cbc:DocumentCurrencyCode>RSD</cbc:DocumentCurrencyCode>", "", "SimulatorInvalidInvoice")]
    [InlineData("<cbc:EndpointID schemeID=\"9948\">100000001</cbc:EndpointID>", "", "SimulatorInvalidInvoice")]
    [InlineData("schemeID=\"9948\">100000001", "schemeID=\"0088\">100000001", "SimulatorInvalidInvoice")]
    [InlineData("100000001", "10000000", "SimulatorInvalidInvoice")]
    [InlineData(">120.00</cbc:PayableAmount>", ">120,00</cbc:PayableAmount>", "SimulatorInvalidInvoice")]
    [InlineData("<cac:InvoiceLine><cbc:ID>1</cbc:ID></cac:InvoiceLine>", "", "SimulatorInvalidInvoice")]
    [InlineData("<cbc:ActualDeliveryDate>2026-12-27</cbc:ActualDeliveryDate>", "", "InvoiceDeliveryDateMissing")]
    [InlineData("<cbc:ActualDeliveryDate>2026-12-27</cbc:ActualDeliveryDate>", "<cbc:ActualDeliveryDate>2026-12-29</cbc:ActualDeliveryDate>", "SimulatorInvalidInvoice")]
    [InlineData("</Invoice>", "", "SimulatorInvalidXml")]
    [InlineData("<Invoice ", "<!DOCTYPE Invoice [<!ENTITY x \"y\">]><Invoice ", "SimulatorInvalidXml")]
    public async Task An_invoice_without_a_basic_field_is_refused(string part, string replacement, string code)
    {
        using var simulator = Simulator();
        using var client = Client(simulator);
        var ubl = Ubl("INV-1");
        ubl.ShouldContain(part);

        await ShouldBeRefusedAsync(await SubmitAsync(client, "r-1", ubl.Replace(part, replacement, StringComparison.Ordinal)), code);

        // Nothing was saved: the corrected invoice is accepted, also under the same request id.
        await SubmitOkAsync(client, "r-1", ubl);
    }

    [Theory]
    [InlineData(0, "Approved")]
    [InlineData(1, "Rejected")]
    public async Task The_simulated_buyer_decides_after_the_delay(double rejectionRate, string expected)
    {
        using var simulator = Simulator(("RejectionRate", $"{rejectionRate}"), ("DecisionDelaySeconds", "10"));
        using var client = Client(simulator);
        var id = await SubmitOkAsync(client, "r-1", Ubl("INV-1"));

        _clock.Now = _clock.Now.AddSeconds(9);
        (await StatusAsync(client, id)).ShouldBe("Sent");
        _clock.Now = _clock.Now.AddSeconds(1);
        (await StatusAsync(client, id)).ShouldBe(expected);

        // The decision is final: a restart with other settings does not change it.
        using var restarted = Simulator(("RejectionRate", $"{1 - rejectionRate}"));
        using var clientAfter = Client(restarted);
        (await StatusAsync(clientAfter, id)).ShouldBe(expected);
    }

    [Theory]
    [InlineData("approve", 1, "Approved")]
    [InlineData("reject", 0, "Rejected")]
    public async Task A_decision_by_hand_comes_before_the_simulated_one_and_is_final(string action, double rejectionRate, string expected)
    {
        using var simulator = Simulator(("RejectionRate", $"{rejectionRate}"), ("DecisionDelaySeconds", "10"));
        using var client = Client(simulator);
        var id = await SubmitOkAsync(client, "r-1", Ubl("INV-1"));

        (await client.PostAsync($"/simulator/invoices/{id}/{action}", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);

        (await StatusAsync(client, id)).ShouldBe(expected);
        _clock.Now = _clock.Now.AddMinutes(1);
        (await StatusAsync(client, id)).ShouldBe(expected);
        foreach (var next in new[] { "approve", "reject" })
        {
            (await client.PostAsync($"/simulator/invoices/{id}/{next}", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.Conflict);
        }
    }

    [Fact]
    public async Task A_decision_by_hand_after_the_simulated_one_is_refused()
    {
        using var simulator = Simulator(("RejectionRate", "0"), ("DecisionDelaySeconds", "0"));
        using var client = Client(simulator);
        var id = await SubmitOkAsync(client, "r-1", Ubl("INV-1"));

        (await client.PostAsync($"/simulator/invoices/{id}/reject", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.Conflict);

        (await StatusAsync(client, id)).ShouldBe("Approved");
        (await client.PostAsync("/simulator/invoices/0/reject", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task The_changes_of_a_past_day_are_listed_for_the_key_that_sent_the_invoice()
    {
        _clock.Now = new DateTimeOffset(2026, 12, 10, 23, 30, 0, TimeSpan.Zero); // half past midnight on the 11th in Belgrade
        using var simulator = Simulator(("DecisionDelaySeconds", "86400"), ("RejectionRate", "1"));
        using var client = Client(simulator);
        var id = await SubmitOkAsync(client, "r-1", Ubl("INV-1"));

        await ShouldBeRefusedAsync(await ChangesAsync(client, "2026-12-11"), "SimulatorInvalidDate"); // today
        await ShouldBeRefusedAsync(await ChangesAsync(client, ""), "SimulatorInvalidDate");
        _clock.Now = _clock.Now.AddDays(2);

        (await ListAsync("2026-12-10")).ShouldBeEmpty();
        (await ListAsync("2026-12-11")).ShouldBe([(id, "Sent", null)]);
        (await ListAsync("2026-12-12")).ShouldBe([(id, "Rejected", "The simulated buyer rejected the invoice.")]);
        using var stranger = simulator.CreateClient();
        stranger.DefaultRequestHeaders.Add("ApiKey", "another key");
        (await (await ChangesAsync(stranger, "2026-12-12")).Content.ReadFromJsonAsync<List<JsonElement>>(Ct))!.ShouldBeEmpty();
        _clock.Now = _clock.Now.AddDays(40);
        (await ListAsync("2026-12-12")).ShouldBeEmpty("SEF keeps the changes for a month");

        async Task<List<(long, string?, string?)>> ListAsync(string date) =>
            (await (await ChangesAsync(client, date)).Content.ReadFromJsonAsync<List<JsonElement>>(Ct))!
                .Select(change => (change.GetProperty("SalesInvoiceId").GetInt64(), change.GetProperty("NewInvoiceStatus").GetString(), change.GetProperty("Comment").GetString()))
                .ToList();
    }

    private static Task<HttpResponseMessage> ChangesAsync(HttpClient client, string date) =>
        client.PostAsync($"/api/publicApi/sales-invoice/changes?date={date}", null, Ct);

    [Theory]
    [InlineData(null, "Sent")]
    [InlineData("approve", "Approved")]
    [InlineData("reject", "Rejected")]
    public async Task A_sent_approved_or_rejected_invoice_is_cancelled_once_and_for_good(string? decision, string status)
    {
        using var simulator = Simulator(("DecisionDelaySeconds", "600"));
        using var client = Client(simulator);
        var id = await SubmitOkAsync(client, "r-1", Ubl("INV-1"));
        if (decision is not null)
        {
            (await client.PostAsync($"/simulator/invoices/{id}/{decision}", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        }

        (await StatusAsync(client, id)).ShouldBe(status);
        await ShouldBeRefusedAsync(await CancelAsync(client, id, " "), "StornoCommentNotDefined");
        await ShouldBeRefusedAsync(await CancelAsync(client, 0, "Wrong"), "SalesInvoiceNotFound");

        var response = await CancelAsync(client, id, "Wrong");

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("Status").GetString().ShouldBe("Storno");
        await ShouldBeRefusedAsync(await CancelAsync(client, id, "Wrong"), "InvoiceCannotBeStornoCancelled");
        (await client.PostAsync($"/simulator/invoices/{id}/approve", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.Conflict);
        _clock.Now = _clock.Now.AddHours(1); // the buyer does not decide any more
        (await StatusAsync(client, id)).ShouldBe("Storno");
        using var stranger = simulator.CreateClient();
        stranger.DefaultRequestHeaders.Add("ApiKey", "another key");
        await ShouldBeRefusedAsync(await CancelAsync(stranger, id, "Wrong"), "SalesInvoiceNotFound");
    }

    [Fact]
    public async Task A_cancellation_is_among_the_changes_of_its_day_and_ends_them()
    {
        _clock.Now = new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);
        using var simulator = Simulator(("DecisionDelaySeconds", "3600"));
        using var client = Client(simulator);
        var id = await SubmitOkAsync(client, "r-1", Ubl("INV-1"));
        _clock.Now = _clock.Now.AddMinutes(30);
        (await CancelAsync(client, id, "Wrong")).StatusCode.ShouldBe(HttpStatusCode.OK);
        _clock.Now = _clock.Now.AddDays(1);

        var changes = (await (await ChangesAsync(client, "2026-12-10")).Content.ReadFromJsonAsync<List<JsonElement>>(Ct))!;

        changes.Select(change => change.GetProperty("NewInvoiceStatus").GetString()).ShouldBe(["Sent", "Storno"]);
        changes.Select(change => change.GetProperty("EventId").GetInt64()).Distinct().Count().ShouldBe(2);
    }

    [Fact]
    public async Task A_credit_note_is_received_for_an_approved_invoice_of_the_same_seller()
    {
        using var simulator = Simulator();
        using var client = Client(simulator);
        await ShouldBeRefusedAsync(await SubmitAsync(client, "c-1", CreditNote("CM-1", "INV-1")), "UBLSourceInvoiceNotFound");
        var invoice = await SubmitOkAsync(client, "r-1", Ubl("INV-1"));
        await ShouldBeRefusedAsync(await SubmitAsync(client, "c-1", CreditNote("CM-1", "INV-1")), "UBLSourceInvoiceNotApproved");
        (await client.PostAsync($"/simulator/invoices/{invoice}/approve", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);

        var id = await SubmitOkAsync(client, "c-1", CreditNote("CM-1", "INV-1"));

        (await SubmitOkAsync(client, "c-1", CreditNote("CM-1", "INV-1"))).ShouldBe(id);
        await ShouldBeRefusedAsync(await SubmitAsync(client, "c-1", CreditNote("CM-1", "INV-2")), "SimulatorRequestIdReused");
        (await InvoicesAsync(client, "CM-1")).ShouldHaveSingleItem().GetProperty("sourceNumber").GetString().ShouldBe("INV-1");
        await ShouldBeRefusedAsync(await CancelAsync(client, invoice, "Wrong"), "AllAttachedInvoicesToThisInvoiceMustBeCancelledFirst");
        (await CancelAsync(client, id, "Wrong")).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await CancelAsync(client, invoice, "Wrong")).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await SubmitOkAsync(client, "c-1", CreditNote("CM-1", "INV-1"))).ShouldBe(id, "a repeated request gets the first answer, whatever happened since");
    }

    [Fact]
    public async Task A_credit_note_without_its_invoice_is_refused()
    {
        using var simulator = Simulator();
        using var client = Client(simulator);
        var ubl = CreditNote("CM-1", "INV-1").Replace("<cbc:ID>INV-1</cbc:ID>", "", StringComparison.Ordinal);

        await ShouldBeRefusedAsync(await SubmitAsync(client, "c-1", ubl), "UBLMandatoryInvoiceDocumentReference");
    }

    private static Task<HttpResponseMessage> CancelAsync(HttpClient client, long invoiceId, string stornoComment) =>
        client.PostAsJsonAsync("/api/publicApi/sales-invoice/storno", new { invoiceId, stornoNumber = "CM-1", stornoComment }, Ct);

    /// <summary>The same document as a credit note for an invoice.</summary>
    private string CreditNote(string number, string invoiceNumber) =>
        Ubl(number)
            .Replace("schema:xsd:Invoice-2", "schema:xsd:CreditNote-2", StringComparison.Ordinal)
            .Replace("<Invoice ", "<CreditNote ", StringComparison.Ordinal)
            .Replace("</Invoice>", "</CreditNote>", StringComparison.Ordinal)
            .Replace("<cbc:InvoiceTypeCode>380</cbc:InvoiceTypeCode>", "<cbc:CreditNoteTypeCode>381</cbc:CreditNoteTypeCode>", StringComparison.Ordinal)
            .Replace("InvoiceLine>", "CreditNoteLine>", StringComparison.Ordinal)
            .Replace("</cbc:DocumentCurrencyCode>",
                $"</cbc:DocumentCurrencyCode><cac:BillingReference><cac:InvoiceDocumentReference><cbc:ID>{invoiceNumber}</cbc:ID></cac:InvoiceDocumentReference></cac:BillingReference>",
                StringComparison.Ordinal);

    [Fact]
    public async Task A_failure_happens_before_the_invoice_is_received()
    {
        using var simulator = Simulator(("FailureRate", "1"));
        using var client = Client(simulator);

        (await SubmitAsync(client, "r-1", Ubl("INV-1"))).StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
        (await client.GetAsync("/api/publicApi/sales-invoice?invoiceId=1", Ct)).StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);

        // The simulator's own endpoints never fail on purpose, or the failures could not be switched off.
        (await InvoicesAsync(client, "INV-1")).ShouldBeEmpty();
    }

    [Fact]
    public async Task A_lost_response_leaves_the_invoice_received_and_the_repeated_request_finds_it()
    {
        using var simulator = Simulator(("LostResponseRate", "1"));
        using var client = Client(simulator);

        var lost = await Record.ExceptionAsync(() => SubmitAsync(client, "r-1", Ubl("INV-1")));

        (lost is HttpRequestException or OperationCanceledException).ShouldBeTrue($"no response may arrive, but got {lost}");
        var received = (await InvoicesAsync(client, "INV-1")).ShouldHaveSingleItem();
        await ChangeSettingsAsync(client, new { lostResponseRate = 0 });
        (await SubmitOkAsync(client, "r-1", Ubl("INV-1"))).ShouldBe(received.GetProperty("salesInvoiceId").GetInt64());
        (await InvoicesAsync(client, "INV-1")).Count.ShouldBe(1);
    }

    [Theory]
    [InlineData(0.29, "failure")]
    [InlineData(0.31, "lost")]
    [InlineData(0.49, "lost")]
    [InlineData(0.51, "answer")]
    public async Task The_two_rates_are_shares_of_all_requests(double roll, string expected)
    {
        using var simulator = Simulator(new FixedRandom(roll), ("FailureRate", "0.3"), ("LostResponseRate", "0.2"));
        using var client = Client(simulator);

        HttpResponseMessage? response = null;
        var exception = await Record.ExceptionAsync(async () => response = await SubmitAsync(client, "r-1", Ubl("INV-1")));

        var actual = (exception, response?.StatusCode) switch
        {
            (not null, _) => "lost",
            (null, HttpStatusCode.OK) => "answer",
            (null, HttpStatusCode.ServiceUnavailable) => "failure",
            _ => "something else",
        };
        actual.ShouldBe(expected);
    }

    [Fact]
    public async Task The_latency_delays_every_answer()
    {
        using var simulator = Simulator(("LatencyMilliseconds", "300"));
        using var client = Client(simulator);
        var started = TimeProvider.System.GetTimestamp();

        await SubmitOkAsync(client, "r-1", Ubl("INV-1"));

        // Timers may fire a few milliseconds early.
        TimeProvider.System.GetElapsedTime(started).ShouldBeGreaterThan(TimeSpan.FromMilliseconds(280));
    }

    [Fact]
    public async Task A_sender_that_stops_waiting_has_still_sent_the_invoice()
    {
        using var simulator = Simulator(("LatencyMilliseconds", "60000"));
        using var client = Client(simulator);
        using var impatient = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        var waiting = client.PostAsync($"{SubmitPath}?requestId=r-1", new StringContent(Ubl("INV-1"), Encoding.UTF8, "application/xml"), impatient.Token);
        for (var i = 0; i < 100 && (await InvoicesAsync(client, "INV-1")).Count == 0; i++)
        {
            await Task.Delay(50, Ct);
        }

        waiting.IsCompleted.ShouldBeFalse();
        await impatient.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(() => waiting);
        var received = (await InvoicesAsync(client, "INV-1")).ShouldHaveSingleItem();
        await ChangeSettingsAsync(client, new { latencyMilliseconds = 0 });
        (await SubmitOkAsync(client, "r-1", Ubl("INV-1"))).ShouldBe(received.GetProperty("salesInvoiceId").GetInt64());
    }

    [Fact]
    public async Task Another_invoice_under_a_used_request_id_is_refused()
    {
        using var simulator = Simulator();
        using var client = Client(simulator);
        await SubmitOkAsync(client, "r-1", Ubl("INV-1"));

        await ShouldBeRefusedAsync(await SubmitAsync(client, "r-1", Ubl("INV-2")), "SimulatorRequestIdReused");
        await ShouldBeRefusedAsync(await SubmitAsync(client, "r-1", Ubl("INV-1", sellerPib: NewPib())), "SimulatorRequestIdReused");
        await ShouldBeRefusedAsync(await SubmitAsync(client, "r-1", Ubl("INV-1").Replace("100000001", "100000003", StringComparison.Ordinal)), "SimulatorRequestIdReused");

        await SubmitOkAsync(client, "r-2", Ubl("INV-2"));
    }

    [Fact]
    public async Task Settings_change_while_running_and_only_the_given_ones()
    {
        using var simulator = Simulator(("RejectionRate", "0.4"));
        using var client = Client(simulator);

        var changed = await ChangeSettingsAsync(client, new { failureRate = 1 });

        changed.GetProperty("failureRate").GetDouble().ShouldBe(1);
        changed.GetProperty("rejectionRate").GetDouble().ShouldBe(0.4);
        (await SubmitAsync(client, "r-1", Ubl("INV-1"))).StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
        await ChangeSettingsAsync(client, new { failureRate = 0 });
        await SubmitOkAsync(client, "r-1", Ubl("INV-1"));
    }

    [Theory]
    [InlineData("""{"failureRate":1.1}""")]
    [InlineData("""{"lostResponseRate":-0.1}""")]
    [InlineData("""{"rejectionRate":2}""")]
    [InlineData("""{"failureRate":0.6,"lostResponseRate":0.6}""")]
    [InlineData("""{"latencyMilliseconds":60001}""")]
    [InlineData("""{"decisionDelaySeconds":-1}""")]
    [InlineData("""{"failRate":1}""")] // a typing error must not look like a change
    public async Task Settings_out_of_range_or_unknown_change_nothing(string json)
    {
        using var simulator = Simulator();
        using var client = Client(simulator);
        var before = await client.GetStringAsync("/simulator/settings", Ct);

        var response = await client.PatchAsync("/simulator/settings", new StringContent(json, Encoding.UTF8, "application/json"), Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await client.GetStringAsync("/simulator/settings", Ct)).ShouldBe(before);
    }

    [Theory]
    [InlineData("FailureRate", "1.5")]
    [InlineData("FailureRate", "NaN")]
    public void The_simulator_does_not_start_with_a_setting_out_of_range(string setting, string value)
    {
        using var simulator = Simulator((setting, value));

        Should.Throw<Exception>(() => simulator.CreateClient()).ToString().ShouldContain(setting);
    }

    [Fact]
    public async Task The_simulator_and_mini_erp_cannot_read_each_others_data()
    {
        var simulator = new NpgsqlConnectionStringBuilder(api.SimulatorConnectionString);
        var application = new NpgsqlConnectionStringBuilder(api.ApplicationConnectionString);

        // The application role may not open the simulator's database.
        application.Database = simulator.Database;
        await using var toSimulator = new NpgsqlConnection(application.ConnectionString);
        (await Should.ThrowAsync<PostgresException>(() => toSimulator.OpenAsync(Ct))).SqlState.ShouldBe(PostgresErrorCodes.InsufficientPrivilege);

        // The simulator's role finds nothing it may read in the database of mini-erp.
        simulator.Database = "mini_erp";
        await using var toMiniErp = new NpgsqlConnection(simulator.ConnectionString);
        await toMiniErp.OpenAsync(Ct);
        await using var command = new NpgsqlCommand("SELECT count(*) FROM invoicing.posted_invoices", toMiniErp);
        (await Should.ThrowAsync<PostgresException>(() => command.ExecuteScalarAsync(Ct))).SqlState.ShouldBe(PostgresErrorCodes.InsufficientPrivilege);
    }

    private SimulatorFactory Simulator(params (string Name, string Value)[] settings) => Simulator(Random.Shared, settings);

    /// <summary>A simulator that never fails, answers at once and leaves invoices undecided, except as given.</summary>
    private SimulatorFactory Simulator(Random random, params (string Name, string Value)[] settings) =>
        new(api.SimulatorConnectionString, _clock, random, settings);

    private HttpClient Client(SimulatorFactory simulator)
    {
        var client = simulator.CreateClient();
        client.DefaultRequestHeaders.Add("ApiKey", _apiKey);
        return client;
    }

    private static Task<HttpResponseMessage> SubmitAsync(HttpClient client, string requestId, string ubl) =>
        client.PostAsync($"{SubmitPath}?requestId={requestId}", new StringContent(ubl, Encoding.UTF8, "application/xml"), Ct);

    private static async Task<long> SubmitOkAsync(HttpClient client, string requestId, string ubl)
    {
        var response = await SubmitAsync(client, requestId, ubl);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        return (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("SalesInvoiceId").GetInt64();
    }

    private static async Task ShouldBeRefusedAsync(HttpResponseMessage response, string code)
    {
        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
        body.GetProperty("ErrorCode").GetString().ShouldBe(code);
        body.GetProperty("Message").GetString().ShouldNotBeNullOrWhiteSpace();
    }

    private static async Task<string?> StatusAsync(HttpClient client, long id) =>
        (await client.GetFromJsonAsync<JsonElement>($"/api/publicApi/sales-invoice?invoiceId={id}", Ct)).GetProperty("Status").GetString();

    private async Task<List<JsonElement>> InvoicesAsync(HttpClient client, string number) =>
        [.. (await client.GetFromJsonAsync<List<JsonElement>>($"/simulator/invoices?invoiceNumber={number}&sellerPib={_sellerPib}", Ct))!];

    private static async Task<JsonElement> ChangeSettingsAsync(HttpClient client, object change)
    {
        var response = await client.PatchAsJsonAsync("/simulator/settings", change, Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        return await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
    }

    private static string NewPib() => Random.Shared.Next(200_000_000, 1_000_000_000).ToString(System.Globalization.CultureInfo.InvariantCulture);

    private string Ubl(string number, string? sellerPib = null) => $"""
        <?xml version="1.0" encoding="utf-8"?>
        <Invoice xmlns="urn:oasis:names:specification:ubl:schema:xsd:Invoice-2" xmlns:cac="urn:oasis:names:specification:ubl:schema:xsd:CommonAggregateComponents-2" xmlns:cbc="urn:oasis:names:specification:ubl:schema:xsd:CommonBasicComponents-2">
          <cbc:ID>{number}</cbc:ID>
          <cbc:IssueDate>2026-12-28</cbc:IssueDate>
          <cbc:InvoiceTypeCode>380</cbc:InvoiceTypeCode>
          <cbc:DocumentCurrencyCode>RSD</cbc:DocumentCurrencyCode>
          <cac:AccountingSupplierParty><cac:Party><cbc:EndpointID schemeID="9948">{sellerPib ?? _sellerPib}</cbc:EndpointID></cac:Party></cac:AccountingSupplierParty>
          <cac:AccountingCustomerParty><cac:Party><cbc:EndpointID schemeID="9948">100000001</cbc:EndpointID></cac:Party></cac:AccountingCustomerParty>
          <cac:Delivery><cbc:ActualDeliveryDate>2026-12-27</cbc:ActualDeliveryDate></cac:Delivery>
          <cac:LegalMonetaryTotal><cbc:PayableAmount currencyID="RSD">120.00</cbc:PayableAmount></cac:LegalMonetaryTotal>
          <cac:InvoiceLine><cbc:ID>1</cbc:ID></cac:InvoiceLine>
        </Invoice>
        """;

    private sealed class MovingClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class FixedRandom(double value) : Random
    {
        public override double NextDouble() => value;
    }
}
