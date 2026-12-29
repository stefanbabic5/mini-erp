using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using MiniErp.Platform.Database;
using MiniErp.Platform.Http;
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

    private static async Task<Results<Ok<EInvoiceSummaryResponse>, NotFound, ProblemHttpResult>> CheckAsync(
        Guid id,
        InvoicingDbContext db,
        EInvoicingKeyReader keys,
        SefClient sef,
        SefCircuits circuits,
        CrossModuleTransaction transaction,
        IdempotentResponse idempotentResponse,
        TimeProvider clock,
        CancellationToken cancellationToken)
    {
        var found = await db.EInvoiceSubmissions.AsNoTracking().SingleOrDefaultAsync(s => s.InvoiceId == id, cancellationToken);
        if (found is null)
        {
            return TypedResults.NotFound();
        }

        if (found.Status is not (EInvoiceStatus.Sent or EInvoiceStatus.Accepted or EInvoiceStatus.Rejected))
        {
            return Problem(
                StatusCodes.Status409Conflict, "invoicing.e_invoice_not_sent", "SEF does not have the invoice, as far as we know.",
                $"The submission is {found.Status}. Only for a sent invoice can the buyer have decided (BR-30).");
        }

        // SEF is asked with no transaction open: the answer can take as long as EInvoicing:Timeout.
        SefAnswer.Status? status = null;
        if (found.Status == EInvoiceStatus.Sent)
        {
            if (await keys.FindAsync(cancellationToken) is not { } apiKey)
            {
                return Problem(StatusCodes.Status409Conflict, "invoicing.e_invoicing_key_missing", "There is no usable API key of SEF.", EInvoicingKeyReader.Unreadable);
            }

            var answer = await circuits.Status.SendAsync(() => sef.ReadStatusAsync(apiKey, found.SalesInvoiceId!.Value, cancellationToken), cancellationToken);
            switch (answer)
            {
                case SefAnswer.Status given:
                    status = given;
                    break;
                case SefAnswer.Refused refused:
                    return Problem(StatusCodes.Status502BadGateway, "invoicing.sef_refused", "SEF refused to give the status.", refused.Message);
                default:
                    return Problem(
                        StatusCodes.Status503ServiceUnavailable, "invoicing.sef_does_not_answer", "SEF does not answer at the moment.",
                        "Try again later. The decision is also read by itself, the morning after it was made.");
            }
        }

        Ok<EInvoiceSummaryResponse>? result = null;
        var outcome = await transaction.RunAsync(async () =>
        {
            await transaction.JoinAsync(db, cancellationToken);
            var submission = await db.EInvoiceSubmissions.SingleAsync(s => s.InvoiceId == id, cancellationToken);
            if (status is not null)
            {
                submission.Resume();
                submission.Decide(status.Value, status.Comment, clock.GetUtcNow());
                await db.SaveChangesAsync(cancellationToken);
            }

            result = TypedResults.Ok(EInvoiceSummaryResponse.From(submission));
            await idempotentResponse.StoreAsync(result, cancellationToken);
            return true;
        }, cancellationToken);

        return outcome == CrossModuleOutcome.Committed ? result! : ConcurrencyHeaders.ConcurrentUpdate();
    }

    private static ProblemHttpResult Problem(int statusCode, string code, string title, string detail) =>
        TypedResults.Problem(statusCode: statusCode, title: title, detail: detail, extensions: new Dictionary<string, object?> { ["code"] = code });
}
