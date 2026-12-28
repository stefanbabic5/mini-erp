using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace MiniErp.Platform.Outbox;

public static class OutboxRegistration
{
    /// <summary>Starts the dispatcher with the API. The migrator registers modules too, but must not dispatch.</summary>
    public static IServiceCollection AddOutboxDispatcher(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<OutboxOptions>()
            .Bind(configuration.GetSection(OutboxOptions.Section))
            .Validate(
                options => options.IsValid,
                $"{OutboxOptions.Section}: PollInterval and HandlerTimeout must be more than zero and at most an hour (hh:mm:ss), and MaxAttempts between 1 and 30.")
            .ValidateOnStart();

        services.AddSingleton<OutboxProcessor>();
        services.AddHostedService<OutboxDispatcher>();
        return services;
    }
}
