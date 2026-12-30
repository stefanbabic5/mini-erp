using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MiniErp.IntegrationTests.Catalog;
using MiniErp.IntegrationTests.Sales;
using MiniErp.Invoicing;
using MiniErp.Platform.Companies;
using MiniErp.Platform.Database;
using MiniErp.Platform.Outbox;
using MiniErp.Platform.Time;
using Npgsql;
using Shouldly;
using static MiniErp.IntegrationTests.Invoicing.InvoiceTestData;
using static MiniErp.IntegrationTests.Sales.SalesOrderTestData;

namespace MiniErp.IntegrationTests.Invoicing;

/// <summary>
/// The submission of posted invoices to SEF (BR-27, ADR-0021): against the simulator (ADR-0020) where the promise of
/// both sides counts, and against <see cref="FakeSef"/> where the test orders an exact answer or reads what was sent.
/// The tests make the attempts themselves, with a clock that they move over the pauses. All tests that make attempts are
/// in this class, so they run one after another and never take each other's messages.
/// </summary>
[Collection(OneAtATime)]
public partial class EInvoiceTests(ApiFactory api) : IAsyncLifetime
{
    /// <summary>For a class that leaves messages about e-invoices and expects that nobody handles them: an attempt here takes those of every tenant.</summary>
    public const string OneAtATime = "messages about e-invoices";

    private const string KeyUrl = "/api/invoicing/e-invoicing-key";
    private const string ListUrl = "/api/invoicing/e-invoices";
    private const string ReadingUrl = "/api/invoicing/e-invoices/status-reading";
    private const string FailedUrl = "/api/platform/outbox/failed";

    private static readonly XNamespace Cac = "urn:oasis:names:specification:ubl:schema:xsd:CommonAggregateComponents-2";
    private static readonly XNamespace Cbc = "urn:oasis:names:specification:ubl:schema:xsd:CommonBasicComponents-2";

    /// <summary>The sellers of this class. Another class leaves a message too, and an attempt here can pick it up.</summary>
    private static readonly ConcurrentDictionary<string, bool> Sellers = new();

    private readonly SalesOrderTestData _orders = new(api);

    private readonly InvoiceTestData _invoices = new(api);

    private sealed record Attempt(Guid RequestId, string RequestedBy, string Outcome, int? HttpStatus, string? ErrorCode, string? Error);

    private sealed record EInvoice(Guid InvoiceId, string InvoiceNo, string Status, long? SalesInvoiceId, string RequestedBy, DateTimeOffset? PausedSince, string? DecisionComment, Attempt[] Attempts);

    private sealed record StatusReading(DateOnly ReadUntil, DateTimeOffset? LastReadAt, string? Error);

    private sealed record Page(EInvoice[] EInvoices, Guid? Next);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>
    /// Takes the messages of earlier tests out of the way. Every company with an API key has one that is due every morning,
    /// and its requests would meet the fake SEF of a test that moves the clock over the night.
    /// </summary>
    public async ValueTask InitializeAsync()
    {
        await using var owner = NpgsqlDataSource.Create(api.OwnerConnectionString);
        await using var command = owner.CreateCommand("UPDATE platform.outbox_messages SET processed_at = now() WHERE type LIKE 'invoicing.%' AND processed_at IS NULL");
        await command.ExecuteNonQueryAsync(Ct);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task The_api_key_is_entered_by_an_admin_saved_encrypted_and_never_returned()
    {
        const string Secret = "023a658c-1d0c-44c7-9323-b3037bc56056";
        var tenant = Guid.NewGuid();
        using var admin = api.CreateClientFor(tenant, "Admin");
        (await admin.GetAsync(KeyUrl, Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);

        var entered = await admin.PutAsJsonAsync(KeyUrl, new { apiKey = $" {Secret} " }, Ct);

        entered.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await entered.Content.ReadAsStringAsync(Ct)).ShouldNotContain("023a658c");
        var read = await admin.GetAsync(KeyUrl, Ct);
        read.Headers.ETag.ShouldBe(entered.Headers.ETag);
        (await read.Content.ReadAsStringAsync(Ct)).ShouldNotContain("023a658c");
        (await EncryptedKeyAsync(tenant)).ShouldNotContain("023a658c");

        (await admin.PutAsJsonAsync(KeyUrl, new { apiKey = "new" }, Ct)).StatusCode.ShouldBe(HttpStatusCode.PreconditionRequired);
        (await SendAsync(admin, HttpMethod.Put, KeyUrl, entered.Headers.ETag!.Tag, new { apiKey = "new" })).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await SendAsync(admin, HttpMethod.Put, KeyUrl, entered.Headers.ETag!.Tag, new { apiKey = "late" })).StatusCode.ShouldBe(HttpStatusCode.PreconditionFailed);
        foreach (var role in new[] { "Finance", "Sales", "Warehouse" })
        {
            using var other = api.CreateClientFor(tenant, role);
            (await other.GetAsync(KeyUrl, Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
            (await other.PutAsJsonAsync(KeyUrl, new { apiKey = "x" }, Ct)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData(" ")]
    [InlineData("two words")]
    [InlineData("line\nbreak")]
    [InlineData("ključ")]
    [InlineData("12345678901234567890123456789012345678901234567890123456789012345678901234567890123456789012345678901")]
    public async Task An_api_key_that_cannot_be_a_header_answers_400(string? apiKey)
    {
        using var admin = api.CreateClientFor(Guid.NewGuid(), "Admin");

        var response = await admin.PutAsJsonAsync(KeyUrl, new { apiKey }, Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("errors").TryGetProperty("apiKey", out _).ShouldBeTrue();
    }

    [Fact]
    public async Task BR27_a_posted_invoice_is_sent_in_the_background_and_keeps_the_id_from_SEF()
    {
        using var simulator = Simulator();
        await using var host = Host(simulator.Server.CreateHandler());
        var (company, seller) = await CreateSellerAsync();
        await EnterKeyAsync(company);
        var invoice = await PostAsync(company);
        (await ReadAsync(company, invoice)).ShouldSatisfyAllConditions(e => e.Status.ShouldBe("Pending"), e => e.Attempts.ShouldBeEmpty());

        await AttemptAsync(host);

        var sent = await ReadAsync(company, invoice);
        var received = (await ReceivedAsync(simulator, seller)).ShouldHaveSingleItem();
        sent.Status.ShouldBe("Sent");
        sent.SalesInvoiceId.ShouldBe(received.GetProperty("salesInvoiceId").GetInt64());
        received.GetProperty("invoiceNumber").GetString().ShouldBe(sent.InvoiceNo);
        var attempt = sent.Attempts.ShouldHaveSingleItem();
        (attempt.Outcome, attempt.HttpStatus, attempt.Error, attempt.RequestedBy).ShouldBe(("Sent", 200, null, sent.RequestedBy));
        sent.RequestedBy.ShouldNotBeNullOrEmpty();
    }

    [Fact]
    public async Task BR27_an_invoice_is_posted_without_an_api_key_and_waits_until_someone_starts_it()
    {
        using var simulator = Simulator();
        await using var host = Host(simulator.Server.CreateHandler());
        var (company, seller) = await CreateSellerAsync();
        var invoice = await PostAsync(company);
        using var finance = api.CreateClientFor(company.Tenant, "Finance");

        (await ReadAsync(company, invoice)).Status.ShouldBe("WaitingForApiKey");
        await ShouldBeConflictAsync(await SubmitAsync(finance, invoice), "invoicing.e_invoicing_key_missing");
        await EnterKeyAsync(company);
        await AttemptAsync(host);
        (await ReadAsync(company, invoice)).Status.ShouldBe("WaitingForApiKey", "entering the key sends nothing by itself");

        (await SubmitAsync(finance, invoice)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        await ShouldBeConflictAsync(await SubmitAsync(finance, invoice), "invoicing.e_invoice_not_waiting");
        await AttemptAsync(host);

        (await ReadAsync(company, invoice)).Status.ShouldBe("Sent");
        (await ReceivedAsync(simulator, seller)).Count.ShouldBe(1);
        await ShouldBeConflictAsync(await SubmitAsync(finance, invoice), "invoicing.e_invoice_not_waiting");
    }

    /// <summary>The case that makes duplicates: SEF took the invoice, and its answer never arrived.</summary>
    [Fact]
    public async Task BR27_an_invoice_whose_answer_was_lost_is_repeated_and_SEF_has_it_once()
    {
        using var simulator = Simulator(("LostResponseRate", "1"));
        await using var host = Host(simulator.Server.CreateHandler());
        var (company, seller) = await CreateSellerAsync();
        await EnterKeyAsync(company);
        var invoice = await PostAsync(company);

        await AttemptAsync(host);
        (await ReadAsync(company, invoice)).Status.ShouldBe("Pending");
        var received = (await ReceivedAsync(simulator, seller)).ShouldHaveSingleItem();

        using var control = simulator.CreateClient();
        (await control.PatchAsJsonAsync("/simulator/settings", new { lostResponseRate = 0 }, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        await AttemptAsync(host, after: TimeSpan.FromMinutes(1));

        var sent = await ReadAsync(company, invoice);
        (sent.Status, sent.SalesInvoiceId).ShouldBe(("Sent", received.GetProperty("salesInvoiceId").GetInt64()));
        sent.Attempts.Select(attempt => attempt.Outcome).ShouldBe(["NoAnswer", "Sent"]);
        sent.Attempts.Select(attempt => attempt.RequestId).Distinct().ShouldHaveSingleItem();
        (await ReceivedAsync(simulator, seller)).Count.ShouldBe(1);
    }

    [Fact]
    public async Task BR27_a_refused_invoice_is_not_repeated_and_a_new_start_has_a_new_request_id()
    {
        var sef = new FakeSef(_ => Json(HttpStatusCode.BadRequest, """{"Message":"No\u0000 date.","ErrorCode":"InvoiceDeliveryDateMissing"}"""));
        await using var host = Host(sef);
        var (company, _) = await CreateSellerAsync();
        await EnterKeyAsync(company);
        var invoice = await PostAsync(company);

        await AttemptAsync(host);
        await AttemptAsync(host, after: TimeSpan.FromHours(1));

        var refused = await ReadAsync(company, invoice);
        refused.Status.ShouldBe("Refused");
        var attempt = refused.Attempts.ShouldHaveSingleItem();
        (attempt.Outcome, attempt.HttpStatus, attempt.ErrorCode, attempt.Error).ShouldBe(("Refused", 400, "InvoiceDeliveryDateMissing", "No  date."));

        sef.Answer = _ => Accepted(7);
        using var finance = api.CreateClientFor(company.Tenant, "Finance");
        (await SubmitAsync(finance, invoice)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        await AttemptAsync(host);

        var sent = await ReadAsync(company, invoice);
        (sent.Status, sent.SalesInvoiceId).ShouldBe(("Sent", 7));
        sent.Attempts.Select(a => a.RequestId).Distinct().Count().ShouldBe(2);
        sef.RequestIds.ShouldBe(sent.Attempts.Select(a => a.RequestId));
    }

    /// <summary>The refusal is about the second request. SEF may have the invoice from the first, so a new request id could send it twice.</summary>
    [Theory]
    [InlineData(400)]
    [InlineData(401)]
    [InlineData(404)]
    public async Task BR27_a_refusal_after_a_lost_answer_does_not_give_a_new_request_id(int status)
    {
        var sef = new FakeSef(_ => throw new HttpRequestException("Cut."));
        await using var host = Host(sef);
        var (company, _) = await CreateSellerAsync();
        await EnterKeyAsync(company);
        var invoice = await PostAsync(company);
        await AttemptAsync(host);
        sef.Answer = _ => Json((HttpStatusCode)status, "{}");
        await AttemptAsync(host, after: TimeSpan.FromMinutes(1));

        var after = await ReadAsync(company, invoice);
        (after.Status, after.Attempts[^1].Outcome).ShouldBe(("Unanswered", "Refused"));

        sef.Answer = _ => Accepted(3);
        using var finance = api.CreateClientFor(company.Tenant, "Finance");
        (await SubmitAsync(finance, invoice)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        await AttemptAsync(host);
        (await ReadAsync(company, invoice)).Status.ShouldBe("Sent");
        sef.RequestIds.Count.ShouldBe(3);
        sef.RequestIds.Distinct().ShouldHaveSingleItem();
    }

    /// <summary>The simulator, and maybe SEF, knows a request id only together with the API key.</summary>
    [Fact]
    public async Task BR27_an_api_key_replaced_after_a_lost_answer_does_not_send_the_invoice_twice()
    {
        using var simulator = Simulator(("LostResponseRate", "1"));
        await using var host = Host(simulator.Server.CreateHandler());
        var (company, seller) = await CreateSellerAsync();
        await EnterKeyAsync(company);
        var invoice = await PostAsync(company);
        await AttemptAsync(host);
        using var control = simulator.CreateClient();
        (await control.PatchAsJsonAsync("/simulator/settings", new { lostResponseRate = 0 }, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        using var admin = api.CreateClientFor(company.Tenant, "Admin");
        await ChangeAsync(admin, KeyUrl, new { apiKey = "new" });

        await AttemptAsync(host, after: TimeSpan.FromMinutes(1));

        var after = await ReadAsync(company, invoice);
        (after.Status, after.Attempts[^1].ErrorCode).ShouldBe(("Unanswered", "SimulatorDuplicateInvoiceNumber"));
        (await ReceivedAsync(simulator, seller)).Count.ShouldBe(1);
    }

    /// <summary>An attempt cut off by a crash leaves no row, so the submission itself has to know that a request may have left.</summary>
    [Fact]
    public async Task BR27_that_a_request_may_have_arrived_is_saved_before_it_is_sent()
    {
        var savedBefore = false;
        var (company, _) = await CreateSellerAsync();
        await EnterKeyAsync(company);
        var invoice = await PostAsync(company);
        await using var owner = NpgsqlDataSource.Create(api.OwnerConnectionString);
        var sef = new FakeSef(_ =>
        {
            using var command = owner.CreateCommand("SELECT request_may_have_arrived FROM invoicing.e_invoice_submissions WHERE invoice_id = @id");
            command.Parameters.AddWithValue("id", invoice);
            savedBefore = (bool)command.ExecuteScalar()!;
            return Accepted(1);
        });
        await using var host = Host(sef);

        await AttemptAsync(host);

        savedBefore.ShouldBeTrue();
        (await ReadAsync(company, invoice)).Status.ShouldBe("Sent");
    }

    [Fact]
    public async Task BR27_an_account_entered_after_the_posting_is_on_the_invoice_when_it_is_started_again()
    {
        var sef = new FakeSef(_ => Json(HttpStatusCode.BadRequest, """{"ErrorCode":"UBLPayeeFinancialAccountIdNotDefined"}"""));
        await using var host = Host(sef);
        var (company, _) = await CreateSellerAsync();
        await EnterKeyAsync(company);
        var invoice = await PostAsync(company);
        await AttemptAsync(host);
        using var admin = api.CreateClientFor(company.Tenant, "Admin");
        (await admin.PostAsJsonAsync(BankAccountTests.Url, new { bankName = "Bank", accountNo = BankAccountTests.First }, Ct)).StatusCode.ShouldBe(HttpStatusCode.Created);

        sef.Answer = _ => Accepted(1);
        (await SubmitAsync(admin, invoice)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        await AttemptAsync(host);

        sef.Documents.Select(ubl => Texts(ubl, "PaymentMeans/PayeeFinancialAccount/ID").Single()).ShouldBe(["", BankAccountTests.First]);
    }

    [Fact]
    public async Task BR27_an_account_entered_after_a_lost_answer_does_not_change_the_repeated_document()
    {
        var sef = new FakeSef(_ => throw new HttpRequestException("Cut."));
        await using var host = Host(sef);
        var (company, _) = await CreateSellerAsync();
        await EnterKeyAsync(company);
        var invoice = await PostAsync(company);
        await AttemptAsync(host, maxAttempts: 1);
        using var admin = api.CreateClientFor(company.Tenant, "Admin");
        (await admin.PostAsJsonAsync(BankAccountTests.Url, new { bankName = "Bank", accountNo = BankAccountTests.First }, Ct)).StatusCode.ShouldBe(HttpStatusCode.Created);

        sef.Answer = _ => Accepted(1);
        (await SubmitAsync(admin, invoice)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        await AttemptAsync(host);

        sef.Documents.Select(ubl => ubl.Element(Cac + "PaymentMeans")).ShouldBe([null, null]);
    }

    /// <summary>A second connection inside the transaction would let parallel requests wait for each other until they time out.</summary>
    [Fact]
    public async Task Starting_a_submission_needs_one_database_connection()
    {
        var (company, _) = await CreateSellerAsync();
        var invoice = await PostAsync(company);
        await EnterKeyAsync(company);
        await using var small = api.WithWebHostBuilder(builder => builder.UseSetting(
            $"ConnectionStrings:{DatabaseRegistration.ConnectionStringName}", $"{api.ApplicationConnectionString};Maximum Pool Size=1;Timeout=3"));
        using var finance = small.CreateClient();
        using var signedIn = api.CreateClientFor(company.Tenant, "Finance");
        finance.DefaultRequestHeaders.Authorization = signedIn.DefaultRequestHeaders.Authorization;

        (await SubmitAsync(finance, invoice)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        await FinishAsync(company);
    }

    [Fact]
    public async Task BR27_an_invoice_that_never_got_an_answer_is_marked_and_started_again_with_the_same_request_id()
    {
        var sef = new FakeSef(_ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        await using var host = Host(sef);
        var (company, _) = await CreateSellerAsync();
        await EnterKeyAsync(company);
        var invoice = await PostAsync(company);
        using var finance = api.CreateClientFor(company.Tenant, "Finance");

        await AttemptAsync(host, maxAttempts: 2);
        (await ReadAsync(company, invoice)).Status.ShouldBe("Pending");
        await AttemptAsync(host, after: TimeSpan.FromMinutes(1), maxAttempts: 2);

        (await ReadAsync(company, invoice)).Status.ShouldBe("Unanswered");
        var failed = (await finance.GetFromJsonAsync<JsonElement>(FailedUrl, Ct)).GetProperty("messages").EnumerateArray().ShouldHaveSingleItem();
        failed.GetProperty("type").GetString().ShouldBe("invoicing.submit-e-invoice");

        sef.Answer = _ => Accepted(8);
        (await SubmitAsync(finance, invoice)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        await AttemptAsync(host);
        (await ReadAsync(company, invoice)).Status.ShouldBe("Sent");
        sef.RequestIds.Count.ShouldBe(3);
        sef.RequestIds.Distinct().ShouldHaveSingleItem();

        // The failed message is still there. Restarted, it finds the invoice sent and does nothing.
        (await finance.PostAsync($"/api/platform/outbox/{failed.GetProperty("id").GetGuid()}/restart", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        await AttemptAsync(host, after: TimeSpan.FromMinutes(1));
        sef.RequestIds.Count.ShouldBe(3);
        (await finance.GetFromJsonAsync<JsonElement>(FailedUrl, Ct)).GetProperty("messages").GetArrayLength().ShouldBe(0);
    }

    [Fact]
    public async Task BR27_restarting_the_failed_message_sends_an_unanswered_invoice_too()
    {
        var sef = new FakeSef(_ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        await using var host = Host(sef);
        var (company, _) = await CreateSellerAsync();
        await EnterKeyAsync(company);
        var invoice = await PostAsync(company);
        using var finance = api.CreateClientFor(company.Tenant, "Finance");
        await AttemptAsync(host, maxAttempts: 1);
        var failed = (await finance.GetFromJsonAsync<JsonElement>(FailedUrl, Ct)).GetProperty("messages")[0].GetProperty("id").GetGuid();

        sef.Answer = _ => Accepted(9);
        (await finance.PostAsync($"/api/platform/outbox/{failed}/restart", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        await AttemptAsync(host, after: TimeSpan.FromMinutes(1));

        (await ReadAsync(company, invoice)).Status.ShouldBe("Sent");
        sef.RequestIds.Distinct().ShouldHaveSingleItem();
    }

    /// <summary>An outage of two hours, which is longer than eight attempts take. Nobody has to start anything afterwards.</summary>
    [Theory]
    [InlineData(1, 503)]
    [InlineData(6, 503)]
    [InlineData(6, 200)] // a page of a gateway in front of SEF, not an answer of SEF
    public async Task BR29_invoices_wait_out_an_outage_of_SEF_and_are_sent_when_it_answers_again(int invoices, int status)
    {
        var sef = new FakeSef(_ => Json((HttpStatusCode)status, "<html></html>"));
        var clock = new MovingTimeProvider(DateTimeOffset.UtcNow.AddSeconds(30));
        await using var host = Host(sef, clock);
        var (company, _) = await CreateSellerAsync();
        await EnterKeyAsync(company);
        var posted = await PostManyAsync(company, invoices);

        var start = clock.Now;
        while (clock.Now < start.AddMinutes(5))
        {
            await AttemptAsync(host, clock);
            clock.Now = clock.Now.AddSeconds(5);
        }

        var requests = sef.RequestIds.Count;
        while (clock.Now < start.AddHours(2))
        {
            await AttemptAsync(host, clock);
            clock.Now = clock.Now.AddSeconds(30);
        }

        (sef.RequestIds.Count - requests).ShouldBeInRange(10, 116, "from one request in ten minutes for a single invoice to one a minute, to see whether SEF is back");
        foreach (var invoice in posted)
        {
            var waiting = await ReadAsync(company, invoice);
            waiting.Status.ShouldBe("Pending");
            waiting.PausedSince.ShouldNotBeNull().ShouldBeInRange(start.AddSeconds(-1), start.AddMinutes(5));
        }

        sef.Answer = _ => Accepted(1);
        await AttemptForAsync(host, clock, TimeSpan.FromMinutes(11));

        foreach (var invoice in posted)
        {
            var sent = await ReadAsync(company, invoice);
            (sent.Status, sent.PausedSince).ShouldBe(("Sent", null));
            sent.Attempts.Select(attempt => attempt.RequestId).Distinct().ShouldHaveSingleItem();
        }
    }

    /// <summary>SEF fails at some invoices and is well otherwise. If those always went first, no other would ever leave.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(4)]
    public async Task BR29_invoices_that_SEF_always_fails_at_do_not_hold_up_the_others(int failingInvoices)
    {
        var bad = new HashSet<string>();
        var sef = new FakeSef(_ => Accepted(1));
        sef.Answer = _ => bad.Contains(sef.Documents.Last().Element(Cbc + "ID")!.Value) ? new HttpResponseMessage(HttpStatusCode.InternalServerError) : Accepted(1);
        var clock = new MovingTimeProvider(DateTimeOffset.UtcNow.AddSeconds(30));
        await using var host = Host(sef, clock);
        var (company, _) = await CreateSellerAsync();
        await EnterKeyAsync(company);
        var failing = await PostManyAsync(company, failingInvoices);
        foreach (var invoice in failing)
        {
            bad.Add((await ReadAsync(company, invoice)).InvoiceNo);
        }

        await AttemptForAsync(host, clock, TimeSpan.FromMinutes(5));
        foreach (var invoice in failing)
        {
            (await ReadAsync(company, invoice)).PausedSince.ShouldNotBeNull();
        }

        var others = await PostManyAsync(company, 3);
        var othersPosted = clock.Now;
        await AttemptForAsync(host, clock, TimeSpan.FromMinutes(12));

        foreach (var invoice in others)
        {
            (await ReadAsync(company, invoice)).Status.ShouldBe("Sent");
        }

        // SEF has answered the others, so the old wait of a single one is over and its attempt counts. Several keep the circuit open.
        if (failingInvoices == 1)
        {
            await AttemptForAsync(host, clock, TimeSpan.FromMinutes(11));
            var pausedSince = (await ReadAsync(company, failing[0])).PausedSince;
            (pausedSince is null || pausedSince > othersPosted).ShouldBeTrue($"{pausedSince:O}");
        }

        await FinishAsync(company);
    }

    /// <summary>The state is in memory, so after the restart the outage is found out again, by one invoice that has used attempts already.</summary>
    [Fact]
    public async Task BR29_an_invoice_waits_out_an_outage_also_when_the_api_restarts_in_the_middle()
    {
        var sef = new FakeSef(_ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        var clock = new MovingTimeProvider(DateTimeOffset.UtcNow.AddSeconds(30));
        var (company, _) = await CreateSellerAsync();
        await EnterKeyAsync(company);
        var invoice = await PostAsync(company);
        for (var restart = 0; restart < 4; restart++)
        {
            await using var host = Host(sef, clock);
            await AttemptForAsync(host, clock, TimeSpan.FromMinutes(30));
            var waiting = await ReadAsync(company, invoice);
            (waiting.Status, waiting.PausedSince is not null).ShouldBe(("Pending", true));
        }

        sef.Answer = _ => Accepted(1);
        await using var last = Host(sef, clock);
        await AttemptForAsync(last, clock, TimeSpan.FromMinutes(11));

        (await ReadAsync(company, invoice)).Status.ShouldBe("Sent");
    }

    /// <summary>The request that would find out whether SEF is back never left, so nothing is known.</summary>
    [Fact]
    public async Task BR29_an_error_of_our_own_does_not_end_the_outage()
    {
        var sef = new FakeSef(_ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        var clock = new MovingTimeProvider(DateTimeOffset.UtcNow.AddSeconds(30));
        await using var host = Host(sef, clock);
        var (company, _) = await CreateSellerAsync();
        await EnterKeyAsync(company);
        var invoice = await PostAsync(company);
        await AttemptForAsync(host, clock, TimeSpan.FromMinutes(5));
        var requests = sef.RequestIds.Count;

        // PostgreSQL refuses to save that the request leaves.
        await ExecuteAsync($"ALTER TABLE invoicing.e_invoice_submissions ADD CONSTRAINT test_refuses CHECK (invoice_id <> '{invoice}') NOT VALID", company, null);
        try
        {
            clock.Now = clock.Now.AddMinutes(11); // the longest wait is over
            await AttemptAsync(host, clock);
        }
        finally
        {
            await ExecuteAsync("ALTER TABLE invoicing.e_invoice_submissions DROP CONSTRAINT test_refuses", company, null);
        }

        clock.Now = clock.Now.AddSeconds(55);
        await AttemptAsync(host, clock);
        sef.RequestIds.Count.ShouldBe(requests, "a minute has not passed");
        await FinishAsync(company);
    }

    /// <summary>The outbox gives up before SEF had its full time to answer, so nothing is known about SEF.</summary>
    [Fact]
    public async Task BR29_a_request_that_we_cut_off_ourselves_is_no_sign_of_an_outage()
    {
        var sef = new FakeSef(_ => Accepted(1)) { Delay = TimeSpan.FromSeconds(10) };
        await using var host = Host(sef);
        var (company, _) = await CreateSellerAsync();
        await EnterKeyAsync(company);
        await PostManyAsync(company, 4);

        await AttemptAsync(host, handlerTimeout: TimeSpan.FromSeconds(1.5));

        sef.RequestIds.Count.ShouldBe(4);
        await FinishAsync(company);
    }

    /// <summary>429 is about one company and its key; the others can still send.</summary>
    [Theory]
    [InlineData(400)]
    [InlineData(429)]
    public async Task BR29_an_answer_to_one_company_does_not_stop_the_others(int status)
    {
        var sef = new FakeSef(_ => Json((HttpStatusCode)status, "{}"));
        await using var host = Host(sef);
        var (company, _) = await CreateSellerAsync();
        await EnterKeyAsync(company);
        await PostManyAsync(company, 6);

        await AttemptAsync(host);

        sef.RequestIds.Count.ShouldBe(6);
        await FinishAsync(company);
    }

    /// <summary>Without a connection nothing was sent, so a refusal of the next request is a refusal of the invoice.</summary>
    [Theory]
    [InlineData(HttpRequestError.ConnectionError)]
    [InlineData(HttpRequestError.NameResolutionError)]
    [InlineData(HttpRequestError.SecureConnectionError)]
    public async Task BR27_a_request_that_never_left_does_not_keep_a_refused_invoice_from_being_corrected(HttpRequestError error)
    {
        var sef = new FakeSef(_ => throw new HttpRequestException(error, "No connection."));
        await using var host = Host(sef);
        var (company, _) = await CreateSellerAsync();
        await EnterKeyAsync(company);
        var invoice = await PostAsync(company);
        await AttemptAsync(host);
        sef.Answer = _ => Json(HttpStatusCode.BadRequest, """{"ErrorCode":"UBLPayeeFinancialAccountIdNotDefined"}""");
        await AttemptAsync(host, after: TimeSpan.FromMinutes(1));

        (await ReadAsync(company, invoice)).Status.ShouldBe("Refused");

        using var admin = api.CreateClientFor(company.Tenant, "Admin");
        (await admin.PostAsJsonAsync(BankAccountTests.Url, new { bankName = "Bank", accountNo = BankAccountTests.First }, Ct)).StatusCode.ShouldBe(HttpStatusCode.Created);
        sef.Answer = _ => Accepted(1);
        (await SubmitAsync(admin, invoice)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        await AttemptAsync(host);
        (await ReadAsync(company, invoice)).Status.ShouldBe("Sent");
        sef.RequestIds.Distinct().Count().ShouldBe(2);
        Texts(sef.Documents.Last(), "PaymentMeans/PayeeFinancialAccount/ID").ShouldBe([BankAccountTests.First]);
    }

    /// <summary>The earlier request may have arrived, whatever happened to the later one.</summary>
    [Fact]
    public async Task BR27_a_request_that_never_left_does_not_make_an_earlier_lost_answer_forgotten()
    {
        var sef = new FakeSef(_ => throw new HttpRequestException("Cut."));
        await using var host = Host(sef);
        var (company, _) = await CreateSellerAsync();
        await EnterKeyAsync(company);
        var invoice = await PostAsync(company);
        await AttemptAsync(host);
        sef.Answer = _ => throw new HttpRequestException(HttpRequestError.ConnectionError, "No connection.");
        await AttemptAsync(host, after: TimeSpan.FromMinutes(1));
        sef.Answer = _ => Json(HttpStatusCode.BadRequest, "{}");
        await AttemptAsync(host, after: TimeSpan.FromMinutes(3));

        (await ReadAsync(company, invoice)).Status.ShouldBe("Unanswered");
    }

    /// <summary>
    /// Two messages with one request id: the failed one was restarted, and the submission started too. One gets no
    /// connection, but only after the other has sent the invoice and lost the answer.
    /// </summary>
    [Fact]
    public async Task BR27_a_request_that_never_left_does_not_hide_one_sent_at_the_same_time()
    {
        var sef = new FakeSef(_ => throw new HttpRequestException(HttpRequestError.ConnectionError, "No connection."));
        var clock = new MovingTimeProvider(DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 30));
        await using var host = Host(sef, clock);
        var (company, _) = await CreateSellerAsync();
        await EnterKeyAsync(company);
        var invoice = await PostAsync(company);
        using var finance = api.CreateClientFor(company.Tenant, "Finance");
        await AttemptAsync(host, clock, maxAttempts: 1);
        var failed = (await finance.GetFromJsonAsync<JsonElement>(FailedUrl, Ct)).GetProperty("messages")[0].GetProperty("id").GetGuid();
        (await finance.PostAsync($"/api/platform/outbox/{failed}/restart", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        (await SubmitAsync(finance, invoice)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        sef.Answer = _ =>
        {
            sef.Answer = _ => throw new HttpRequestException("Cut.");
            Task.Run(() => AttemptAsync(host, clock)).GetAwaiter().GetResult();
            throw new HttpRequestException(HttpRequestError.ConnectionError, "No connection.");
        };
        await AttemptAsync(host, clock);
        sef.RequestIds.Count.ShouldBe(3);

        sef.Answer = _ => Json(HttpStatusCode.BadRequest, "{}");
        clock.Now = clock.Now.AddMinutes(3); // three requests without an answer: an outage
        await AttemptAsync(host, clock);

        (await ReadAsync(company, invoice)).Status.ShouldBe("Unanswered");
        await FinishAsync(company);
    }

    [Fact]
    public async Task BR27_finance_confirms_that_SEF_does_not_have_an_unanswered_invoice_and_it_is_sent_as_a_new_one()
    {
        var sef = new FakeSef(_ => throw new HttpRequestException("Cut."));
        await using var host = Host(sef, new FixedTimeProvider(DateTimeOffset.UtcNow.AddMinutes(-3))); // its requests are over
        var (company, _) = await CreateSellerAsync();
        await EnterKeyAsync(company);
        var invoice = await PostAsync(company);
        using var finance = api.CreateClientFor(company.Tenant, "Finance");
        using var sales = api.CreateClientFor(company.Tenant, "Sales");
        using var intruder = api.CreateClientFor(Guid.NewGuid(), "Admin");
        await ShouldBeConflictAsync(await ConfirmAsync(finance, invoice), "invoicing.e_invoice_not_unanswered");
        await AttemptAsync(host, maxAttempts: 1);
        (await ReadAsync(company, invoice)).Status.ShouldBe("Unanswered");

        (await ConfirmAsync(sales, invoice)).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await ConfirmAsync(intruder, invoice)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        using var admin = api.CreateClientFor(company.Tenant, "Admin");
        (await admin.PostAsJsonAsync(BankAccountTests.Url, new { bankName = "Bank", accountNo = BankAccountTests.First }, Ct)).StatusCode.ShouldBe(HttpStatusCode.Created);
        (await ConfirmAsync(finance, invoice)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        await ShouldBeConflictAsync(await ConfirmAsync(finance, invoice), "invoicing.e_invoice_not_unanswered");
        sef.Answer = _ => Accepted(5);
        await AttemptAsync(host);

        var sent = await ReadAsync(company, invoice);
        (sent.Status, sent.SalesInvoiceId).ShouldBe(("Sent", 5));
        sent.Attempts.Select(attempt => attempt.Outcome).ShouldBe(["NoAnswer", "ConfirmedNotReceived", "Sent"]);
        sent.Attempts[1].RequestedBy.ShouldBe(sent.RequestedBy);
        sent.Attempts[1].RequestId.ShouldBe(sent.Attempts[0].RequestId);
        sent.Attempts[2].RequestId.ShouldNotBe(sent.Attempts[0].RequestId);
        Texts(sef.Documents.Last(), "PaymentMeans/PayeeFinancialAccount/ID").ShouldBe([BankAccountTests.First]);
        await ShouldBeConflictAsync(await ConfirmAsync(finance, invoice), "invoicing.e_invoice_not_unanswered");
    }

    /// <summary>Another message may have sent it too, and that request can still arrive although this one has ended.</summary>
    [Fact]
    public async Task BR27_nobody_can_confirm_that_SEF_does_not_have_an_invoice_right_after_a_request()
    {
        await using var host = Host(new FakeSef(_ => throw new HttpRequestException("Cut.")));
        var (company, _) = await CreateSellerAsync();
        await EnterKeyAsync(company);
        var invoice = await PostAsync(company);
        await AttemptAsync(host, maxAttempts: 1);
        using var finance = api.CreateClientFor(company.Tenant, "Finance");

        await ShouldBeConflictAsync(await ConfirmAsync(finance, invoice), "invoicing.e_invoice_sent_just_now");

        (await ReadAsync(company, invoice)).Status.ShouldBe("Unanswered");
    }

    /// <summary>The failed message was restarted, and its request is on the way while someone looks at SEF and does not find the invoice yet.</summary>
    [Fact]
    public async Task BR27_nobody_can_confirm_that_SEF_does_not_have_an_invoice_that_is_being_sent()
    {
        var sef = new FakeSef(_ => throw new HttpRequestException("Cut."));
        await using var host = Host(sef);
        var (company, _) = await CreateSellerAsync();
        await EnterKeyAsync(company);
        var invoice = await PostAsync(company);
        using var finance = api.CreateClientFor(company.Tenant, "Finance");
        await AttemptAsync(host, maxAttempts: 1);
        var failed = (await finance.GetFromJsonAsync<JsonElement>(FailedUrl, Ct)).GetProperty("messages")[0].GetProperty("id").GetGuid();
        (await finance.PostAsync($"/api/platform/outbox/{failed}/restart", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        HttpStatusCode? meanwhile = null;
        sef.Answer = _ =>
        {
            meanwhile ??= Task.Run(() => ConfirmAsync(finance, invoice)).GetAwaiter().GetResult().StatusCode;
            return Accepted(1);
        };

        await AttemptAsync(host, after: TimeSpan.FromMinutes(1));

        meanwhile.ShouldBe(HttpStatusCode.Conflict);
        sef.RequestIds.Distinct().ShouldHaveSingleItem();
        (await ReadAsync(company, invoice)).Status.ShouldBe("Sent");
    }

    /// <summary>Only an answer about the invoice may end the attempts. After anything else SEF may have it.</summary>
    [Theory]
    [InlineData(200, "{}", "NoAnswer", "Pending")]
    [InlineData(200, "<html>", "NoAnswer", "Pending")]
    [InlineData(200, "[1]", "NoAnswer", "Pending")]
    [InlineData(200, """{"SalesInvoiceId":"7"}""", "NoAnswer", "Pending")]
    [InlineData(200, """{"SalesInvoiceId":7,"\ud83dAAAAAAAAAAAAAAAAAAAAAAAA":1}""", "NoAnswer", "Pending")]
    [InlineData(302, "", "NoAnswer", "Pending")]
    [InlineData(408, "", "NoAnswer", "Pending")]
    [InlineData(429, "", "NoAnswer", "Pending")]
    [InlineData(500, """{"Message":"x"}""", "NoAnswer", "Pending")]
    [InlineData(503, "", "NoAnswer", "Pending")]
    [InlineData(400, "", "Refused", "Refused")]
    [InlineData(401, "", "Refused", "Refused")]
    [InlineData(404, "<html>", "Refused", "Refused")]
    [InlineData(400, """{"Message":"\ud83d","ErrorCode":"\ud83d"}""", "Refused", "Refused")]
    public async Task BR27_the_kind_of_answer_decides_whether_the_request_is_repeated(int status, string body, string outcome, string submission)
    {
        await using var host = Host(new FakeSef(_ => Json((HttpStatusCode)status, body)));
        var (company, _) = await CreateSellerAsync();
        await EnterKeyAsync(company);
        var invoice = await PostAsync(company);

        await AttemptAsync(host);

        var after = await ReadAsync(company, invoice);
        after.Status.ShouldBe(submission);
        var attempt = after.Attempts.ShouldHaveSingleItem();
        (attempt.Outcome, attempt.HttpStatus).ShouldBe((outcome, status));
        attempt.Error.ShouldNotBeNullOrWhiteSpace();
        await FinishAsync(company);
    }

    [Fact]
    public async Task BR27_a_request_that_takes_too_long_or_cannot_connect_is_recorded_without_a_status()
    {
        var sef = new FakeSef(_ => throw new HttpRequestException("Connection refused."));
        await using var host = Host(sef, ("EInvoicing:Timeout", "00:00:00.2"));
        var (company, _) = await CreateSellerAsync();
        await EnterKeyAsync(company);
        var invoice = await PostAsync(company);

        await AttemptAsync(host);
        sef.Delay = TimeSpan.FromSeconds(30);
        await AttemptAsync(host, after: TimeSpan.FromMinutes(1));

        var after = await ReadAsync(company, invoice);
        after.Status.ShouldBe("Pending");
        after.Attempts.Select(attempt => (attempt.Outcome, attempt.HttpStatus)).ShouldBe([("NoAnswer", null), ("NoAnswer", null)]);
        after.Attempts[0].Error.ShouldBe("Connection refused.");
        await FinishAsync(company);
    }

    /// <summary>The request may have arrived, so the attempt counts also when the outbox ends it first.</summary>
    [Fact]
    public async Task BR27_an_attempt_that_the_outbox_ends_is_recorded_too()
    {
        await using var host = Host(new FakeSef(_ => Accepted(1)) { Delay = TimeSpan.FromSeconds(30) });
        var (company, _) = await CreateSellerAsync();
        await EnterKeyAsync(company);
        var invoice = await PostAsync(company);

        await AttemptAsync(host, maxAttempts: 1, handlerTimeout: TimeSpan.FromSeconds(1));

        var after = await ReadAsync(company, invoice);
        (after.Status, after.Attempts.ShouldHaveSingleItem().Outcome).ShouldBe(("Unanswered", "NoAnswer"));
    }

    [Fact]
    public async Task BR27_an_invoice_whose_api_key_stays_unreadable_waits_until_the_key_is_entered_again()
    {
        var sef = new FakeSef(_ => Accepted(1));
        await using var host = Host(sef);
        var (company, _) = await CreateSellerAsync();
        await EnterKeyAsync(company);
        var invoice = await PostAsync(company);

        // The row of another tenant: encrypted with the same keys, but for that tenant.
        var other = Guid.NewGuid();
        using (var stranger = api.CreateClientFor(other, "Admin"))
        {
            (await stranger.PutAsJsonAsync(KeyUrl, new { apiKey = "stolen" }, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        }

        await ExecuteAsync("UPDATE invoicing.e_invoicing_keys SET encrypted = (SELECT encrypted FROM invoicing.e_invoicing_keys WHERE tenant_id = @value) WHERE tenant_id = @tenant", company, other);
        await AttemptAsync(host, maxAttempts: 2);
        (await ReadAsync(company, invoice)).Status.ShouldBe("Pending", "the folder with the encryption keys may only be missing for a moment");
        await AttemptAsync(host, after: TimeSpan.FromMinutes(1), maxAttempts: 2);

        var waiting = await ReadAsync(company, invoice);
        waiting.Status.ShouldBe("WaitingForApiKey");
        waiting.Attempts.Select(attempt => attempt.Outcome).ShouldBe(["NotSent", "NotSent"]);
        sef.RequestIds.ShouldBeEmpty();

        using var admin = api.CreateClientFor(company.Tenant, "Admin");
        await ChangeAsync(admin, KeyUrl, new { apiKey = "again" });
        (await SubmitAsync(admin, invoice)).StatusCode.ShouldBe(HttpStatusCode.NoContent);
        await AttemptAsync(host);
        (await ReadAsync(company, invoice)).Status.ShouldBe("Sent");
        sef.ApiKeys.ShouldBe(["again"]);
    }

    [Fact]
    public async Task BR27_two_people_who_start_one_invoice_at_once_start_it_once()
    {
        var sef = new FakeSef(_ => Accepted(1));
        await using var host = Host(sef);
        var (company, _) = await CreateSellerAsync();
        var invoice = await PostAsync(company);
        await EnterKeyAsync(company);
        using var finance = api.CreateClientFor(company.Tenant, "Finance");

        var answers = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => SubmitAsync(finance, invoice)));

        answers.Count(answer => answer.StatusCode == HttpStatusCode.NoContent).ShouldBe(1);
        answers.Count(answer => answer.StatusCode == HttpStatusCode.Conflict).ShouldBe(7);
        await AttemptAsync(host);
        sef.RequestIds.Count.ShouldBe(1);
    }

    [Fact]
    public async Task BR27_the_document_says_what_the_posted_invoice_says()
    {
        var sef = new FakeSef(_ => Accepted(1));
        await using var host = Host(sef);
        var (company, seller) = await CreateSellerAsync("Šraf & <Sinovi>");
        await EnterKeyAsync(company);
        using var admin = api.CreateClientFor(company.Tenant, "Admin");
        (await admin.PostAsJsonAsync(BankAccountTests.Url, new { bankName = "Bank", accountNo = BankAccountTests.First }, Ct)).StatusCode.ShouldBe(HttpStatusCode.Created);
        var bolt = await _invoices.CreateItemAsync(company, "BOLT", 10.05m, "Standard");
        var bread = await _invoices.CreateItemAsync(company, "BREAD", 50m, "Reduced");
        var land = await _invoices.CreateItemAsync(company, "LAND", 100m, "Exempt");
        var field = await _invoices.CreateItemAsync(company, "FIELD", 7m, "Exempt",
            vatExemptionReasonId: await VatExemptionReasonTests.CreateReasonAsync(admin, "PDV-RS-24-1-2", "Z"));
        var order = await _invoices.ShippedOrderAsync(company, (bolt, 2.5m), (bread, 1m), (land, 3m), (field, 1m));
        var posted = await InvoiceAsync(admin, order, null, order.Lines.Select(line => (line.Id, line.Quantity)).ToArray());
        var invoice = await posted.Content.ReadFromJsonAsync<JsonElement>(Ct);

        // The company pays to another account from now on; the invoice was issued with this one.
        var second = await admin.PostAsJsonAsync(BankAccountTests.Url, new { bankName = "Other", accountNo = BankAccountTests.Second }, Ct);
        (await admin.PostAsync($"{second.Headers.Location}/make-main", null, Ct)).IsSuccessStatusCode.ShouldBeTrue();
        await AttemptAsync(host);

        var ubl = sef.Documents.ShouldHaveSingleItem();
        var date = invoice.GetProperty("postingDate").GetString()!;
        ubl.Elements().Select(element => element.Name.LocalName).ShouldBe(
        [
            "CustomizationID", "ID", "IssueDate", "DueDate", "InvoiceTypeCode", "DocumentCurrencyCode", "InvoicePeriod", "AccountingSupplierParty",
            "AccountingCustomerParty", "Delivery", "PaymentMeans", "TaxTotal", "LegalMonetaryTotal", "InvoiceLine", "InvoiceLine", "InvoiceLine", "InvoiceLine",
        ]);
        Texts(ubl, "ID", "IssueDate", "DueDate", "InvoiceTypeCode", "DocumentCurrencyCode", "InvoicePeriod/DescriptionCode", "Delivery/ActualDeliveryDate")
            .ShouldBe([invoice.GetProperty("no").GetString()!, date, date, "380", "RSD", "35", date]);
        Texts(ubl, "PaymentMeans/PaymentMeansCode", "PaymentMeans/PayeeFinancialAccount/ID").ShouldBe(["30", BankAccountTests.First]);

        var supplier = ubl.Element(Cac + "AccountingSupplierParty")!.Element(Cac + "Party")!;
        supplier.Element(Cbc + "EndpointID")!.Attribute("schemeID")!.Value.ShouldBe("9948");
        Texts(supplier, "EndpointID", "PartyName/Name", "PostalAddress/StreetName", "PostalAddress/CityName", "PostalAddress/PostalZone", "PostalAddress/Country/IdentificationCode",
                "PartyTaxScheme/CompanyID", "PartyLegalEntity/RegistrationName", "PartyLegalEntity/CompanyID")
            .ShouldBe([seller, "Šraf & <Sinovi>", "Ulica 2", "Novi Sad", "21000", "RS", $"RS{seller}", "Šraf & <Sinovi>", "17162543"]);
        Texts(ubl.Element(Cac + "AccountingCustomerParty")!.Element(Cac + "Party")!, "EndpointID", "PartyLegalEntity/CompanyID")
            .ShouldBe([invoice.GetProperty("customerTaxId").GetString()!, invoice.GetProperty("customerRegistrationNo").GetString()!]);

        // 2.5 x 10.05 = 25.13 with 5.03 VAT, 50.00 with 5.00, and 300.00 and 7.00 without.
        Texts(ubl, "TaxTotal/TaxAmount", "LegalMonetaryTotal/LineExtensionAmount", "LegalMonetaryTotal/TaxExclusiveAmount", "LegalMonetaryTotal/TaxInclusiveAmount", "LegalMonetaryTotal/PayableAmount")
            .ShouldBe(["10.03", "382.13", "382.13", "392.16", "392.16"]);
        ubl.Descendants(Cac + "TaxSubtotal").Select(subtotal => string.Join('|', Texts(subtotal, "TaxableAmount", "TaxAmount", "TaxCategory/ID", "TaxCategory/Percent",
                "TaxCategory/TaxExemptionReasonCode", "TaxCategory/TaxExemptionReason", "TaxCategory/TaxScheme/ID")))
            .ShouldBe(["25.13|5.03|S|20|||VAT", "50.00|5.00|S|10|||VAT", "300.00|0.00|E|0|PDV-RS-LAND|Tekst|VAT", "7.00|0.00|Z|0|PDV-RS-24-1-2|Tekst|VAT"]);
        ubl.Elements(Cac + "InvoiceLine").Select(line => string.Join('|', Texts(line, "ID", "InvoicedQuantity", "LineExtensionAmount", "Item/Name",
                "Item/SellersItemIdentification/ID", "Item/ClassifiedTaxCategory/ID", "Item/ClassifiedTaxCategory/Percent", "Price/PriceAmount")))
            .ShouldBe(["1|2.5|25.13|Item BOLT|BOLT|S|20|10.05", "2|1|50.00|Item BREAD|BREAD|S|10|50.00", "3|3|300.00|Item LAND|LAND|E|0|100.00", "4|1|7.00|Item FIELD|FIELD|Z|0|7.00"]);
        ubl.Descendants(Cbc + "InvoicedQuantity").ShouldAllBe(quantity => quantity.Attribute("unitCode")!.Value == "H87");
        ubl.Descendants().Where(element => element.Name.LocalName.EndsWith("Amount", StringComparison.Ordinal)).ShouldAllBe(amount => amount.Attribute("currencyID")!.Value == "RSD");
        sef.Paths.ShouldHaveSingleItem().ShouldBe("/api/publicApi/sales-invoice/ubl");
        sef.ApiKeys.ShouldBe([$"key-{company.Tenant}"]);
    }

    /// <summary>SEF refuses the date on which VAT is due when there is no VAT, and an account without a number.</summary>
    [Fact]
    public async Task BR27_the_document_leaves_out_what_the_invoice_does_not_have_and_delivers_on_the_last_shipment()
    {
        var sef = new FakeSef(_ => Accepted(1));
        await using var host = Host(sef);
        var (company, _) = await CreateSellerAsync();
        await EnterKeyAsync(company);
        using var admin = api.CreateClientFor(company.Tenant, "Admin");
        var land = await _invoices.CreateItemAsync(company, "LAND", 100m, "Exempt");
        var order = await _orders.CreateReleasedOrderAsync(company, (land, 3m));
        order = await _invoices.ShipLineAsync(company, order, 1m);
        order = await _invoices.ShipLineAsync(company, order, 2m);
        var noon = new DateTimeOffset(DateTime.UtcNow.Date.AddHours(12), TimeSpan.Zero);
        await _invoices.MoveShipmentAsync(company, "SHIP-00001", noon.AddDays(-5));
        await _invoices.MoveShipmentAsync(company, "SHIP-00002", noon.AddDays(-2));
        (await InvoiceAsync(admin, order, null, (order.Lines[0].Id, 3m))).StatusCode.ShouldBe(HttpStatusCode.Created);

        await AttemptAsync(host);

        var ubl = sef.Documents.ShouldHaveSingleItem();
        ubl.Element(Cac + "InvoicePeriod").ShouldBeNull();
        ubl.Element(Cac + "PaymentMeans").ShouldBeNull();
        Texts(ubl, "Delivery/ActualDeliveryDate").ShouldBe([noon.AddDays(-2).ToString("yyyy-MM-dd")]);
    }

    /// <summary>One reason whose text was corrected between two lines is one reason (BR-26), and an e-invoice has one place for its text.</summary>
    [Fact]
    public async Task BR26_the_document_has_the_latest_text_of_a_reason_that_was_corrected_between_two_lines()
    {
        var sef = new FakeSef(_ => Accepted(1));
        await using var host = Host(sef);
        var (company, _) = await CreateSellerAsync();
        await EnterKeyAsync(company);
        using var admin = api.CreateClientFor(company.Tenant, "Admin");
        var reason = await VatExemptionReasonTests.CreateReasonAsync(admin, "PDV-RS-25-2-2");
        var land = await _invoices.CreateItemAsync(company, "LAND", 1m, "Exempt", vatExemptionReasonId: reason);
        var field = await _invoices.CreateItemAsync(company, "FIELD", 1m, "Exempt", vatExemptionReasonId: reason);
        var order = await _invoices.ShippedOrderAsync(company, (land, 1m), (field, 1m));
        await _invoices.ExecuteAsOwnerAsync("UPDATE sales.sales_order_lines SET vat_exemption_text_sr = 'Ispravljen' WHERE id = @id AND tenant_id = @tenant", order.Lines[1].Id, company);
        (await InvoiceAsync(admin, order, null, (order.Lines[0].Id, 1m), (order.Lines[1].Id, 1m))).StatusCode.ShouldBe(HttpStatusCode.Created);

        await AttemptAsync(host);

        var category = sef.Documents.ShouldHaveSingleItem().Descendants(Cac + "TaxCategory").ShouldHaveSingleItem();
        Texts(category, "TaxExemptionReasonCode", "TaxExemptionReason").ShouldBe(["PDV-RS-25-2-2", "Ispravljen"]);
    }

    [Fact]
    public async Task The_list_is_filtered_by_status_and_paged_from_the_newest_invoice()
    {
        var (company, _) = await CreateSellerAsync();
        var bolt = await _invoices.CreateItemAsync(company, "BOLT", 1m, "Standard");
        var waiting = new[] { await PostAsync(company, bolt), await PostAsync(company, bolt), await PostAsync(company, bolt) };
        await EnterKeyAsync(company);
        var pending = await PostAsync(company, bolt);
        using var sales = api.CreateClientFor(company.Tenant, "Sales");

        var first = (await sales.GetFromJsonAsync<Page>($"{ListUrl}?status=WaitingForApiKey&limit=2", Ct))!;
        var second = (await sales.GetFromJsonAsync<Page>($"{ListUrl}?status=WaitingForApiKey&limit=2&after={first.Next}", Ct))!;

        first.EInvoices.Select(e => e.InvoiceId).ShouldBe([waiting[2], waiting[1]]);
        (second.EInvoices.ShouldHaveSingleItem().InvoiceId, second.Next).ShouldBe((waiting[0], null));
        (await sales.GetFromJsonAsync<Page>(ListUrl, Ct))!.EInvoices.Select(e => e.InvoiceId).ShouldBe([pending, waiting[2], waiting[1], waiting[0]]);
        (await SubmitAsync(sales, waiting[0])).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        await FinishAsync(company);
    }

    [Fact]
    public async Task BR13_another_tenants_e_invoice_and_api_key_are_not_found_on_any_endpoint()
    {
        var (company, _) = await CreateSellerAsync();
        var invoice = await PostAsync(company);
        await EnterKeyAsync(company);
        using var intruder = api.CreateClientFor(Guid.NewGuid(), "Admin");

        (await intruder.GetAsync($"/api/invoicing/invoices/{invoice}/e-invoice", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await SubmitAsync(intruder, invoice)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await intruder.GetFromJsonAsync<Page>(ListUrl, Ct))!.EInvoices.ShouldBeEmpty();
        (await intruder.GetAsync(KeyUrl, Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await intruder.PutAsJsonAsync(KeyUrl, new { apiKey = "own" }, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await ReadAsync(company, invoice)).Status.ShouldBe("WaitingForApiKey");
    }

    [Theory]
    [InlineData("approve", "Accepted", null)]
    [InlineData("reject", "Rejected", "The simulated buyer rejected the invoice.")]
    public async Task BR30_the_decision_of_the_buyer_is_read_the_next_day(string decision, string status, string? comment)
    {
        var clock = new MovingTimeProvider(DateTimeOffset.UtcNow.AddSeconds(30));
        await using var simulator = Simulator(clock, Random.Shared, ("DecisionDelaySeconds", "86400"));
        await using var host = Host(simulator.Server.CreateHandler(), clock);
        var (company, _) = await CreateSellerAsync();
        await EnterKeyAsync(company);
        var invoice = await PostAsync(company);
        await AttemptAsync(host, clock);
        using var control = simulator.CreateClient();
        (await control.PostAsync($"/simulator/invoices/{(await ReadAsync(company, invoice)).SalesInvoiceId}/{decision}", null, Ct)).EnsureSuccessStatusCode();
        await AttemptAsync(host, clock);
        (await ReadAsync(company, invoice)).Status.ShouldBe("Sent", "today's changes can be read tomorrow");

        clock.Now = Morning(clock, 1);
        await AttemptAsync(host, clock);

        var decided = await ReadAsync(company, invoice);
        (decided.Status, decided.DecisionComment).ShouldBe((status, comment));
        await FinishAsync(company);
    }

    [Fact]
    public async Task BR30_missed_days_are_read_one_by_one_at_most_28_days_back()
    {
        var sef = new FakeSef(_ => Accepted(1));
        var clock = new MovingTimeProvider(DateTimeOffset.UtcNow.AddSeconds(30));
        await using var host = Host(sef, clock);
        var (company, _) = await CreateSellerAsync();
        var key = await EnterKeyAsync(company);
        var first = BusinessCalendar.Today(clock);

        clock.Now = Morning(clock, 3);
        await AttemptAsync(host, clock);

        var expected = Days(first, BusinessCalendar.Today(clock).AddDays(-1));
        sef.DaysReadWith(key).ShouldBe(expected);

        clock.Now = clock.Now.AddDays(100);
        await AttemptAsync(host, clock);

        var today = BusinessCalendar.Today(clock);
        sef.DaysReadWith(key).Skip(expected.Count).ShouldBe(Days(today.AddDays(-28), today.AddDays(-1)));
        (await ReadingAsync(company)).ReadUntil.ShouldBe(today.AddDays(-1));
        await FinishAsync(company);
    }

    /// <summary>The next day is tried again, and nobody has to restart anything.</summary>
    [Theory]
    [InlineData(401)]
    [InlineData(500)]
    public async Task BR30_a_day_that_could_not_be_read_is_read_the_next_day(int status)
    {
        var sef = new FakeSef(_ => Accepted(1));
        var clock = new MovingTimeProvider(DateTimeOffset.UtcNow.AddSeconds(30));
        await using var host = Host(sef, clock);
        var (company, _) = await CreateSellerAsync();
        var key = await EnterKeyAsync(company);
        var invoice = await PostAsync(company);
        await AttemptAsync(host, clock);
        var day = BusinessCalendar.Today(clock);
        sef.Changes = (_, _) => Json((HttpStatusCode)status, "{}");
        clock.Now = Morning(clock, 1);
        await AttemptAsync(host, clock, maxAttempts: 1);

        var failed = await ReadingAsync(company);
        failed.ReadUntil.ShouldBe(day.AddDays(-1));
        failed.Error.ShouldNotBeNull().ShouldContain($"{status}");

        sef.Changes = (_, asked) => asked == day ? Changes((1, "Approved")) : Changes();
        clock.Now = clock.Now.AddDays(1);
        await AttemptAsync(host, clock);

        (await ReadAsync(company, invoice)).Status.ShouldBe("Accepted");
        (await ReadingAsync(company)).Error.ShouldBeNull();
        await FinishAsync(company);
    }

    /// <summary>With all eight attempts: the failures of one company alone look like an outage, and the reason has to be seen all the same.</summary>
    [Theory]
    [InlineData(500)]
    [InlineData(200)]
    public async Task BR30_the_reason_is_shown_while_SEF_fails_only_at_the_changes(int status)
    {
        var sef = new FakeSef(_ => Accepted(1)) { Changes = (_, _) => Json((HttpStatusCode)status, """{"Message":"Not a list."}""") };
        var clock = new MovingTimeProvider(DateTimeOffset.UtcNow.AddSeconds(30));
        await using var host = Host(sef, clock);
        var (company, _) = await CreateSellerAsync();
        await EnterKeyAsync(company);
        clock.Now = Morning(clock, 1);

        await AttemptForAsync(host, clock, TimeSpan.FromMinutes(45));

        (await ReadingAsync(company)).Error.ShouldNotBeNull();
    }

    /// <summary>Every company reads at the same hour. If only that request of SEF is down, the invoices must go on.</summary>
    [Fact]
    public async Task BR29_BR30_a_failure_of_the_changes_alone_stops_neither_sending_nor_checking()
    {
        var sef = new FakeSef(_ => Accepted(1)) { Changes = (_, _) => new HttpResponseMessage(HttpStatusCode.InternalServerError) };
        var clock = new MovingTimeProvider(DateTimeOffset.UtcNow.AddSeconds(30));
        await using var host = Host(sef, clock);
        var companies = new List<Company>();
        for (var i = 0; i < 5; i++)
        {
            var (company, _) = await CreateSellerAsync();
            await EnterKeyAsync(company);
            companies.Add(company);
        }

        clock.Now = Morning(clock, 1);
        await AttemptAsync(host, clock);
        foreach (var company in companies) // also those that were not asked for any more
        {
            (await ReadingAsync(company)).Error.ShouldNotBeNull();
        }

        var invoice = await PostAsync(companies[0]);
        await AttemptAsync(host, clock);

        (await ReadAsync(companies[0], invoice)).Status.ShouldBe("Sent");
        using var finance = ClientFor(host, companies[0].Tenant, "Finance");
        (await StatusAsync(await CheckAsync(finance, invoice))).ShouldBe("Sent");
    }

    /// <summary>The check after a lost answer is repeated until SEF answers, so the invoice has to show that it waits.</summary>
    [Fact]
    public async Task BR29_BR30_a_check_that_waits_for_SEF_is_shown_on_the_invoice()
    {
        var sef = new FakeSef(_ => throw new HttpRequestException("Cut.")) { Status = _ => new HttpResponseMessage(HttpStatusCode.InternalServerError) };
        var clock = new MovingTimeProvider(DateTimeOffset.UtcNow.AddSeconds(30));
        await using var host = Host(sef, clock);
        var (company, _) = await CreateSellerAsync();
        await EnterKeyAsync(company);
        var invoice = await PostAsync(company);
        await AttemptAsync(host, clock);
        sef.Answer = _ => Accepted(1);
        await AttemptForAsync(host, clock, TimeSpan.FromMinutes(45));

        var waiting = await ReadAsync(company, invoice);
        (waiting.Status, waiting.PausedSince is not null).ShouldBe(("Sent", true));

        sef.Status = _ => Json(HttpStatusCode.OK, """{"Status":"Sent"}""");
        await AttemptForAsync(host, clock, TimeSpan.FromMinutes(11));

        (await ReadAsync(company, invoice)).PausedSince.ShouldBeNull();
    }

    /// <summary>Also for an invoice that was not asked about, because the circuit was open already.</summary>
    [Theory]
    [InlineData(200)]
    [InlineData(401)]
    public async Task BR29_BR30_the_wait_of_a_check_ends_with_any_answer(int status)
    {
        var sef = new FakeSef(_ => Accepted(1)) { Status = _ => new HttpResponseMessage(HttpStatusCode.InternalServerError) };
        var clock = new MovingTimeProvider(DateTimeOffset.UtcNow.AddSeconds(30));
        await using var host = Host(sef, clock);
        var (company, _) = await CreateSellerAsync();
        await EnterKeyAsync(company);
        var invoices = new List<Guid>();
        for (var pair = 0; pair < 2; pair++) // two lost answers at a time: three in a row would stop the submissions
        {
            invoices.AddRange(await PostManyAsync(company, 2));
            sef.Answer = _ => throw new HttpRequestException("Cut.");
            await AttemptAsync(host, clock);
            sef.Answer = _ => Accepted(1);
            clock.Now = clock.Now.AddMinutes(1);
            await AttemptAsync(host, clock);
        }

        foreach (var invoice in invoices)
        {
            var waiting = await ReadAsync(company, invoice);
            (waiting.Status, waiting.PausedSince is not null).ShouldBe(("Sent", true));
        }

        sef.Status = _ => Json((HttpStatusCode)status, """{"Status":"Sent"}""");
        clock.Now = clock.Now.AddMinutes(2);
        if (status == 200)
        {
            using var finance = ClientFor(host, company.Tenant, "Finance");
            (await StatusAsync(await CheckAsync(finance, invoices[^1]))).ShouldBe("Sent");
            (await ReadAsync(company, invoices[^1])).PausedSince.ShouldBeNull();
        }

        await AttemptForAsync(host, clock, TimeSpan.FromMinutes(11));

        foreach (var invoice in invoices)
        {
            (await ReadAsync(company, invoice)).PausedSince.ShouldBeNull();
        }
    }

    /// <summary>SEF keeps the changes for a month. What was decided before that can only be asked for each invoice.</summary>
    [Fact]
    public async Task BR30_an_invoice_from_days_that_can_no_longer_be_read_is_asked_about_by_itself()
    {
        var sef = new FakeSef(_ => Accepted(1)) { Changes = (_, _) => Json(HttpStatusCode.Unauthorized, "{}") };
        var clock = new MovingTimeProvider(DateTimeOffset.UtcNow.AddSeconds(30));
        await using var host = Host(sef, clock);
        var (company, _) = await CreateSellerAsync();
        await EnterKeyAsync(company);
        var invoice = await PostAsync(company);
        await AttemptAsync(host, clock);
        clock.Now = Morning(clock, 35);
        await AttemptAsync(host, clock);

        sef.Changes = (_, _) => Changes();
        sef.Status = _ => Json(HttpStatusCode.OK, """{"Status":"Rejected","Comment":"Wrong price."}""");
        clock.Now = Morning(clock, 1);
        await AttemptAsync(host, clock);

        var decided = await ReadAsync(company, invoice);
        (decided.Status, decided.DecisionComment).ShouldBe(("Rejected", "Wrong price."));
    }

    /// <summary>If the message failed here, this company would never read again.</summary>
    [Fact]
    public async Task BR30_the_reading_goes_on_after_a_day_that_could_not_be_saved()
    {
        var sef = new FakeSef(_ => Accepted(1));
        var clock = new MovingTimeProvider(DateTimeOffset.UtcNow.AddSeconds(30));
        await using var host = Host(sef, clock);
        var (company, _) = await CreateSellerAsync();
        await EnterKeyAsync(company);
        clock.Now = Morning(clock, 1);
        await ExecuteAsync($"ALTER TABLE invoicing.e_invoice_status_readings ADD CONSTRAINT test_refuses CHECK (tenant_id <> '{company.Tenant}' OR last_read_at IS NULL)", company, null);
        try
        {
            await AttemptAsync(host, clock, maxAttempts: 1);
        }
        finally
        {
            await ExecuteAsync("ALTER TABLE invoicing.e_invoice_status_readings DROP CONSTRAINT test_refuses", company, null);
        }

        (await ReadingAsync(company)).Error.ShouldNotBeNull().ShouldContain("log");
        clock.Now = clock.Now.AddDays(1);
        await AttemptAsync(host, clock);

        (await ReadingAsync(company)).ReadUntil.ShouldBe(BusinessCalendar.Today(clock).AddDays(-1));
    }

    /// <summary>A company from before BR-30 has a key and no reading. Its invoices can have been decided in the last month.</summary>
    [Fact]
    public async Task BR30_a_key_from_before_the_reading_starts_it_when_it_is_entered_again()
    {
        var (company, _) = await CreateSellerAsync();
        await EnterKeyAsync(company);
        var invoice = await PostAsync(company);
        await ExecuteAsync("DELETE FROM invoicing.e_invoice_status_readings WHERE tenant_id = @tenant AND @value::uuid IS NULL", company, null);
        await FinishAsync(company);
        await ExecuteAsync(
            "UPDATE invoicing.e_invoice_submissions SET status = 'Sent', sales_invoice_id = 1, updated_at = now() - interval '45 days' WHERE tenant_id = @tenant AND invoice_id = @value",
            company, invoice);
        using var admin = api.CreateClientFor(company.Tenant, "Admin");
        var etag = (await admin.GetAsync(KeyUrl, Ct)).Headers.ETag!.Tag;

        (await SendAsync(admin, HttpMethod.Put, KeyUrl, etag, new { apiKey = "again" })).StatusCode.ShouldBe(HttpStatusCode.OK);

        (await ScalarAsync("SELECT count(*) FROM platform.outbox_messages WHERE tenant_id = @tenant AND processed_at IS NULL", company)).ShouldBe(1);
        var sef = new FakeSef(_ => Accepted(1)) { Status = _ => Json(HttpStatusCode.OK, """{"Status":"Rejected"}""") };
        await using var host = Host(sef);
        await AttemptAsync(host);
        await AttemptAsync(host); // the message that asks about the invoice came from the first round
        var today = BusinessCalendar.Today(TimeProvider.System);
        sef.DaysReadWith("again").First().ShouldBe(today.AddDays(-28));
        (await ReadAsync(company, invoice)).Status.ShouldBe("Rejected", "it was decided on a day that SEF no longer lists");
    }

    [Fact]
    public async Task BR29_BR30_reading_waits_out_an_outage_too()
    {
        var sef = new FakeSef(_ => Accepted(1)) { Changes = (_, _) => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) };
        var clock = new MovingTimeProvider(DateTimeOffset.UtcNow.AddSeconds(30));
        await using var host = Host(sef, clock);
        var (company, _) = await CreateSellerAsync();
        var key = await EnterKeyAsync(company);
        clock.Now = Morning(clock, 1);
        await AttemptForAsync(host, clock, TimeSpan.FromMinutes(45));

        var asked = sef.DaysReadWith(key).Count;
        asked.ShouldBeInRange(4, 20);
        sef.Changes = (_, _) => Changes();
        await AttemptForAsync(host, clock, TimeSpan.FromMinutes(11));

        (await ReadingAsync(company)).ReadUntil.ShouldBe(BusinessCalendar.Today(clock).AddDays(-1));
        await FinishAsync(company);
    }

    /// <summary>SEF reports every change of a status; only a decision matters, and only about this company's invoice.</summary>
    [Fact]
    public async Task BR13_BR30_only_a_decision_changes_only_the_invoice_of_the_company_that_asked()
    {
        var sef = new FakeSef(_ => Accepted(77));
        var clock = new MovingTimeProvider(DateTimeOffset.UtcNow.AddSeconds(30));
        await using var host = Host(sef, clock);
        var (alfa, _) = await CreateSellerAsync();
        var (beta, _) = await CreateSellerAsync();
        var alfaKey = await EnterKeyAsync(alfa);
        await EnterKeyAsync(beta);
        var ofAlfa = await PostAsync(alfa);
        var ofBeta = await PostAsync(beta);
        await AttemptAsync(host, clock);

        sef.Changes = (_, _) => Changes((77, "Seen"), (78, "Approved"));
        clock.Now = Morning(clock, 1);
        await AttemptAsync(host, clock);
        (await ReadAsync(alfa, ofAlfa)).Status.ShouldBe("Sent");

        sef.Changes = (apiKey, _) => apiKey == alfaKey ? Changes((77, "Approved")) : Changes();
        clock.Now = clock.Now.AddDays(1);
        await AttemptAsync(host, clock);

        (await ReadAsync(alfa, ofAlfa)).Status.ShouldBe("Accepted");
        (await ReadAsync(beta, ofBeta)).Status.ShouldBe("Sent");
        await FinishAsync(alfa);
        await FinishAsync(beta);
    }

    [Fact]
    public async Task BR30_replacing_the_api_key_starts_no_second_reading()
    {
        var (company, _) = await CreateSellerAsync();
        await EnterKeyAsync(company);
        using var admin = api.CreateClientFor(company.Tenant, "Admin");
        var etag = (await admin.GetAsync(KeyUrl, Ct)).Headers.ETag!.Tag;

        (await SendAsync(admin, HttpMethod.Put, KeyUrl, etag, new { apiKey = "new" })).StatusCode.ShouldBe(HttpStatusCode.OK);

        (await ScalarAsync("SELECT count(*) FROM platform.outbox_messages WHERE tenant_id = @tenant", company)).ShouldBe(1);
        await FinishAsync(company);
    }

    /// <summary>The day of the decision can have been read before we knew that SEF has the invoice.</summary>
    [Fact]
    public async Task BR30_a_decision_made_while_the_answer_was_lost_is_not_missed()
    {
        var clock = new MovingTimeProvider(DateTimeOffset.UtcNow.AddSeconds(30));
        await using var simulator = Simulator(clock, Random.Shared, ("LostResponseRate", "1"), ("DecisionDelaySeconds", "0"));
        await using var host = Host(simulator.Server.CreateHandler(), clock);
        var (company, _) = await CreateSellerAsync();
        await EnterKeyAsync(company);
        var invoice = await PostAsync(company);
        await AttemptAsync(host, clock);
        (await ReadAsync(company, invoice)).Status.ShouldBe("Pending");
        using var control = simulator.CreateClient();
        (await control.PatchAsJsonAsync("/simulator/settings", new { lostResponseRate = 0 }, Ct)).EnsureSuccessStatusCode();

        clock.Now = clock.Now.AddMinutes(1);
        await AttemptAsync(host, clock);

        (await ReadAsync(company, invoice)).Status.ShouldBe("Accepted");
        await FinishAsync(company);
    }

    [Fact]
    public async Task BR30_finance_asks_for_the_decision_about_one_invoice_at_once()
    {
        await using var simulator = Simulator(TimeProvider.System, Random.Shared);
        await using var host = Host(simulator.Server.CreateHandler());
        var (company, _) = await CreateSellerAsync();
        await EnterKeyAsync(company);
        var invoice = await PostAsync(company);
        using var finance = ClientFor(host, company.Tenant, "Finance");
        await ShouldBeConflictAsync(await CheckAsync(finance, invoice), "invoicing.e_invoice_not_sent");
        await AttemptAsync(host);
        (await StatusAsync(await CheckAsync(finance, invoice))).ShouldBe("Sent");

        using var control = simulator.CreateClient();
        (await control.PostAsync($"/simulator/invoices/{(await ReadAsync(company, invoice)).SalesInvoiceId}/reject", null, Ct)).EnsureSuccessStatusCode();
        (await StatusAsync(await CheckAsync(finance, invoice))).ShouldBe("Rejected");
        (await StatusAsync(await CheckAsync(finance, invoice))).ShouldBe("Rejected");

        (await ReadAsync(company, invoice)).DecisionComment.ShouldNotBeNull();
        using var stranger = ClientFor(host, Guid.NewGuid(), "Finance");
        (await CheckAsync(stranger, invoice)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await stranger.GetAsync(ReadingUrl, Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
        await FinishAsync(company);
    }

    [Theory]
    [InlineData(503, HttpStatusCode.ServiceUnavailable, "invoicing.sef_does_not_answer")]
    [InlineData(401, HttpStatusCode.BadGateway, "invoicing.sef_refused")]
    public async Task BR30_a_check_that_SEF_does_not_answer_changes_nothing(int sefStatus, HttpStatusCode expected, string code)
    {
        var sef = new FakeSef(_ => Accepted(1)) { Status = _ => Json((HttpStatusCode)sefStatus, "{}") };
        await using var host = Host(sef);
        var (company, _) = await CreateSellerAsync();
        await EnterKeyAsync(company);
        var invoice = await PostAsync(company);
        await AttemptAsync(host);
        using var finance = ClientFor(host, company.Tenant, "Finance");

        for (var i = 0; i < 4; i++) // the fourth meets an open circuit when nobody answers
        {
            var answer = await CheckAsync(finance, invoice);
            answer.StatusCode.ShouldBe(expected);
            (await answer.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("code").GetString().ShouldBe(code);
        }

        (await ReadAsync(company, invoice)).Status.ShouldBe("Sent");
        await FinishAsync(company);
    }

    /// <summary>The acceptance test of phase 3 (specification §8): 30 % of the requests fail, half before and half after the work is done.</summary>
    [Fact]
    public async Task BR24_BR27_BR30_with_30_percent_failures_every_invoice_arrives_once_and_gets_its_decision()
    {
        const int Invoices = 25;
        var clock = new MovingTimeProvider(DateTimeOffset.UtcNow.AddSeconds(30));
        await using var simulator = Simulator(
            clock, new Random(20261229), ("FailureRate", "0.15"), ("LostResponseRate", "0.15"), ("RejectionRate", "0.3"), ("DecisionDelaySeconds", "7200"));
        await using var host = Host(simulator.Server.CreateHandler(), clock);
        var (company, pib) = await CreateSellerAsync();
        await EnterKeyAsync(company);
        var posted = await PostManyAsync(company, Invoices);

        await AttemptForAsync(host, clock, TimeSpan.FromMinutes(40));
        clock.Now = Morning(clock, 2); // the decisions can fall on the day after the posting
        await AttemptForAsync(host, clock, TimeSpan.FromMinutes(40));

        var received = await ReceivedAsync(simulator, pib);
        received.Count.ShouldBe(Invoices);
        var decisions = received.ToDictionary(r => r.GetProperty("invoiceNumber").GetString()!, r => r.GetProperty("status").GetString() == "Approved" ? "Accepted" : "Rejected");
        var outcomes = new HashSet<string>();
        var failures = 0;
        foreach (var invoice in posted)
        {
            var read = await ReadAsync(company, invoice);
            read.Status.ShouldBe(decisions[read.InvoiceNo]);
            outcomes.Add(read.Status);
            failures += read.Attempts.Count(attempt => attempt.Outcome == "NoAnswer");
        }

        outcomes.Count.ShouldBe(2, "both decisions have to occur");
        failures.ShouldBeGreaterThan(4, "without failures the test proves nothing");
        await FinishAsync(company);
    }

    /// <summary>Without it, the test below could fail for every value because of another setting.</summary>
    [Fact]
    public void The_api_starts_with_valid_settings() => StartupValidation.Validate(
        (services, configuration) => services.AddEInvoicing(configuration).AddOutboxDispatcher(configuration), "EInvoicing:Timeout", "00:00:10");

    /// <summary>The API key is in every request, so it never goes unencrypted to another computer.</summary>
    [Theory]
    [InlineData("EInvoicing:BaseUrl", "")]
    [InlineData("EInvoicing:BaseUrl", "sef")]
    [InlineData("EInvoicing:BaseUrl", "http://efaktura.example")]
    [InlineData("EInvoicing:Timeout", "15")]
    [InlineData("EInvoicing:Timeout", "00:00:00")]
    [InlineData("EInvoicing:Timeout", "00:00:26")] // too close to the 30 seconds of Outbox:HandlerTimeout
    [InlineData("Outbox:HandlerTimeout", "00:00:19")]
    public void The_api_does_not_start_with_a_wrong_setting(string setting, string value)
    {
        Should.Throw<OptionsValidationException>(() => StartupValidation.Validate(
            (services, configuration) => services.AddEInvoicing(configuration), setting, value));
    }

    /// <summary>Without a folder the keys would be lost with the container, and every API key with them.</summary>
    [Fact]
    public void The_api_does_not_start_outside_development_without_a_folder_for_the_encryption_keys()
    {
        using var misconfigured = api.WithWebHostBuilder(builder => builder.UseEnvironment("Production")
            .UseSetting("Authentication:Jwt:Authority", "https://identity.example")
            .UseSetting("DataProtection:KeyDirectory", ""));

        Should.Throw<InvalidOperationException>(() => misconfigured.Server).Message.ShouldContain("DataProtection:KeyDirectory");
    }

    private SimulatorFactory Simulator(params (string Name, string Value)[] settings) =>
        Simulator(TimeProvider.System, Random.Shared, settings);

    private SimulatorFactory Simulator(TimeProvider clock, Random random, params (string Name, string Value)[] settings) =>
        new(api.SimulatorConnectionString, clock, random, settings);

    /// <summary>The same, at the time that the test sets: the pause during an outage goes by the clock of the API.</summary>
    private WebApplicationFactory<Program> Host(HttpMessageHandler sef, TimeProvider clock) =>
        Host(sef).WithWebHostBuilder(builder => builder.ConfigureTestServices(services => services.Replace(ServiceDescriptor.Singleton(clock))));

    /// <summary>The API with <paramref name="sef"/> at the other end of its connection to SEF.</summary>
    private WebApplicationFactory<Program> Host(HttpMessageHandler sef, params (string Name, string Value)[] settings) =>
        api.WithWebHostBuilder(builder =>
        {
            foreach (var (name, value) in settings)
            {
                builder.UseSetting(name, value);
            }

            builder.ConfigureTestServices(services => services.AddHttpClient("SefClient").ConfigurePrimaryHttpMessageHandler(() => sef));
        });

    /// <summary>One attempt for every message that is due so much later than now.</summary>
    private static Task AttemptAsync(WebApplicationFactory<Program> host, TimeSpan after = default, int maxAttempts = 8, TimeSpan? handlerTimeout = null) =>
        AttemptAsync(host, new FixedTimeProvider(DateTimeOffset.UtcNow + after), maxAttempts, handlerTimeout);

    /// <summary>The dispatcher as it runs, looking for messages every 5 seconds.</summary>
    private static async Task AttemptForAsync(WebApplicationFactory<Program> host, MovingTimeProvider clock, TimeSpan time)
    {
        for (var end = clock.Now + time; clock.Now < end; clock.Now = clock.Now.AddSeconds(5))
        {
            await AttemptAsync(host, clock);
        }
    }

    private static async Task AttemptAsync(WebApplicationFactory<Program> host, TimeProvider clock, int maxAttempts = 8, TimeSpan? handlerTimeout = null)
    {
        var processor = new OutboxProcessor(
            host.Services.GetRequiredService<IServiceScopeFactory>(),
            host.Services.GetServices<OutboxHandlerRegistration>(),
            clock,
            Options.Create(new OutboxOptions { MaxAttempts = maxAttempts, HandlerTimeout = handlerTimeout ?? TimeSpan.FromSeconds(30) }),
            NullLogger<OutboxProcessor>.Instance);
        while (await processor.ProcessNextAsync(Ct))
        {
        }
    }

    /// <summary>A company with its own PIB, because the simulator, like SEF, takes a number once from every seller.</summary>
    private async Task<(Company Company, string Pib)> CreateSellerAsync(string name = "Prodavac d.o.o.")
    {
        var company = await _orders.CreateCompanyAsync();
        string pib;
        do
        {
            pib = Random.Shared.Next(100_000_010, 1_000_000_000).ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
        while (!SerbianCompanyIds.IsValidTaxId(pib) || !Sellers.TryAdd(pib, true));

        await _invoices.EnterSellerAsync(company, new { name, taxId = pib, registrationNo = "17162543", address = "Ulica 2", postalCode = "21000", city = "Novi Sad" });
        return (company, pib);
    }

    private async Task<string> EnterKeyAsync(Company company)
    {
        var key = $"key-{company.Tenant}";
        using var admin = api.CreateClientFor(company.Tenant, "Admin");
        (await admin.PutAsJsonAsync(KeyUrl, new { apiKey = key }, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        return key;
    }

    private static HttpClient ClientFor(WebApplicationFactory<Program> host, Guid tenant, params string[] roles)
    {
        var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", TestTokens.For(tenant, roles));
        return client;
    }

    /// <summary>5:00 in Belgrade so many days later: the readings of 4:00 are due, at whatever hour the tests run.</summary>
    private static DateTimeOffset Morning(TimeProvider clock, int daysLater) =>
        BusinessCalendar.At(BusinessCalendar.Today(clock).AddDays(daysLater), new TimeOnly(5, 0));

    private static List<DateOnly> Days(DateOnly first, DateOnly last) =>
        Enumerable.Range(0, last.DayNumber - first.DayNumber + 1).Select(first.AddDays).ToList();

    private async Task<StatusReading> ReadingAsync(Company company)
    {
        using var client = api.CreateClientFor(company.Tenant, "Finance");
        return (await client.GetFromJsonAsync<StatusReading>(ReadingUrl, Ct))!;
    }

    private static Task<HttpResponseMessage> CheckAsync(HttpClient client, Guid invoiceId) =>
        client.PostAsync($"/api/invoicing/invoices/{invoiceId}/e-invoice/check-status", null, Ct);

    private static async Task<string?> StatusAsync(HttpResponseMessage response)
    {
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        return (await response.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("status").GetString();
    }

    private async Task<long> ScalarAsync(string sql, Company company)
    {
        await using var owner = NpgsqlDataSource.Create(api.OwnerConnectionString);
        await using var command = owner.CreateCommand(sql);
        command.Parameters.AddWithValue("tenant", company.Tenant);
        return (long)(await command.ExecuteScalarAsync(Ct))!;
    }

    private async Task<Guid> PostAsync(Company company, Guid? itemId = null)
    {
        using var finance = api.CreateClientFor(company.Tenant, "Finance");
        var order = await _invoices.ShippedOrderAsync(company, (itemId ?? await _invoices.CreateItemAsync(company, "BOLT", 1m, "Standard"), 1m));
        var posted = await InvoiceAsync(finance, order, null, (order.Lines[0].Id, 1m));
        posted.StatusCode.ShouldBe(HttpStatusCode.Created);
        return (await posted.Content.ReadFromJsonAsync<JsonElement>(Ct)).GetProperty("id").GetGuid();
    }

    private async Task<List<Guid>> PostManyAsync(Company company, int count)
    {
        var item = await _invoices.CreateItemAsync(company, $"ITEM-{Guid.NewGuid():N}"[..20], 1m, "Standard");
        var posted = new List<Guid>();
        for (var i = 0; i < count; i++)
        {
            posted.Add(await PostAsync(company, item));
        }

        return posted;
    }

    private static Task<HttpResponseMessage> ConfirmAsync(HttpClient client, Guid invoiceId) =>
        client.PostAsync($"/api/invoicing/invoices/{invoiceId}/e-invoice/confirm-not-received", null, Ct);

    private async Task<EInvoice> ReadAsync(Company company, Guid invoiceId)
    {
        using var client = api.CreateClientFor(company.Tenant, "Warehouse");
        return (await client.GetFromJsonAsync<EInvoice>($"/api/invoicing/invoices/{invoiceId}/e-invoice", Ct))!;
    }

    private static Task<HttpResponseMessage> SubmitAsync(HttpClient client, Guid invoiceId) =>
        client.PostAsync($"/api/invoicing/invoices/{invoiceId}/e-invoice/submit", null, Ct);

    private static async Task<List<JsonElement>> ReceivedAsync(SimulatorFactory simulator, string sellerPib)
    {
        using var control = simulator.CreateClient();
        return (await control.GetFromJsonAsync<List<JsonElement>>($"/simulator/invoices?sellerPib={sellerPib}", Ct))!;
    }

    /// <summary>Takes the message that is still waiting out of the way of the other tests.</summary>
    private Task FinishAsync(Company company) =>
        ExecuteAsync("UPDATE platform.outbox_messages SET processed_at = now() WHERE tenant_id = @tenant AND @value::uuid IS NULL AND processed_at IS NULL", company, null);

    private async Task ExecuteAsync(string sql, Company company, Guid? value)
    {
        await using var owner = NpgsqlDataSource.Create(api.OwnerConnectionString);
        await using var command = owner.CreateCommand(sql);
        command.Parameters.AddWithValue("tenant", company.Tenant);
        command.Parameters.AddWithValue("value", NpgsqlTypes.NpgsqlDbType.Uuid, (object?)value ?? DBNull.Value);
        await command.ExecuteNonQueryAsync(Ct);
    }

    private async Task<string> EncryptedKeyAsync(Guid tenant)
    {
        await using var owner = NpgsqlDataSource.Create(api.OwnerConnectionString);
        await using var command = owner.CreateCommand("SELECT encrypted FROM invoicing.e_invoicing_keys WHERE tenant_id = @tenant");
        command.Parameters.AddWithValue("tenant", tenant);
        return (string)(await command.ExecuteScalarAsync(Ct))!;
    }

    /// <summary>The text at every path, e.g. <c>Item/Name</c>; empty where there is nothing.</summary>
    private static string[] Texts(XElement element, params string[] paths) =>
        paths.Select(path => path.Split('/')
                .Aggregate((XElement?)element, (current, name) => current?.Elements().FirstOrDefault(child => child.Name.LocalName == name))?.Value ?? string.Empty)
            .ToArray();

    private static HttpResponseMessage Json(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage Accepted(long salesInvoiceId) =>
        Json(HttpStatusCode.OK, $$"""{"InvoiceId":1000001,"PurchaseInvoiceId":1000001,"SalesInvoiceId":{{salesInvoiceId}}}""");

    private static HttpResponseMessage Changes(params (long SalesInvoiceId, string Status)[] changes) =>
        Json(HttpStatusCode.OK, JsonSerializer.Serialize(changes.Select(change =>
            new { EventId = 1, Date = "2026-12-29T09:19:44.1400377", NewInvoiceStatus = change.Status, change.SalesInvoiceId, Comment = (string?)null })));

    /// <summary>Answers what the test says and keeps what it was sent by <see cref="Sellers"/>.</summary>
    private sealed class FakeSef(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        private readonly ConcurrentQueue<(Uri Url, string ApiKey, XElement Document)> _requests = new();

        public Func<HttpRequestMessage, HttpResponseMessage> Answer { get; set; } = answer;

        /// <summary>The changes of a day, by the API key and the day that is asked for. Other tests' companies ask too.</summary>
        public Func<string, DateOnly, HttpResponseMessage> Changes { get; set; } = (_, _) => EInvoiceTests.Changes();

        public Func<HttpRequestMessage, HttpResponseMessage> Status { get; set; } = _ => Json(HttpStatusCode.OK, """{"Status":"Sent"}""");

        /// <summary>The cancellation of an invoice. It has no document, only the id of the invoice and a reason.</summary>
        public Func<JsonElement, HttpResponseMessage> Cancel { get; set; } = _ => Json(HttpStatusCode.OK, """{"Status":"Storno"}""");

        public ConcurrentQueue<JsonElement> Cancellations { get; } = new();

        private readonly ConcurrentQueue<(string ApiKey, DateOnly Day)> _daysRead = new();

        public List<DateOnly> DaysReadWith(string apiKey) => _daysRead.Where(read => read.ApiKey == apiKey).Select(read => read.Day).ToList();

        public TimeSpan Delay { get; set; }

        public IReadOnlyList<Guid> RequestIds => _requests.Select(request => Guid.Parse(System.Web.HttpUtility.ParseQueryString(request.Url.Query)["requestId"]!)).ToList();

        public IEnumerable<string> Paths => _requests.Select(request => request.Url.AbsolutePath);

        public IEnumerable<string> ApiKeys => _requests.Select(request => request.ApiKey);

        public IEnumerable<XElement> Documents => _requests.Select(request => request.Document);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/sales-invoice/changes", StringComparison.Ordinal))
            {
                var apiKey = request.Headers.GetValues("ApiKey").Single();
                var day = DateOnly.Parse(System.Web.HttpUtility.ParseQueryString(request.RequestUri.Query)["date"]!, System.Globalization.CultureInfo.InvariantCulture);
                _daysRead.Enqueue((apiKey, day));
                return Changes(apiKey, day);
            }

            if (request.Method == HttpMethod.Get)
            {
                return Status(request);
            }

            if (path.EndsWith("/sales-invoice/storno", StringComparison.Ordinal))
            {
                var cancellation = await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken);
                Cancellations.Enqueue(cancellation);
                return Cancel(cancellation);
            }

            var document = XElement.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            if (!Sellers.ContainsKey(document.Element(Cac + "AccountingSupplierParty")!.Element(Cac + "Party")!.Element(Cbc + "EndpointID")!.Value))
            {
                return Json(HttpStatusCode.BadRequest, "{}");
            }

            _requests.Enqueue((request.RequestUri!, request.Headers.GetValues("ApiKey").Single(), document));
            await Task.Delay(Delay, cancellationToken);
            return Answer(request);
        }
    }
}
