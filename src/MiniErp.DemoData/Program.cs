using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace MiniErp.DemoData;

/// <summary>
/// Fills the demo companies Alfa and Beta through the running API: <c>dotnet run --project src/MiniErp.DemoData</c>.
/// Other addresses can be given: first the API's, then Keycloak's. For local development only: it logs in with
/// the passwords of the demo users, which exist only in the development realm.
/// </summary>
internal static class Program
{
    private static readonly TimeSpan LongestWait = TimeSpan.FromMinutes(1);

    private static async Task<int> Main(string[] args)
    {
        var api = new Uri(args.ElementAtOrDefault(0) ?? "http://localhost:5100");
        var keycloak = new Uri(args.ElementAtOrDefault(1) ?? "http://localhost:8180");

        // A program that is starting may accept a connection and not answer. Then the request is given up and sent again.
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };

        try
        {
            // Both may still be starting.
            await WaitForAsync(http, new Uri(api, "/health/ready"), "the API (dotnet run --project src/MiniErp.Api)", LongestWait);
            await WaitForAsync(http, new Uri(keycloak, "/realms/mini-erp"), "Keycloak (docker compose up -d)", LongestWait);

            return await WriteCompaniesAsync(async company =>
            {
                var tokens = new Dictionary<string, string>();
                foreach (var role in new[] { "admin", "sales", "warehouse", "finance" })
                {
                    var user = $"{company.UserPrefix}.{role}";
                    tokens[user] = await LogInAsync(http, keycloak, user);
                }

                var writer = new DemoDataWriter(user => CreateClient(api, tokens[user]), Console.Out);
                await writer.WriteAsync(company, CancellationToken.None);
            }, Console.Error);
        }
        catch (Exception exception) when (exception is DemoDataException or HttpRequestException or TaskCanceledException)
        {
            await Console.Error.WriteLineAsync(exception.Message);
            return 1;
        }
    }

    /// <summary>A company whose data the API refuses does not keep the next one from getting its own. Returns the exit code.</summary>
    internal static async Task<int> WriteCompaniesAsync(Func<DemoCompany, Task> write, TextWriter errors)
    {
        var exitCode = 0;
        foreach (var company in new[] { DemoCompany.Alfa, DemoCompany.Beta })
        {
            try
            {
                await write(company);
            }
            catch (DemoDataException exception)
            {
                await errors.WriteLineAsync($"{company.Name}: not finished. {exception.Message}");
                exitCode = 1;
            }
        }

        return exitCode;
    }

    private static HttpClient CreateClient(Uri api, string token) => new()
    {
        BaseAddress = api,
        DefaultRequestHeaders = { Authorization = new AuthenticationHeaderValue("Bearer", token) },
    };

    private static async Task<string> LogInAsync(HttpClient http, Uri keycloak, string user)
    {
        // The development client, which takes a user name and a password directly (ADR-0006).
        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "password",
            ["client_id"] = "mini-erp-dev",
            ["username"] = user,
            ["password"] = "dev-password",
        });
        using var response = await http.PostAsync(new Uri(keycloak, "/realms/mini-erp/protocol/openid-connect/token"), form);
        if (!response.IsSuccessStatusCode)
        {
            throw new DemoDataException($"Keycloak did not log in {user}: {(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}");
        }

        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("access_token").GetString()!;
    }

    internal static async Task WaitForAsync(HttpClient http, Uri address, string what, TimeSpan longestWait)
    {
        var giveUpAt = DateTimeOffset.UtcNow + longestWait;
        while (!await AnswersAsync(http, address))
        {
            if (DateTimeOffset.UtcNow > giveUpAt)
            {
                throw new DemoDataException($"{address} is not ready. Start {what} first.");
            }

            await Task.Delay(TimeSpan.FromSeconds(1));
        }
    }

    private static async Task<bool> AnswersAsync(HttpClient http, Uri address)
    {
        try
        {
            using var response = await http.GetAsync(address);
            return response.IsSuccessStatusCode;
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException)
        {
            return false;
        }
    }
}
