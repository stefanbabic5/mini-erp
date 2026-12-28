using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace MiniErp.Platform.Outbox;

public static class OutboxRegistration
{
    /// <summary>Lets <typeparamref name="THandler"/> do the work of the messages of <paramref name="type"/>.</summary>
    public static IServiceCollection AddOutboxHandler<THandler>(this IServiceCollection services, string type)
        where THandler : class, IOutboxHandler
    {
        services.AddScoped<THandler>();
        services.AddSingleton(new OutboxHandlerRegistration(type, provider => provider.GetRequiredService<THandler>()));
        return services;
    }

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
