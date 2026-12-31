using System.Diagnostics;
using System.Net.Sockets;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MiniErp.Platform;
using MiniErp.Platform.Database;
using MiniErp.Platform.Outbox;
using OpenTelemetry.Trace;
using Shouldly;

namespace MiniErp.IntegrationTests.Telemetry;

/// <summary>The traces of background work (ADR-0028). Every test has its own message type.</summary>
public sealed class OutboxTraceTests : IDisposable
{
    private static readonly ActivitySource TestSource = new("MiniErp.Tests");

    private readonly string _type = $"Test-{Guid.NewGuid()}";
    private readonly Guid _tenant = Guid.NewGuid();
    private readonly CollectedSpans _spans = new();
    private readonly ApiFactory _api;
    private readonly WebApplicationFactory<Program> _host;

    public OutboxTraceTests(ApiFactory api)
    {
        _api = api;
        _host = api.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.ConfigureOpenTelemetryTracerProvider(tracing => tracing.AddSource(TestSource.Name).AddProcessor(_spans))));
        _ = _host.Server;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        _host.Dispose();
        _spans.Dispose();
    }

    [Fact]
    public async Task Every_attempt_is_a_span_in_the_trace_of_the_work_that_left_the_message()
    {
        var work = await LeaveMessageAsync(notBefore: null);

        await ProcessAsync(() => throw new InvalidOperationException("Broken on purpose."));
        await ProcessAsync(() => Task.CompletedTask, later: TimeSpan.FromMinutes(1));

        var attempts = Attempts();
        attempts.Count.ShouldBe(2);
        attempts.ShouldAllBe(a => a.TraceId == work.TraceId && a.ParentSpanId == work.SpanId && a.Kind == ActivityKind.Consumer);
        attempts.ShouldAllBe(a => _tenant.ToString().Equals(a.GetTagItem("TenantId")));
        attempts.Select(a => (a.GetTagItem("outbox.attempt"), a.Status)).ShouldBe([(1, ActivityStatusCode.Error), (2, ActivityStatusCode.Unset)]);
        attempts[0].StatusDescription.ShouldBe("Broken on purpose.");
    }

    /// <summary>The daily reading leaves a message for the next day, every day: one trace would never end.</summary>
    [Fact]
    public async Task Work_that_is_planned_for_later_begins_a_trace_of_its_own()
    {
        var work = await LeaveMessageAsync(DateTimeOffset.UtcNow.AddHours(5));

        await ProcessAsync(() => Task.CompletedTask, later: TimeSpan.FromHours(6));

        var attempt = Attempts().ShouldHaveSingleItem();
        attempt.TraceId.ShouldNotBe(work.TraceId);
        attempt.ParentSpanId.ShouldBe(default);
    }

    /// <summary>The older format of .NET has no fixed length. A posting must not fail because of it.</summary>
    [Fact]
    public async Task A_span_with_an_id_that_is_not_W3C_does_not_stop_the_work()
    {
        using (new Activity("old").SetIdFormat(ActivityIdFormat.Hierarchical).SetParentId($"|{new string('a', 100)}.").Start())
        {
            await using var scope = TenantScope.For(_api, _tenant);
            var outbox = scope.Get<IOutbox>();
            (await scope.Get<CrossModuleTransaction>().RunAsync(async () =>
            {
                await outbox.AddAsync(_type, new { }, Ct);
                return true;
            }, Ct)).ShouldBe(CrossModuleOutcome.Committed);
        }

        await ProcessAsync(() => Task.CompletedTask);

        Attempts().ShouldHaveSingleItem().ParentSpanId.ShouldBe(default);
    }

    [Fact]
    public async Task A_postponed_attempt_is_not_an_error()
    {
        await LeaveMessageAsync(notBefore: null);

        await ProcessAsync(() => throw new OutboxPostponedException("SEF answers nobody.", TimeSpan.FromMinutes(1)));

        Attempts().ShouldHaveSingleItem().Status.ShouldBe(ActivityStatusCode.Unset);
    }

    /// <summary>The dispatcher looks every few seconds. A trace for every look would bury the others.</summary>
    [Fact]
    public async Task Looking_for_messages_leaves_no_trace()
    {
        Activity.Current = null;
        await Processor(() => Task.CompletedTask, TimeSpan.Zero).ClaimAsync(Ct);

        // Tests that run at the same time may look for messages inside a span of theirs, so only a trace of its own counts.
        _spans.Where(s => s.ParentSpanId == default && s.GetTagItem("db.query.text") is string sql && sql.Contains("SKIP LOCKED", StringComparison.Ordinal))
            .ShouldBeEmpty();
    }

    /// <summary>Npgsql has spans for opened connections too, and while PostgreSQL is down every look tries to open one.</summary>
    [Fact]
    public async Task Looking_for_messages_while_the_database_is_down_leaves_no_trace()
    {
        var database = $"down-{Guid.NewGuid()}";
        await using var host = _api.WithWebHostBuilder(builder => builder
            .UseSetting("ConnectionStrings:MiniErp", $"Host=localhost;Port=1;Database={database};Username=nobody")
            .ConfigureTestServices(services => services.ConfigureOpenTelemetryTracerProvider(tracing => tracing.AddProcessor(_spans))));
        Activity.Current = null;

        var error = await Should.ThrowAsync<Exception>(() => Processor(() => Task.CompletedTask, TimeSpan.Zero, host).ClaimAsync(Ct));

        error.GetBaseException().ShouldBeAssignableTo<SocketException>();
        _spans.Where(s => s.DisplayName.Contains(database, StringComparison.Ordinal) || database.Equals(s.GetTagItem("db.namespace"))).ShouldBeEmpty();
    }

    [Fact]
    public async Task An_attempt_whose_end_cannot_be_saved_is_an_error()
    {
        await LeaveMessageAsync(notBefore: null);
        await using var host = _api.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.ConfigureDbContext<PlatformDbContext>(options => options.AddInterceptors(new TelemetryIdentityTests.FailingSave()))));
        Activity.Current = null;

        await Should.ThrowAsync<IOException>(() => Processor(() => Task.CompletedTask, TimeSpan.Zero, host).ProcessNextAsync(Ct));

        Attempts().ShouldHaveSingleItem().Status.ShouldBe(ActivityStatusCode.Error);
    }

    private IReadOnlyList<Activity> Attempts() => _spans.Where(s => _type.Equals(s.GetTagItem("outbox.message_type")));

    /// <summary>Work inside a span, as in a request, which leaves a message in the outbox.</summary>
    private async Task<Activity> LeaveMessageAsync(DateTimeOffset? notBefore)
    {
        await using var scope = TenantScope.For(_api, _tenant);
        var outbox = scope.Get<IOutbox>();
        using var work = TestSource.StartActivity("work").ShouldNotBeNull();
        await scope.Get<CrossModuleTransaction>().RunAsync(async () =>
        {
            await (notBefore is { } time ? outbox.AddAsync(_type, new { }, time, Ct) : outbox.AddAsync(_type, new { }, Ct));
            return true;
        }, Ct);
        return work;
    }

    private async Task ProcessAsync(Func<Task> handle, TimeSpan later = default)
    {
        Activity.Current = null; // the dispatcher runs outside of any request
        (await Processor(handle, later).ProcessNextAsync(Ct)).ShouldBeTrue();
    }

    private OutboxProcessor Processor(Func<Task> handle, TimeSpan later, WebApplicationFactory<Program>? host = null) => new(
        (host ?? _host).Services.GetRequiredService<IServiceScopeFactory>(),
        [new OutboxHandlerRegistration(_type, _ => new Handler(handle))],
        new FixedTimeProvider(DateTimeOffset.UtcNow + later),
        Options.Create(new OutboxOptions()),
        NullLogger<OutboxProcessor>.Instance);

    private sealed class Handler(Func<Task> handle) : IOutboxHandler
    {
        public Task HandleAsync(OutboxDelivery delivery, CancellationToken cancellationToken) => handle();
    }
}
