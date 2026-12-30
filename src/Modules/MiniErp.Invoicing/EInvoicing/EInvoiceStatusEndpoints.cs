using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using MiniErp.Platform.Idempotency;
using MiniErp.Platform.Security;

namespace MiniErp.Invoicing.EInvoicing;

/// <param name="ReadUntil">The last day whose decisions are read. Later ones follow when their day is over.</param>
/// <param name="LastReadAt">Null until the first day was read.</param>
/// <param name="Error">Why the last reading failed. It is repeated every day until it succeeds.</param>
internal sealed record EInvoiceStatusReadingResponse(DateOnly ReadUntil, DateTimeOffset? LastReadAt, string? Error);

/// <summary>
/// What the buyers decided (BR-30): it is read every day by itself. <c>/api/invoicing/e-invoices/status-reading</c> shows how
/// far, and <c>/api/invoicing/invoices/{id}/e-invoice/check-status</c> asks SEF about one invoice at once.
/// </summary>
internal static class EInvoiceStatusEndpoints
{
    public static RouteGroupBuilder MapEInvoiceStatusEndpoints(this RouteGroupBuilder invoicing)
    {
        invoicing.MapGet("/e-invoices/status-reading", GetReadingAsync)
            .RequireAuthorization(Permissions.InvoicesRead)
            .WithName("GetEInvoiceStatusReading")
            .WithSummary("Until which day the decisions of the buyers are read, and why the last reading failed. 404 until an API key is entered.");

        invoicing.MapPost("/invoices/{id:guid}/e-invoice/check-status", CheckAsync)
            .RequireAuthorization(Permissions.InvoicesWrite)
            .WithName("CheckEInvoiceStatus")
            .WithSummary("Asks SEF now whether the buyer has decided about a sent invoice, instead of waiting for the next morning.")
            .AcceptsIdempotencyKey();

        return invoicing;
    }

    private static async Task<Results<Ok<EInvoiceStatusReadingResponse>, NotFound>> GetReadingAsync(InvoicingDbContext db, CancellationToken cancellationToken) =>
        await db.EInvoiceStatusReadings.AsNoTracking().SingleOrDefaultAsync(cancellationToken) is { } reading
            ? TypedResults.Ok(new EInvoiceStatusReadingResponse(reading.NextDay.AddDays(-1), reading.LastReadAt, reading.Error))
            : TypedResults.NotFound();

    private static Task<Results<Ok<EInvoiceSummaryResponse>, NotFound, ProblemHttpResult>> CheckAsync(
        Guid id, InvoicingDbContext db, EInvoiceStatusChecker checker, CancellationToken cancellationToken) =>
        checker.CheckAsync(db.EInvoiceSubmissions.OfInvoice(id), cancellationToken);
}
