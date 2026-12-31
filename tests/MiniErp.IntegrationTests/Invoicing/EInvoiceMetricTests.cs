using System.Net;
using System.Net.Http.Json;
using MiniErp.IntegrationTests.Sales;
using MiniErp.IntegrationTests.Telemetry;
using Shouldly;

namespace MiniErp.IntegrationTests.Invoicing;

public partial class EInvoiceTests
{
    private const string SubmissionDuration = "mini_erp.invoicing.submission_duration";

    [Fact]
    public async Task How_long_a_submission_took_is_measured_from_the_posting_over_all_attempts()
    {
        using var simulator = Simulator(("LostResponseRate", "1"));
        var clock = new MovingTimeProvider(DateTimeOffset.UtcNow);
        await using var host = Host(simulator.Server.CreateHandler(), clock);
        using var measured = new CollectedMeasurements(host.Services);
        var (company, _) = await CreateSellerAsync();
        await EnterKeyAsync(company);
        var invoice = await PostAsync(company);
        clock.Now = DateTimeOffset.UtcNow;
        await AttemptAsync(host, clock);
        measured.All.ShouldBeEmpty();

        using var control = simulator.CreateClient();
        (await control.PatchAsJsonAsync("/simulator/settings", new { lostResponseRate = 0 }, Ct)).StatusCode.ShouldBe(HttpStatusCode.OK);
        clock.Now = clock.Now.AddMinutes(1);
        await AttemptAsync(host, clock);
        await AttemptAsync(host, clock);

        (await ReadAsync(company, invoice)).Status.ShouldBe("Sent");
        var (name, seconds, tags) = measured.All.ShouldHaveSingleItem();
        name.ShouldBe(SubmissionDuration);
        seconds.ShouldBeInRange(60, 90);
        tags.ShouldBe(new Dictionary<string, object?> { ["document"] = "Invoice" });
    }

    [Fact]
    public async Task A_submission_whose_saving_is_repeated_is_measured_once()
    {
        var sef = new FakeSef(_ => throw new HttpRequestException("The answer was lost."));
        var clock = new MovingTimeProvider(DateTimeOffset.UtcNow);
        await using var host = Host(sef, clock);
        using var measured = new CollectedMeasurements(host.Services);
        var (company, _) = await CreateSellerAsync();
        await EnterKeyAsync(company);
        var invoice = await PostAsync(company);
        clock.Now = DateTimeOffset.UtcNow;
        await AttemptAsync(host, clock);
        clock.Now = clock.Now.AddMinutes(1);
        // The row changes while SEF has the repeated request: before it, the attempt itself writes to the row.
        var change = new TaskCompletionSource<SalesOrderTestData.OpenTransaction>();
        sef.Answer = _ =>
        {
            change.SetResult(_orders.OpenTransactionAsync(
                "UPDATE invoicing.e_invoice_submissions SET updated_at = updated_at WHERE id = @id AND tenant_id = @tenant", invoice, company.Tenant).GetAwaiter().GetResult());
            return Accepted(1);
        };

        var attempt = AttemptAsync(host, clock);
        await using var changed = await change.Task.WaitAsync(TimeSpan.FromSeconds(20), Ct);
        (await _orders.WaitUntilBlockedByAsync(changed.Connection.ProcessID, attempt)).ShouldNotBeNull("the attempt should be waiting for the row of the submission");
        sef.Answer = _ => Accepted(1); // for the question about the status
        await changed.CommitAsync(Ct);
        await attempt;

        (await ReadAsync(company, invoice)).Status.ShouldBe("Sent");
        measured.All.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task Every_kind_of_document_is_measured_as_its_own()
    {
        using var simulator = Simulator();
        await using var host = Host(simulator.Server.CreateHandler());
        using var measured = new CollectedMeasurements(host.Services);

        var cancelled = await SellAsync(host, "Sent");
        await CreditOkAsync(cancelled, 10m);
        await AttemptAsync(host);
        var corrected = await SellAsync(host, "Accepted", simulator);
        await CreditOkAsync(corrected, 3m);
        await AttemptAsync(host);

        measured.All.ShouldAllBe(m => m.Name == SubmissionDuration && m.Value >= 0);
        measured.All.Select(m => m.Tags["document"]).ShouldBe(["Invoice", "Cancellation", "Invoice", "CreditNote"]);
    }
}
