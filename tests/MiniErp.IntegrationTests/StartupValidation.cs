using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace MiniErp.IntegrationTests;

/// <summary>
/// The check of the settings that a host makes before it starts (<c>ValidateOnStart</c>). Without a host: one that refuses
/// to start disposes itself, and WebApplicationFactory then sometimes reports that instead of the wrong setting.
/// </summary>
internal static class StartupValidation
{
    /// <summary>With the given setting changed; the others are valid.</summary>
    public static void Validate(Action<IServiceCollection, IConfiguration> register, string setting, string value)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection([new("EInvoicing:BaseUrl", "https://sef.example")])
            .AddInMemoryCollection([new(setting, value)]).Build();
        var services = new ServiceCollection();
        register(services, configuration);
        using var provider = services.BuildServiceProvider();
        provider.GetRequiredService<IStartupValidator>().Validate();
    }
}
