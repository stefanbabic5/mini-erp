namespace MiniErp.EInvoiceSimulator;

/// <summary>
/// Makes the API of SEF slow and unreliable, in the two ways that differ for the caller: a request that was
/// refused, and one that was carried out although its answer was lost. The caller cannot tell the second one
/// from a request that never arrived, which is where duplicates come from.
/// </summary>
internal sealed class PlannedFailures(RequestDelegate next, CurrentSettings current, Random random, ILogger<PlannedFailures> logger)
{
    public async Task InvokeAsync(HttpContext context)
    {
        var settings = current.Value;
        // One roll for both, so that the two rates are shares of all requests.
        var roll = random.NextDouble();
        if (roll < settings.FailureRate)
        {
            logger.LogInformation("Refused on purpose: {Method} {Path}", context.Request.Method, context.Request.Path);
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            await WaitAsync(settings, context);
        }
        else if (roll < settings.FailureRate + settings.LostResponseRate)
        {
            // The answer is written to nowhere, and then the connection is cut.
            context.Response.Body = Stream.Null;
            await next(context);
            logger.LogInformation("Answer lost on purpose: {Method} {Path}", context.Request.Method, context.Request.Path);
            await WaitAsync(settings, context);
            context.Abort();
        }
        else
        {
            // The work is done first and only its answer is late. A sender that stops waiting has sent the invoice.
            context.Response.OnStarting(() => WaitAsync(settings, context));
            await next(context);
        }
    }

    private static async Task WaitAsync(SimulatorSettings settings, HttpContext context) =>
        await Task.Delay(settings.LatencyMilliseconds, context.RequestAborted)
            .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing); // the sender has gone, nobody is waiting
}
