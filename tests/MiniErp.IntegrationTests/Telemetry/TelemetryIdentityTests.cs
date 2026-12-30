using System.Diagnostics;
using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using MiniErp.Platform;
using MiniErp.Platform.Outbox;
using OpenTelemetry.Trace;
using Shouldly;

namespace MiniErp.IntegrationTests.Telemetry;

/// <summary>Every log entry, and the span of a request, says for which tenant and user it was written (specification §9).</summary>
public class TelemetryIdentityTests(ApiFactory api)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_log_entry_of_a_request_carries_the_tenant_and_the_user_of_the_token()
    {
        var logs = new CollectedLogs();
        await using var host = Host(logs, (context, logger) => logger.LogInformation("In the request {Path}", context.Request.Path));
        var tenant = Guid.NewGuid();
        var token = TestTokens.For(tenant, "Sales");

        await SendAsync(host, token);

        var entry = logs.Entries.Single(e => e.Message.StartsWith("In the request", StringComparison.Ordinal));
        entry.Scope["TenantId"].ShouldBe(tenant);
        entry.Scope["UserId"].ShouldBe(new JsonWebToken(token).Subject);
    }

    /// <summary>The entry a person looks for first. It is written outside of everything that runs after the authentication.</summary>
    [Fact]
    public async Task The_log_entry_of_an_unhandled_exception_carries_them_too()
    {
        var logs = new CollectedLogs();
        await using var host = Host(logs, (_, _) => throw new InvalidOperationException("Broken on purpose."));
        var tenant = Guid.NewGuid();
        var token = TestTokens.For(tenant, "Sales");

        (await SendAsync(host, token)).ShouldBe(HttpStatusCode.InternalServerError);

        var entry = logs.Entries.Single(e => e.Level == LogLevel.Error && e.Category.Contains("ExceptionHandler", StringComparison.Ordinal));
        entry.Scope["TenantId"].ShouldBe(tenant);
        entry.Scope["UserId"].ShouldBe(new JsonWebToken(token).Subject);
    }

    [Fact]
    public async Task A_refused_request_is_logged_with_its_user()
    {
        var logs = new CollectedLogs();
        await using var host = Host(logs, (_, _) => { });
        var tenant = Guid.NewGuid();
        var token = TestTokens.For(tenant, "Warehouse");

        (await SendAsync(host, token, "/api/platform/number-series")).ShouldBe(HttpStatusCode.Forbidden);

        var entry = logs.Entries.First(e => e.Category.StartsWith("Microsoft.AspNetCore.Authorization", StringComparison.Ordinal));
        entry.Scope["TenantId"].ShouldBe(tenant);
        entry.Scope["UserId"].ShouldBe(new JsonWebToken(token).Subject);
    }

    [Fact]
    public async Task A_request_without_a_token_is_logged_without_them()
    {
        var logs = new CollectedLogs();
        await using var host = Host(logs, (_, _) => { });

        (await SendAsync(host, token: null)).ShouldBe(HttpStatusCode.Unauthorized);

        var entry = logs.Entries.First(e => e.Category.StartsWith("Microsoft.AspNetCore.Authorization", StringComparison.Ordinal));
        entry.Scope.Keys.ShouldNotContain("TenantId");
        entry.Scope.Keys.ShouldNotContain("UserId");
    }

    [Fact]
    public async Task The_span_of_a_request_carries_the_tenant_and_the_user()
    {
        using var spans = new CollectedSpans();
        await using var host = api.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.ConfigureOpenTelemetryTracerProvider(tracing => tracing.AddProcessor(spans))));
        var tenant = Guid.NewGuid();
        var token = TestTokens.For(tenant, "Sales");

        await SendAsync(host, token);

        var span = await spans.SingleAsync(s => s.Kind == ActivityKind.Server && tenant.ToString().Equals(s.GetTagItem("TenantId")), Ct);
        span.GetTagItem("UserId").ShouldBe(new JsonWebToken(token).Subject);
    }

    [Fact]
    public async Task A_log_entry_of_background_work_carries_the_tenant_and_the_message()
    {
        var logs = new CollectedLogs();
        using var factory = LoggerFactory.Create(builder => builder.AddProvider(logs));
        var tenant = Guid.NewGuid();
        var message = await AddMessageAsync(tenant);

        (await Processor(api.Services, message.Type, factory).ProcessNextAsync(Ct)).ShouldBeTrue();

        // Of the handler, and of the processor about the failed attempt.
        logs.Entries.Select(entry => entry.Category).ShouldBe(["Handler", typeof(OutboxProcessor).FullName!]);
        logs.Entries.ShouldAllBe(entry => entry.Scope["TenantId"]!.Equals(tenant) && entry.Scope["OutboxMessageId"]!.Equals(message.Id));
    }

    /// <summary>The dispatcher logs this failure too, but it does not know the message.</summary>
    [Fact]
    public async Task An_attempt_whose_end_cannot_be_saved_is_logged_with_the_tenant_and_the_message()
    {
        var logs = new CollectedLogs();
        using var factory = LoggerFactory.Create(builder => builder.AddProvider(logs));
        await using var host = api.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.ConfigureDbContext<PlatformDbContext>(options => options.AddInterceptors(new FailingSave()))));
        var tenant = Guid.NewGuid();
        var message = await AddMessageAsync(tenant);

        await Should.ThrowAsync<IOException>(() => Processor(host.Services, message.Type, factory).ProcessNextAsync(Ct));

        var entry = logs.Entries.Single(e => e.Message.Contains("could not be saved", StringComparison.Ordinal));
        entry.Level.ShouldBe(LogLevel.Error);
        (entry.Scope["TenantId"], entry.Scope["OutboxMessageId"]).ShouldBe((tenant, message.Id));
    }

    internal sealed class FailingSave : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default) =>
            throw new IOException("The database is gone.");
    }

    private async Task<OutboxMessage> AddMessageAsync(Guid tenant)
    {
        var message = new OutboxMessage($"Test-{Guid.NewGuid()}", "{}", DateTimeOffset.UtcNow);
        await using var scope = TenantScope.For(api, tenant);
        var db = scope.Get<PlatformDbContext>();
        db.OutboxMessages.Add(message);
        await db.SaveChangesAsync(Ct);
        return message;
    }

    private static OutboxProcessor Processor(IServiceProvider services, string type, ILoggerFactory logs) => new(
        services.GetRequiredService<IServiceScopeFactory>(),
        [new OutboxHandlerRegistration(type, _ => new Handler(logs.CreateLogger("Handler")))],
        TimeProvider.System,
        Options.Create(new OutboxOptions()),
        logs.CreateLogger<OutboxProcessor>());

    private sealed class Handler(ILogger logger) : IOutboxHandler
    {
        public Task HandleAsync(OutboxDelivery delivery, CancellationToken cancellationToken)
        {
            logger.LogInformation("In the handler");
            throw new InvalidOperationException("Broken on purpose.");
        }
    }

    /// <summary>The API, in which a request that no endpoint takes ends in <paramref name="handle"/>, after the whole pipeline.</summary>
    private WebApplicationFactory<Program> Host(CollectedLogs logs, Action<HttpContext, ILogger> handle) =>
        api.WithWebHostBuilder(builder => builder
            .UseSetting("Logging:LogLevel:Microsoft.AspNetCore.Authorization", "Information") // says why a request was refused
            .ConfigureTestServices(services => services
                .AddSingleton<ILoggerProvider>(logs)
                .AddSingleton<IStartupFilter>(new LastMiddleware(handle))));

    private static async Task<HttpStatusCode> SendAsync(WebApplicationFactory<Program> host, string? token, string url = "/no-such-endpoint")
    {
        using var client = host.CreateClient();
        if (token is not null)
        {
            client.DefaultRequestHeaders.Authorization = new("Bearer", token);
        }

        return (await client.GetAsync(url, Ct)).StatusCode;
    }

    /// <summary>Middleware that a start-up filter adds after <c>next</c> runs behind the pipeline of Program.cs.</summary>
    private sealed class LastMiddleware(Action<HttpContext, ILogger> handle) : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            next(app);
            app.Run(context =>
            {
                handle(context, context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("Test"));
                return Task.CompletedTask;
            });
        };
    }
}
