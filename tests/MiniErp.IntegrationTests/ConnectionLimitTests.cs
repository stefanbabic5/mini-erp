using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MiniErp.Platform.Database;
using Npgsql;
using Shouldly;

namespace MiniErp.IntegrationTests;

/// <summary>
/// PostgreSQL refuses connections above its own limit, and a refused one is a 500. With a limit below that, a request
/// waits for a free connection instead. The number comes from the load test (load/README.md).
/// </summary>
public class ConnectionLimitTests
{
    [Theory]
    [InlineData("Host=localhost;Database=mini_erp", 30)]
    [InlineData("Host=localhost;Database=mini_erp;Maximum Pool Size=12", 12)]
    [InlineData("Host=localhost;Database=mini_erp;MaxPoolSize=12", 12)]
    public void The_pool_has_a_limit_that_the_connection_string_can_change(string connectionString, int expected)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:MiniErp"] = connectionString })
            .Build();
        using var services = new ServiceCollection().AddMiniErpDatabase(configuration).BuildServiceProvider();

        var used = services.GetRequiredService<NpgsqlDataSource>().ConnectionString;

        new NpgsqlConnectionStringBuilder(used).MaxPoolSize.ShouldBe(expected);
    }
}
