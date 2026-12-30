using System.Collections.Concurrent;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MiniErp.Platform;
using MiniErp.Platform.Companies;
using MiniErp.Platform.Database;
using MiniErp.Platform.Outbox;
using MiniErp.Platform.Security;
using Shouldly;

namespace MiniErp.IntegrationTests;

/// <summary>
/// The transactional outbox (BR-24, ADR-0005, ADR-0019), with message types that exist only here. Every test
/// has its own type, so no test and no dispatcher of a running API takes another test's messages.
/// </summary>
public class OutboxTests(ApiFactory api)
{
    private readonly string _type = $"Test-{Guid.NewGuid()}";

    // Today, because a running dispatcher deletes what was processed more than 30 days ago in the shared database.
    private static readonly DateTimeOffset Noon = new(DateTime.UtcNow.Date.AddHours(12), TimeSpan.Zero);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 0)]
    public async Task BR24_a_message_is_saved_with_the_work_or_not_at_all(bool commit, int expected)
    {
        var tenant = Guid.NewGuid();
        await using var scope = TenantScope.For(api, tenant);

        await scope.Get<CrossModuleTransaction>().RunAsync(async () =>
        {
            await scope.Get<IOutbox>().AddAsync(_type, new { InvoiceId = tenant }, Ct);
            return commit;
        }, Ct);

        var messages = await MessagesAsync(tenant);
        messages.Count.ShouldBe(expected);
        messages.ShouldAllBe(message => message.Type == _type && message.Payload.Contains(tenant.ToString()) && message.Attempts == 0);
    }

    [Fact]
    public async Task BR24_a_message_cannot_be_added_outside_the_transaction_of_the_work()
    {
        await using var scope = TenantScope.For(api, Guid.NewGuid());

        await Should.ThrowAsync<InvalidOperationException>(() => scope.Get<IOutbox>().AddAsync(_type, new { }, Ct));
    }

    [Fact]
    public async Task BR24_a_message_is_processed_once_and_for_its_own_tenant()
    {
        var (alfa, beta) = (Guid.NewGuid(), Guid.NewGuid());
        await AddAsync(alfa);
        await AddAsync(beta);
        var handled = new ConcurrentBag<(Guid InPayload, Guid Current)>();
        var processor = Processor(Noon, (services, delivery) =>
        {
            handled.Add((TenantIn(delivery), services.GetRequiredService<ITenantContext>().TenantId));
            return Task.CompletedTask;
        });

        (await ProcessAllAsync(processor)).ShouldBe(2);

        handled.ShouldBe([(alfa, alfa), (beta, beta)], ignoreOrder: true);
        var message = (await MessagesAsync(alfa)).ShouldHaveSingleItem();
        (message.ProcessedAt, message.FailedAt, message.Attempts, message.LastError).ShouldBe((Noon, null, 1, null));
    }

    [Fact]
    public async Task BR24_parallel_dispatchers_never_process_the_same_message()
    {
        const int messages = 60;
        var tenant = Guid.NewGuid();
        for (var i = 0; i < messages; i++)
        {
            await AddAsync(tenant);
        }

        var handled = new ConcurrentBag<Guid>();
        var counts = await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => ProcessAllAsync(Processor(Noon, (_, delivery) =>
        {
            handled.Add(delivery.MessageId);
            return Task.CompletedTask;
        }))));

        counts.Sum().ShouldBe(messages);
        handled.Count.ShouldBe(messages);
        handled.ShouldBeUnique();
        (await MessagesAsync(tenant)).ShouldAllBe(message => message.ProcessedAt != null && message.Attempts == 1);
    }

    [Fact]
    public async Task BR24_a_failing_message_is_tried_eight_times_with_growing_pauses_and_then_fails()
    {
        var tenant = Guid.NewGuid();
        await AddAsync(tenant);
        var calls = 0;
        Task Fail(IServiceProvider services, OutboxDelivery delivery) => throw new InvalidOperationException($"Refused {++calls}.");

        var now = Noon;
        for (var attempt = 1; attempt < 8; attempt++)
        {
            (await Processor(now, Fail).ProcessNextAsync(Ct)).ShouldBeTrue();
            var waiting = (await MessagesAsync(tenant)).Single();
            (waiting.Attempts, waiting.FailedAt, waiting.LastError).ShouldBe((attempt, null, $"Refused {attempt}."));

            // 10 s, 20 s, 40 s ... and up to a fifth more, so messages that failed together do not return together.
            var pause = TimeSpan.FromSeconds(10 * Math.Pow(2, attempt - 1));
            (waiting.NextAttemptAt - now).ShouldBeInRange(pause, pause * 1.2);
            (await Processor(waiting.NextAttemptAt.AddMilliseconds(-1), Fail).ProcessNextAsync(Ct)).ShouldBeFalse();
            now = waiting.NextAttemptAt;
        }

        (await Processor(now, Fail).ProcessNextAsync(Ct)).ShouldBeTrue();
        var failed = (await MessagesAsync(tenant)).Single();
        (failed.Attempts, failed.FailedAt, failed.ProcessedAt, failed.LastError).ShouldBe((8, now, null, "Refused 8."));
        (await Processor(now.AddYears(1), Fail).ProcessNextAsync(Ct)).ShouldBeFalse();
        calls.ShouldBe(8);
    }

    [Fact]
    public async Task BR24_a_message_of_a_dispatcher_that_died_is_taken_again_after_its_lease_and_the_attempt_counts()
    {
        var tenant = Guid.NewGuid();
        await AddAsync(tenant);
        (await Processor(Noon, Succeed).ClaimAsync(Ct)).ShouldNotBeNull(); // and nothing more: the process is gone

        (await Processor(Noon.AddSeconds(59), Succeed).ProcessNextAsync(Ct)).ShouldBeFalse();
        (await Processor(Noon.AddSeconds(60), Succeed).ProcessNextAsync(Ct)).ShouldBeTrue();

        var message = (await MessagesAsync(tenant)).Single();
        (message.Attempts, message.ProcessedAt).ShouldBe((2, Noon.AddSeconds(60)));
    }

    /// <summary>Without this a message that kills the process would kill it for ever.</summary>
    [Fact]
    public async Task BR24_a_message_whose_every_attempt_died_fails_without_another_attempt()
    {
        var tenant = Guid.NewGuid();
        await AddAsync(tenant);
        for (var attempt = 0; attempt < 8; attempt++)
        {
            (await Processor(Noon.AddMinutes(attempt), Succeed).ClaimAsync(Ct)).ShouldNotBeNull();
        }

        var handled = false;
        await Processor(Noon.AddMinutes(8), (_, _) =>
        {
            handled = true;
            return Task.CompletedTask;
        }).ProcessNextAsync(Ct);

        handled.ShouldBeFalse();
        var message = (await MessagesAsync(tenant)).Single();
        (message.Attempts, message.FailedAt).ShouldBe((8, Noon.AddMinutes(8)));
        message.LastError.ShouldNotBeNull();
    }

    [Fact]
    public async Task BR24_an_attempt_that_ends_after_its_lease_does_not_overwrite_the_next_one()
    {
        var tenant = Guid.NewGuid();
        await AddAsync(tenant);

        // While the first attempt still runs, its lease ends and a second one succeeds. Then the first fails.
        var slow = Processor(Noon, async (_, _) =>
        {
            (await Processor(Noon.AddMinutes(1), Succeed).ProcessNextAsync(Ct)).ShouldBeTrue();
            throw new InvalidOperationException("Too late.");
        });
        await slow.ProcessNextAsync(Ct);

        var message = (await MessagesAsync(tenant)).Single();
        (message.ProcessedAt, message.Attempts, message.LastError).ShouldBe((Noon.AddMinutes(1), 2, null));
    }

    [Fact]
    public async Task BR24_an_attempt_that_takes_too_long_is_stopped_and_tried_again()
    {
        var tenant = Guid.NewGuid();
        await AddAsync(tenant);
        var options = new OutboxOptions { HandlerTimeout = TimeSpan.FromMilliseconds(100) };

        await Processor(Noon, (_, _, cancellationToken) => Task.Delay(Timeout.Infinite, cancellationToken), options).ProcessNextAsync(Ct);

        var message = (await MessagesAsync(tenant)).Single();
        (message.ProcessedAt, message.FailedAt, message.Attempts).ShouldBe((null, null, 1));
        message.LastError!.ShouldContain("did not finish");
    }

    /// <summary>The handler found out that it cannot work now, for a reason that is not the message's.</summary>
    [Fact]
    public async Task BR24_a_postponed_message_comes_back_when_the_handler_says_and_the_attempt_does_not_count()
    {
        var tenant = Guid.NewGuid();
        await AddAsync(tenant);
        var once = new OutboxOptions { MaxAttempts = 1 };
        Task Postpone(IServiceProvider services, OutboxDelivery delivery) => throw new OutboxPostponedException("The service is down.", TimeSpan.FromMinutes(5));

        await Processor(Noon, Postpone, once).ProcessNextAsync(Ct);
        await Processor(Noon.AddMinutes(5), Postpone, once).ProcessNextAsync(Ct);

        var waiting = (await MessagesAsync(tenant)).Single();
        (waiting.Attempts, waiting.NextAttemptAt, waiting.FailedAt, waiting.LastError).ShouldBe((0, Noon.AddMinutes(10), null, "The service is down."));
        (await Processor(Noon.AddMinutes(10), Succeed, once).ProcessNextAsync(Ct)).ShouldBeTrue();
        (await MessagesAsync(tenant)).Single().ProcessedAt.ShouldBe(Noon.AddMinutes(10));
    }

    /// <summary>The end of an attempt is saved apart from the handler's DbContexts, whatever state it left them in.</summary>
    [Fact]
    public async Task What_a_failed_handler_did_not_save_is_not_saved_with_the_end_of_its_attempt()
    {
        var tenant = Guid.NewGuid();
        await AddAsync(tenant);

        await Processor(Noon, (services, _) =>
        {
            services.GetRequiredService<PlatformDbContext>().BankAccounts.Add(new BankAccount("Unfinished", BankAccountTests.First, isMain: true));
            throw new InvalidOperationException("No.");
        }).ProcessNextAsync(Ct);

        (await MessagesAsync(tenant)).Single().LastError.ShouldBe("No.");
        await using var scope = TenantScope.For(api, tenant);
        (await scope.Get<PlatformDbContext>().BankAccounts.CountAsync(Ct)).ShouldBe(0);
    }

    [Fact]
    public async Task A_message_without_a_handler_waits_untouched()
    {
        var tenant = Guid.NewGuid();
        await AddAsync(tenant);
        var otherType = new OutboxHandlerRegistration($"Other-{_type}", _ => new TestHandler((_, _) => Task.CompletedTask));

        (await Processor(Noon, otherType).ProcessNextAsync(Ct)).ShouldBeFalse();

        (await MessagesAsync(tenant)).Single().Attempts.ShouldBe(0);
    }

    [Fact]
    public async Task Only_messages_processed_more_than_30_days_ago_are_deleted()
    {
        // The clean-up works on every tenant's messages, so the test moves the messages back, not its clock forward.
        var now = DateTimeOffset.UtcNow;
        var (old, recent, failed) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await AddAsync(old, now.AddDays(-32));
        await ProcessAllAsync(Processor(now.AddDays(-31), Succeed));
        await AddAsync(recent, now.AddDays(-30));
        await ProcessAllAsync(Processor(now.AddDays(-29), Succeed));
        await AddAsync(failed, now.AddDays(-60));
        await Processor(now.AddDays(-50), (_, _) => throw new InvalidOperationException("No."), new OutboxOptions { MaxAttempts = 1 }).ProcessNextAsync(Ct);

        await Processor(now, Succeed).DeleteOldAsync(Ct);

        (await MessagesAsync(old)).ShouldBeEmpty();
        (await MessagesAsync(recent)).ShouldHaveSingleItem();
        (await MessagesAsync(failed)).ShouldHaveSingleItem().FailedAt.ShouldNotBeNull();
    }

    [Fact]
    public async Task BR24_the_running_api_processes_messages_in_the_background()
    {
        var handled = new TaskCompletionSource<Guid>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var running = api.WithWebHostBuilder(builder => builder
            .UseSetting($"{OutboxOptions.Section}:PollInterval", "00:00:00.1")
            // Without the handlers of the modules: this dispatcher would take the messages of other tests.
            .ConfigureTestServices(services => services.RemoveAll<OutboxHandlerRegistration>().AddHostedService<OutboxDispatcher>().AddSingleton(new OutboxHandlerRegistration(_type, provider => new TestHandler((_, _) =>
            {
                handled.TrySetResult(provider.GetRequiredService<ITenantContext>().TenantId);
                return Task.CompletedTask;
            })))));
        _ = running.Server;
        var tenant = Guid.NewGuid();

        await AddAsync(tenant, DateTimeOffset.UtcNow);

        (await handled.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct)).ShouldBe(tenant);
    }

    [Fact]
    public async Task The_dispatcher_deletes_old_messages_and_goes_on_after_a_round_that_failed()
    {
        var now = DateTimeOffset.UtcNow;
        var (old, waiting) = (Guid.NewGuid(), Guid.NewGuid());
        await AddAsync(old, now.AddDays(-32));
        await ProcessAllAsync(Processor(now.AddDays(-31), Succeed));
        await AddAsync(waiting, now.AddMinutes(-1));

        // The first clean-up and the first claim fail, as when PostgreSQL cannot be reached for a moment.
        var scopes = new FailingScopeFactory(api.Services.GetRequiredService<IServiceScopeFactory>(), failures: 2);
        using var dispatcher = Dispatcher(scopes, () => Task.CompletedTask);
        await dispatcher.StartAsync(Ct);

        var deadline = DateTimeOffset.UtcNow.AddSeconds(10);
        while (DateTimeOffset.UtcNow < deadline
            && ((await MessagesAsync(old)).Count > 0 || (await MessagesAsync(waiting)).Single().ProcessedAt is null))
        {
            await Task.Delay(50, Ct);
        }

        await dispatcher.StopAsync(Ct);
        scopes.Failures.ShouldBe(2);
        (await MessagesAsync(old)).ShouldBeEmpty();
        (await MessagesAsync(waiting)).Single().ProcessedAt.ShouldNotBeNull();
    }

    /// <summary>PostgreSQL stores no NUL character and no half of a surrogate pair, and an error can bring both.</summary>
    [Fact]
    public async Task BR24_every_error_text_can_be_saved()
    {
        var tenant = Guid.NewGuid();
        await AddAsync(tenant);
        var error = "\0" + new string('x', OutboxMessage.MaxErrorLength - 1) + "\U0001F600 and more, with a lone half \uD83D";

        await Processor(Noon, (_, _) => throw new InvalidOperationException(error)).ProcessNextAsync(Ct);
        (await MessagesAsync(tenant)).Single().LastError.ShouldBe(new string('x', OutboxMessage.MaxErrorLength - 1));

        await Processor(Noon.AddMinutes(1), (_, _) => throw new InvalidOperationException("Half \uD83D of a pair.")).ProcessNextAsync(Ct);
        (await MessagesAsync(tenant)).Single().LastError.ShouldBe("Half \uFFFD of a pair.");
    }

    [Fact]
    public async Task BR24_a_message_above_a_lowered_limit_fails_and_keeps_its_last_error()
    {
        var tenant = Guid.NewGuid();
        await AddAsync(tenant);
        Task Refuse(IServiceProvider services, OutboxDelivery delivery) => throw new InvalidOperationException("The service answered 503.");
        await Processor(Noon, Refuse).ProcessNextAsync(Ct);
        await Processor(Noon.AddMinutes(1), Refuse).ProcessNextAsync(Ct);

        await Processor(Noon.AddMinutes(2), Succeed, new OutboxOptions { MaxAttempts = 1 }).ProcessNextAsync(Ct);

        var message = (await MessagesAsync(tenant)).Single();
        (message.Attempts, message.FailedAt).ShouldBe((2, Noon.AddMinutes(2)));
        message.LastError!.ShouldContain("The service answered 503.");
        message.LastError!.ShouldContain("may have been done"); // the last attempt may have ended without being saved
    }

    [Fact]
    public async Task BR24_a_message_that_fails_twice_without_an_end_says_so_once()
    {
        var tenant = Guid.NewGuid();
        await AddAsync(tenant);
        var once = new OutboxOptions { MaxAttempts = 1 };
        async Task DieAndFailAsync(DateTimeOffset now)
        {
            (await Processor(now, Succeed, once).ClaimAsync(Ct)).ShouldNotBeNull();
            await Processor(now.AddMinutes(1), Succeed, once).ProcessNextAsync(Ct);
        }

        await DieAndFailAsync(Noon);
        var first = (await MessagesAsync(tenant)).Single();
        using var finance = api.CreateClientFor(tenant, "Finance");
        (await finance.PostAsync($"{OutboxEndpointTests.Url}/{first.Id}/restart", null, Ct)).EnsureSuccessStatusCode();
        await DieAndFailAsync(Noon.AddDays(1)); // the restart made it due now, by the clock of the API

        var second = (await MessagesAsync(tenant)).Single();
        second.FailedAt.ShouldNotBeNull();
        second.LastError.ShouldBe(first.LastError);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // a library may report the cancelled call as its own error
    public async Task BR24_an_attempt_interrupted_by_a_shutdown_does_not_count(bool wrapped)
    {
        var tenant = Guid.NewGuid();
        await AddAsync(tenant);
        using var stopping = new CancellationTokenSource();

        await Processor(Noon, async (_, _, cancellationToken) =>
        {
            await stopping.CancelAsync();
            try
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
            catch (OperationCanceledException exception) when (wrapped)
            {
                throw new HttpRequestException("The request failed.", exception);
            }
        }, new OutboxOptions { MaxAttempts = 1 }).ProcessNextAsync(stopping.Token);

        var message = (await MessagesAsync(tenant)).Single();
        (message.Attempts, message.NextAttemptAt, message.FailedAt, message.LastError).ShouldBe((0, Noon, null, null)); // due at once
    }

    /// <summary>A bare number is a number of days in a .NET time span.</summary>
    [Theory]
    [InlineData("PollInterval", "60")]
    [InlineData("HandlerTimeout", "60")]
    [InlineData("PollInterval", "00:00:00")]
    [InlineData("MaxAttempts", "0")]
    [InlineData("MaxAttempts", "31")]
    public void The_api_does_not_start_with_a_setting_out_of_range(string setting, string value)
    {
        Should.Throw<OptionsValidationException>(() => StartupValidation.Validate(
            (services, configuration) => services.AddOutboxDispatcher(configuration), $"{OutboxOptions.Section}:{setting}", value));
    }

    [Fact]
    public async Task Old_messages_are_deleted_also_while_there_is_work()
    {
        var now = DateTimeOffset.UtcNow;
        var (old, waiting) = (Guid.NewGuid(), Guid.NewGuid());
        await AddAsync(old, now.AddDays(-32));
        await ProcessAllAsync(Processor(now.AddDays(-31), Succeed));
        await AddAsync(waiting, now.AddMinutes(-1));
        var oldAtFirstWork = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);

        using var dispatcher = Dispatcher(api.Services.GetRequiredService<IServiceScopeFactory>(), async () =>
            oldAtFirstWork.TrySetResult((await MessagesAsync(old)).Count));
        await dispatcher.StartAsync(Ct);

        (await oldAtFirstWork.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct)).ShouldBe(0);
        await dispatcher.StopAsync(Ct);
    }

    [Fact]
    public async Task Old_messages_are_deleted_every_hour_also_when_the_outbox_is_never_empty()
    {
        var clock = new MovingTimeProvider(DateTimeOffset.UtcNow);
        var old = Guid.NewGuid();
        await AddAsync(Guid.NewGuid(), clock.Now.AddMinutes(-2));
        await AddAsync(Guid.NewGuid(), clock.Now.AddMinutes(-1));
        var handled = 0;
        var oldAtSecondWork = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);

        using var dispatcher = Dispatcher(api.Services.GetRequiredService<IServiceScopeFactory>(), async () =>
        {
            if (++handled == 1)
            {
                // The clean-up at the start is over. One more message gets old, and an hour passes.
                await AddAsync(old, clock.Now.AddDays(-32));
                await ProcessAllAsync(Processor(clock.Now.AddDays(-31), Succeed));
                clock.Now = clock.Now.AddMinutes(61);
                return;
            }

            oldAtSecondWork.TrySetResult((await MessagesAsync(old)).Count);
        }, clock);
        await dispatcher.StartAsync(Ct);

        (await oldAtSecondWork.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct)).ShouldBe(0);
        await dispatcher.StopAsync(Ct);
    }

    [Fact]
    public async Task A_clean_up_that_fails_does_not_hold_up_the_messages()
    {
        await AddAsync(Guid.NewGuid(), DateTimeOffset.UtcNow.AddMinutes(-1));
        var handled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        // Only the clean-up fails, and the next round is an hour away: the message must be handled in this one.
        var scopes = new FailingScopeFactory(api.Services.GetRequiredService<IServiceScopeFactory>(), failures: 1);
        using var dispatcher = Dispatcher(scopes, () =>
        {
            handled.TrySetResult();
            return Task.CompletedTask;
        }, pollInterval: TimeSpan.FromHours(1));
        await dispatcher.StartAsync(Ct);

        await handled.Task.WaitAsync(TimeSpan.FromSeconds(10), Ct);
        await dispatcher.StopAsync(Ct);
    }

    private static Task Succeed(IServiceProvider services, OutboxDelivery delivery) => Task.CompletedTask;

    private static Guid TenantIn(OutboxDelivery delivery) =>
        System.Text.Json.JsonDocument.Parse(delivery.Payload).RootElement.GetProperty("tenant").GetGuid();

    private OutboxProcessor Processor(DateTimeOffset now, Func<IServiceProvider, OutboxDelivery, Task> handle, OutboxOptions? options = null) =>
        Processor(now, (services, delivery, _) => handle(services, delivery), options);

    private OutboxProcessor Processor(
        DateTimeOffset now, Func<IServiceProvider, OutboxDelivery, CancellationToken, Task> handle, OutboxOptions? options) =>
        Processor(now, new OutboxHandlerRegistration(_type, services => new TestHandler((delivery, ct) => handle(services, delivery, ct))), options);

    private OutboxProcessor Processor(DateTimeOffset now, OutboxHandlerRegistration handler, OutboxOptions? options = null) => new(
        api.Services.GetRequiredService<IServiceScopeFactory>(),
        [handler],
        new FixedTimeProvider(now),
        Options.Create(options ?? new OutboxOptions()),
        NullLogger<OutboxProcessor>.Instance);

    /// <summary>A dispatcher as the API runs it, by default with the real clock.</summary>
    private OutboxDispatcher Dispatcher(IServiceScopeFactory scopes, Func<Task> handle, TimeProvider? clock = null, TimeSpan? pollInterval = null)
    {
        var options = Options.Create(new OutboxOptions { PollInterval = pollInterval ?? TimeSpan.FromMilliseconds(50) });
        clock ??= TimeProvider.System;
        var handler = new OutboxHandlerRegistration(_type, _ => new TestHandler((_, _) => handle()));
        var processor = new OutboxProcessor(scopes, [handler], clock, options, NullLogger<OutboxProcessor>.Instance);
        return new OutboxDispatcher(processor, clock, options, NullLogger<OutboxDispatcher>.Instance);
    }

    private static async Task<int> ProcessAllAsync(OutboxProcessor processor)
    {
        var count = 0;
        while (await processor.ProcessNextAsync(Ct))
        {
            count++;
        }

        return count;
    }

    /// <summary>A message of the test's type, as a posting would leave it.</summary>
    private async Task AddAsync(Guid tenant, DateTimeOffset? occurredAt = null)
    {
        await using var scope = TenantScope.For(api, tenant);
        var db = scope.Get<PlatformDbContext>();
        db.OutboxMessages.Add(new OutboxMessage(_type, $$"""{"tenant":"{{tenant}}"}""", occurredAt ?? Noon));
        await db.SaveChangesAsync(Ct);
    }

    private sealed class FailingScopeFactory(IServiceScopeFactory inner, int failures) : IServiceScopeFactory
    {
        public int Failures { get; private set; }

        public IServiceScope CreateScope()
        {
            if (Failures < failures)
            {
                Failures++;
                throw new InvalidOperationException("Not reachable.");
            }

            return inner.CreateScope();
        }
    }

    private sealed class TestHandler(Func<OutboxDelivery, CancellationToken, Task> handle) : IOutboxHandler
    {
        public Task HandleAsync(OutboxDelivery delivery, CancellationToken cancellationToken) => handle(delivery, cancellationToken);
    }

    private async Task<List<OutboxMessage>> MessagesAsync(Guid tenant)
    {
        await using var scope = TenantScope.For(api, tenant);
        return await scope.Get<PlatformDbContext>().OutboxMessages.AsNoTracking().OrderBy(message => message.Id).ToListAsync(Ct);
    }
}
