using System.Collections.Concurrent;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace MiniErp.IntegrationTests.Web;

/// <summary>Stands in for the API in the tests of MiniErp.Web: a small server that remembers what reached it.</summary>
internal sealed class StandInApi : IAsyncDisposable
{
    private readonly WebApplication _app;

    private StandInApi()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        _app = builder.Build();
        _app.Run(async context =>
        {
            using var body = new StreamReader(context.Request.Body);
            Requests.Enqueue(new ReceivedRequest(
                context.Request.Method,
                context.Request.Path + context.Request.QueryString,
                context.Request.Headers.ToDictionary(header => header.Key, header => header.Value.ToString(), StringComparer.OrdinalIgnoreCase),
                await body.ReadToEndAsync()));

            context.Response.StatusCode = StatusCodes.Status201Created;
            context.Response.Headers.ETag = "\"7\"";
            await context.Response.WriteAsJsonAsync(new { from = "the API" });
        });
    }

    public string Url => _app.Urls.First();

    public ConcurrentQueue<ReceivedRequest> Requests { get; } = new();

    public static async Task<StandInApi> StartAsync()
    {
        var api = new StandInApi();
        await api._app.StartAsync();
        return api;
    }

    public async ValueTask DisposeAsync() => await _app.DisposeAsync();

    internal sealed record ReceivedRequest(string Method, string Address, IReadOnlyDictionary<string, string> Headers, string Body);
}
