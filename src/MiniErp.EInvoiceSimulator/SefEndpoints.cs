using System.Globalization;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;

namespace MiniErp.EInvoiceSimulator;

/// <summary>
/// The part of the public API of SEF that a sender needs, with the paths, parameters and names of its
/// documentation of 2 July 2026. What the documentation does not say is decided in ADR-0020.
/// </summary>
internal static class SefEndpoints
{
    public const string PathPrefix = "/api/publicApi";

    private const int MaxKeyLength = 100;

    private static readonly TimeZoneInfo Belgrade = TimeZoneInfo.FindSystemTimeZoneById("Europe/Belgrade");

    // In SEF the invoice has one id for the seller and another for the buyer. The difference shows a sender
    // that keeps the wrong one.
    private const long PurchaseIdOffset = 1_000_000;

    public static void MapSefEndpoints(this IEndpointRouteBuilder app)
    {
        var sef = app.MapGroup(PathPrefix).WithTags("SEF").AddEndpointFilter(RequireApiKeyAsync);
        sef.MapPost("/sales-invoice/ubl", SubmitAsync).Accepts<string>("application/xml");
        sef.MapGet("/sales-invoice", GetAsync);
        sef.MapPost("/sales-invoice/changes", ListChangesAsync);
        sef.MapPost("/sales-invoice/storno", CancelAsync);
    }

    // Every key is accepted and stands for one sender, so a key needs no registration.
    private static async ValueTask<object?> RequireApiKeyAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var apiKey = context.HttpContext.Request.Headers["ApiKey"].ToString();
        return string.IsNullOrWhiteSpace(apiKey) || apiKey.Length > MaxKeyLength
            ? TypedResults.Unauthorized()
            : await next(context);
    }

    private static async Task<Results<Ok<SubmittedInvoice>, BadRequest<SefError>, UnauthorizedHttpResult>> SubmitAsync(
        HttpRequest request,
        [FromHeader(Name = "ApiKey")] string? apiKey,
        string? requestId,
        InvoiceStore invoices,
        CurrentSettings settings,
        Random random,
        TimeProvider clock,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(requestId) || requestId.Length > MaxKeyLength || requestId.Any(char.IsControl))
        {
            return Refused(new Refusal("SimulatorInvalidRequestId", $"requestId is mandatory, with at most {MaxKeyLength} characters."));
        }

        var (invoice, refusal) = await UblInvoice.ReadAsync(request.Body, cancellationToken);
        if (invoice is null)
        {
            return Refused(refusal!);
        }

        var now = clock.GetUtcNow();
        var decision = random.NextDouble() < settings.Value.RejectionRate ? InvoiceStatus.Rejected : InvoiceStatus.Approved;
        var (id, notAdded) = await invoices.AddAsync(
            new NewInvoice(apiKey!, requestId, invoice, now, decision, now.AddSeconds(settings.Value.DecisionDelaySeconds)),
            cancellationToken);

        return id is { } salesInvoiceId
            ? TypedResults.Ok(new SubmittedInvoice(salesInvoiceId + PurchaseIdOffset, salesInvoiceId + PurchaseIdOffset, salesInvoiceId))
            : Refused(notAdded!);
    }

    private static async Task<Results<Ok<SalesInvoice>, NotFound, UnauthorizedHttpResult>> GetAsync(
        [FromHeader(Name = "ApiKey")] string? apiKey,
        long invoiceId,
        InvoiceStore invoices,
        CancellationToken cancellationToken) =>
        await invoices.FindAsync(apiKey!, invoiceId, cancellationToken) is { } invoice
            ? TypedResults.Ok(new SalesInvoice(invoice.Status, invoice.SalesInvoiceId, CommentOn(invoice.Status), invoice.StatusChangedAt))
            : TypedResults.NotFound();

    /// <summary>Cancels a sent, approved or rejected invoice. The request has no id, so a repeat is refused: the invoice is cancelled already.</summary>
    private static async Task<Results<Ok<SalesInvoice>, BadRequest<SefError>, UnauthorizedHttpResult>> CancelAsync(
        [FromHeader(Name = "ApiKey")] string? apiKey,
        Cancellation cancellation,
        InvoiceStore invoices,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(cancellation.StornoComment))
        {
            return Refused(new Refusal("StornoCommentNotDefined", "stornoComment is mandatory."));
        }

        if (await invoices.CancelAsync(apiKey!, cancellation.InvoiceId, cancellationToken) is { } refusal)
        {
            return Refused(refusal);
        }

        var invoice = (await invoices.FindAsync(apiKey!, cancellation.InvoiceId, cancellationToken))!;
        return TypedResults.Ok(new SalesInvoice(invoice.Status, invoice.SalesInvoiceId, cancellation.StornoComment, invoice.StatusChangedAt));
    }

    /// <summary>
    /// The changes of one day that is over. The documentation names neither the time zone of a day nor what happens with
    /// today or an older day; here it is Belgrade, today is refused, and a day more than a month ago is empty.
    /// </summary>
    private static async Task<Results<Ok<List<ChangedInvoice>>, BadRequest<SefError>, UnauthorizedHttpResult>> ListChangesAsync(
        [FromHeader(Name = "ApiKey")] string? apiKey,
        string? date,
        InvoiceStore invoices,
        TimeProvider clock,
        CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, Belgrade).DateTime);
        if (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) || day >= today)
        {
            return Refused(new Refusal("SimulatorInvalidDate", "date is mandatory, as yyyy-MM-dd, and in the past."));
        }

        if (day < today.AddMonths(-1))
        {
            return TypedResults.Ok(new List<ChangedInvoice>());
        }

        var changes = await invoices.ListChangesAsync(apiKey!, StartOf(day), StartOf(day.AddDays(1)), cancellationToken);
        return TypedResults.Ok(changes
            .Select(change => new ChangedInvoice(
                change.EventId, TimeZoneInfo.ConvertTime(change.ChangedAt, Belgrade).DateTime, change.Status, change.SalesInvoiceId, CommentOn(change.Status)))
            .ToList());
    }

    private static DateTimeOffset StartOf(DateOnly day) => new(TimeZoneInfo.ConvertTimeToUtc(day.ToDateTime(TimeOnly.MinValue), Belgrade), TimeSpan.Zero);

    private static string? CommentOn(InvoiceStatus status) => status == InvoiceStatus.Rejected ? "The simulated buyer rejected the invoice." : null;

    private static BadRequest<SefError> Refused(Refusal refusal) => TypedResults.BadRequest(new SefError(refusal.Message, refusal.Code));

    private sealed record Cancellation(long InvoiceId, string? StornoNumber, string? StornoComment);

    // SEF writes names with a capital letter, ASP.NET Core with a small one unless told otherwise.
    private sealed record SubmittedInvoice(
        [property: JsonPropertyName("InvoiceId")] long InvoiceId,
        [property: JsonPropertyName("PurchaseInvoiceId")] long PurchaseInvoiceId,
        [property: JsonPropertyName("SalesInvoiceId")] long SalesInvoiceId);

    private sealed record SalesInvoice(
        [property: JsonPropertyName("Status")] InvoiceStatus Status,
        [property: JsonPropertyName("InvoiceId")] long InvoiceId,
        [property: JsonPropertyName("Comment")] string? Comment,
        [property: JsonPropertyName("LastModifiedUtc")] DateTimeOffset LastModifiedUtc);

    private sealed record ChangedInvoice(
        [property: JsonPropertyName("EventId")] long EventId,
        [property: JsonPropertyName("Date")] DateTime Date,
        [property: JsonPropertyName("NewInvoiceStatus")] InvoiceStatus NewInvoiceStatus,
        [property: JsonPropertyName("SalesInvoiceId")] long SalesInvoiceId,
        [property: JsonPropertyName("Comment")] string? Comment);

    private sealed record SefError(
        [property: JsonPropertyName("Message")] string Message,
        [property: JsonPropertyName("ErrorCode")] string ErrorCode);
}
