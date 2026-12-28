using Microsoft.AspNetCore.Http.HttpResults;

namespace MiniErp.EInvoiceSimulator;

/// <summary>What SEF does not have: seeing what arrived, deciding as the buyer, and changing the behaviour.</summary>
internal static class ControlEndpoints
{
    public static void MapControlEndpoints(this IEndpointRouteBuilder app)
    {
        var control = app.MapGroup("/simulator").WithTags("Simulator");

        control.MapGet("/settings", (CurrentSettings settings) => settings.Value);
        control.MapPatch("/settings", ChangeSettings);

        control.MapGet("/invoices", (string? sellerPib, string? invoiceNumber, InvoiceStore invoices, CancellationToken cancellationToken) =>
            invoices.ListAsync(sellerPib, invoiceNumber, cancellationToken));
        control.MapPost("/invoices/{salesInvoiceId:long}/approve", (long salesInvoiceId, InvoiceStore invoices, CancellationToken cancellationToken) =>
            DecideAsync(salesInvoiceId, InvoiceStatus.Approved, invoices, cancellationToken));
        control.MapPost("/invoices/{salesInvoiceId:long}/reject", (long salesInvoiceId, InvoiceStore invoices, CancellationToken cancellationToken) =>
            DecideAsync(salesInvoiceId, InvoiceStatus.Rejected, invoices, cancellationToken));
    }

    private static Results<Ok<SimulatorSettings>, ProblemHttpResult> ChangeSettings(SettingsChange change, CurrentSettings settings) =>
        settings.Change(change) is { } error
            ? TypedResults.Problem(error, statusCode: StatusCodes.Status400BadRequest)
            : TypedResults.Ok(settings.Value);

    private static async Task<Results<Ok<StoredInvoice>, NotFound, ProblemHttpResult>> DecideAsync(
        long salesInvoiceId, InvoiceStatus decision, InvoiceStore invoices, CancellationToken cancellationToken)
    {
        var decided = await invoices.DecideAsync(salesInvoiceId, decision, cancellationToken);
        if (await invoices.FindAsync(salesInvoiceId, cancellationToken) is not { } invoice)
        {
            return TypedResults.NotFound();
        }

        return decided
            ? TypedResults.Ok(invoice)
            : TypedResults.Problem($"The invoice is already {invoice.Status}.", statusCode: StatusCodes.Status409Conflict);
    }
}
