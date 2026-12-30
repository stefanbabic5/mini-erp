using System.Security.Claims;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using MiniErp.Platform.Idempotency;
using MiniErp.Platform.Security;

namespace MiniErp.Invoicing.EInvoicing;

internal sealed record EInvoiceAttemptResponse(
    Guid RequestId, string RequestedBy, EInvoiceAttemptOutcome Outcome, int? HttpStatus, string? ErrorCode, string? Error, DateTimeOffset StartedAt, DateTimeOffset EndedAt);

internal sealed record EInvoiceResponse(
    EInvoiceKind Kind, Guid InvoiceId, string InvoiceNo, Guid? CreditMemoId, string? CreditMemoNo, EInvoiceStatus Status, long? SalesInvoiceId,
    string RequestedBy, DateTimeOffset UpdatedAt, DateTimeOffset? PausedSince, string? DecisionComment, DateTimeOffset? SettledAt, string? SettledBy,
    IReadOnlyList<EInvoiceAttemptResponse> Attempts)
{
    /// <summary>The one submission of <paramref name="ofDocument"/> with its attempts; null when there is none.</summary>
    public static async Task<EInvoiceResponse?> FindAsync(InvoicingDbContext db, IQueryable<EInvoiceSubmission> ofDocument, CancellationToken cancellationToken)
    {
        var s = await ofDocument.AsNoTracking().SingleOrDefaultAsync(cancellationToken);
        if (s is null)
        {
            return null;
        }

        var attempts = await db.EInvoiceAttempts.AsNoTracking()
            .Where(attempt => attempt.SubmissionId == s.Id)
            .OrderBy(attempt => attempt.Id)
            .Select(a => new EInvoiceAttemptResponse(a.RequestId, a.RequestedBy, a.Outcome, a.HttpStatus, a.ErrorCode, a.Error, a.StartedAt, a.EndedAt))
            .ToListAsync(cancellationToken);
        return new EInvoiceResponse(
            s.Kind, s.InvoiceId, s.InvoiceNo, s.CreditMemoId, s.CreditMemoNo, s.Status, s.SalesInvoiceId,
            s.RequestedBy, s.UpdatedAt, s.PausedSince, s.DecisionComment, s.SettledAt, s.SettledBy, attempts);
    }
}

/// <param name="InvoiceId">The invoice, or the one that the credit memo corrects.</param>
/// <param name="PausedSince">Since when it waits because SEF answers nobody (BR-29). It is sent, or asked about when it is sent already, by itself afterwards.</param>
/// <param name="DecisionComment">What the buyer wrote when they accepted or rejected it (BR-30).</param>
/// <param name="SettledAt">When a person confirmed that a credit memo that did not succeed is settled with the buyer (BR-34).</param>
internal sealed record EInvoiceSummaryResponse(
    EInvoiceKind Kind, Guid InvoiceId, string InvoiceNo, Guid? CreditMemoId, string? CreditMemoNo, EInvoiceStatus Status, long? SalesInvoiceId,
    string RequestedBy, DateTimeOffset UpdatedAt, DateTimeOffset? PausedSince, string? DecisionComment, DateTimeOffset? SettledAt, string? SettledBy)
{
    public static EInvoiceSummaryResponse From(EInvoiceSubmission s) =>
        new(s.Kind, s.InvoiceId, s.InvoiceNo, s.CreditMemoId, s.CreditMemoNo, s.Status, s.SalesInvoiceId,
            s.RequestedBy, s.UpdatedAt, s.PausedSince, s.DecisionComment, s.SettledAt, s.SettledBy);
}

/// <param name="Next">Pass it as <c>after</c> to get the next page; null on the last page.</param>
internal sealed record EInvoicePage(IReadOnlyList<EInvoiceSummaryResponse> EInvoices, Guid? Next);

/// <summary>The submission of an invoice and the one of a credit memo are in one table, and an id is only looked for as what it is.</summary>
internal static class EInvoiceQueries
{
    public static IQueryable<EInvoiceSubmission> OfInvoice(this IQueryable<EInvoiceSubmission> submissions, Guid invoiceId) =>
        submissions.Where(submission => submission.Id == invoiceId && submission.CreditMemoId == null);

    public static IQueryable<EInvoiceSubmission> OfCreditMemo(this IQueryable<EInvoiceSubmission> submissions, Guid creditMemoId) =>
        submissions.Where(submission => submission.CreditMemoId == creditMemoId);

    /// <summary><see cref="EInvoiceSubmission.CanChangeAtSef"/> in SQL.</summary>
    public static IQueryable<EInvoiceSubmission> CanChangeAtSef(this IQueryable<EInvoiceSubmission> submissions) =>
        submissions.Where(s => s.Status == EInvoiceStatus.Sent || (s.Kind == EInvoiceKind.CreditNote && s.Status == EInvoiceStatus.Accepted));
}

/// <summary>
/// The submission of a posted invoice to SEF (BR-27): <c>/api/invoicing/e-invoices</c> lists them, those of credit memos too,
/// <c>/api/invoicing/invoices/{id}/e-invoice</c> shows one with its attempts, <c>/submit</c> starts one that waits, and
/// <c>/confirm-not-received</c> sends an unanswered one as new. What the buyer decided: <see cref="EInvoiceStatusEndpoints"/>.
/// The same for a credit memo: <see cref="CreditMemoEInvoiceEndpoints"/>.
/// </summary>
internal static class EInvoiceEndpoints
{
    private const int DefaultLimit = 50;
    private const int MaxLimit = 100;

    public static RouteGroupBuilder MapEInvoiceEndpoints(this RouteGroupBuilder invoicing)
    {
        invoicing.MapGet("/e-invoices", ListAsync)
            .RequireAuthorization(Permissions.InvoicesRead)
            .WithName("ListEInvoices")
            .WithSummary("Submissions of invoices and credit memos to SEF, the newest document first, also only those with one status. Pass the previous page's 'next' as 'after' for the next page.");

        invoicing.MapGet("/invoices/{id:guid}/e-invoice", GetAsync)
            .RequireAuthorization(Permissions.InvoicesRead)
            .WithName("GetEInvoice")
            .WithSummary("How far the submission of an invoice has come, with every attempt. 404 for an invoice from before e-invoicing.");

        invoicing.MapPost("/invoices/{id:guid}/e-invoice/submit", SubmitAsync)
            .RequireAuthorization(Permissions.InvoicesWrite)
            .WithName("SubmitEInvoice")
            .WithSummary("Starts a submission that waits for the API key, was refused or got no answer. It is sent in the background.")
            .AcceptsIdempotencyKey();

        invoicing.MapPost("/invoices/{id:guid}/e-invoice/confirm-not-received", ConfirmNotReceivedAsync)
            .RequireAuthorization(Permissions.InvoicesWrite)
            .WithName("ConfirmEInvoiceNotReceived")
            .WithSummary("For an unanswered submission, after someone has looked at SEF and did not find the invoice: sends it as a new one. If SEF does have it, it can get it twice.")
            .AcceptsIdempotencyKey();

        return invoicing;
    }

    private static async Task<Ok<EInvoicePage>> ListAsync(
        InvoicingDbContext db, EInvoiceStatus? status, Guid? after, int? limit, CancellationToken cancellationToken)
    {
        var size = Math.Clamp(limit ?? DefaultLimit, 1, MaxLimit);

        var query = db.EInvoiceSubmissions.AsNoTracking();
        if (status is not null)
        {
            query = query.Where(submission => submission.Status == status);
        }

        if (after is { } cursor)
        {
            query = query.Where(submission => submission.Id.CompareTo(cursor) < 0); // UUIDv7: ordered by creation time
        }

        // One more than the page size tells whether another page follows.
        var rows = await query.OrderByDescending(submission => submission.Id).Take(size + 1).ToListAsync(cancellationToken);

        var page = rows.Take(size)
            .Select(EInvoiceSummaryResponse.From)
            .ToList();
        return TypedResults.Ok(new EInvoicePage(page, rows.Count > size ? rows[size - 1].Id : null));
    }

    private static async Task<Results<Ok<EInvoiceResponse>, NotFound>> GetAsync(Guid id, InvoicingDbContext db, CancellationToken cancellationToken) =>
        await EInvoiceResponse.FindAsync(db, db.EInvoiceSubmissions.OfInvoice(id), cancellationToken) is { } response
            ? TypedResults.Ok(response)
            : TypedResults.NotFound();

    private static Task<Results<NoContent, NotFound, ProblemHttpResult>> SubmitAsync(
        Guid id, InvoicingDbContext db, EInvoiceStarter starter, ClaimsPrincipal user, CancellationToken cancellationToken) =>
        starter.StartAsync(db.EInvoiceSubmissions.OfInvoice(id), user.Identity?.Name ?? string.Empty, confirmedNotReceived: false, cancellationToken);

    private static Task<Results<NoContent, NotFound, ProblemHttpResult>> ConfirmNotReceivedAsync(
        Guid id, InvoicingDbContext db, EInvoiceStarter starter, ClaimsPrincipal user, CancellationToken cancellationToken) =>
        starter.StartAsync(db.EInvoiceSubmissions.OfInvoice(id), user.Identity?.Name ?? string.Empty, confirmedNotReceived: true, cancellationToken);
}
