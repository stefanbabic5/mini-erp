namespace MiniErp.Web;

/// <summary>
/// Stands between the browser and the API (ADR-0033): <c>dotnet run --project src/MiniErp.Web</c>. It serves the UI, logs
/// the user in and forwards requests under <c>/api</c>. It holds no business logic and knows the API only over HTTP.
/// </summary>
internal sealed class Program
{
    private static async Task Main(string[] args)
    {
        var builder = WebApplication.CreateBuilder(args);
        var settings = WebSettings.From(builder.Configuration);

        builder.AddObservability();
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddProblemDetails();
        builder.Services.AddLogin(settings);
        builder.Services.AddApiForwarding();

        var app = builder.Build();

        app.UseExceptionHandler();
        app.UseStatusCodePages(); // a 401 or 502 without a body gets a Problem Details body, like those of the API
        app.UseSecurityHeaders();
        app.UseCsrfProtection();
        app.UseStaticFiles();
        app.UseAuthentication();
        app.UseAuthorization();

        app.MapLogin();
        app.MapApiForwarding(settings);
        app.MapFallbackToFile("index.html"); // the address of every screen gives the same page, which shows the screen

        await app.RunAsync();
    }
}
