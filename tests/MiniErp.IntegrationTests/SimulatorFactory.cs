using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace MiniErp.IntegrationTests;

/// <summary>The e-invoice simulator (ADR-0020) in memory. It never fails and nobody decides, unless a test sets it so.</summary>
internal sealed class SimulatorFactory(string connectionString, TimeProvider clock, Random random, (string Name, string Value)[] settings)
    : WebApplicationFactory<EInvoiceSimulator.Program>
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Development");
        builder.UseSetting("ConnectionStrings:Simulator", connectionString);
        foreach (var (name, value) in new[]
        {
            ("FailureRate", "0"), ("LostResponseRate", "0"), ("RejectionRate", "0"),
            ("LatencyMilliseconds", "0"), ("DecisionDelaySeconds", "3600"),
        }.Concat(settings))
        {
            builder.UseSetting($"Simulator:{name}", value);
        }

        builder.ConfigureTestServices(services => services
            .Replace(ServiceDescriptor.Singleton(clock))
            .Replace(ServiceDescriptor.Singleton(random)));
    }
}
